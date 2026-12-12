using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Models;
using VyralBot.Core.Services.ProcessManagement;
using VyralBot.Core.Services.Profiles;
using VyralBot.Data;
using VyralBot.Data.Entities;
using VyralBot.UI.ViewModels;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Reproduction / regression tests for issue #104 (residuals of #81):
///
///   1. FALSE NEGATIVES in WebServerSettingsViewModel: both probe sites
///      (IsNgrokInstalledAsync and TestNgrokInstallationAsync) read
///      <see cref="Process.ExitCode"/> — and the Test site also reads
///      StandardOutput — AFTER the process exits. The real ProcessManager
///      subscribes to Process.Exited first and disposes the Process object
///      in that handler, so by the time WaitForExitAsync resumes the read
///      throws ObjectDisposedException and a healthy ngrok reports
///      not-installed / "Ngrok not found". NgrokService's probe already
///      solved this with a best-effort ExitCode + stdout-contains-
///      "ngrok version" fallback; the ViewModel sites must use the same
///      signal. The fake manager below replicates the dispose-on-exit
///      lifecycle (handler subscribed at start, before any wait), which
///      makes the race deterministic, exactly like the real manager.
///
///   2. UNBOUNDED HANG in NgrokService.IsNgrokInstalledAsync: the 5s timeout
///      wraps only WaitForExitAsync; the post-exit ReadToEndAsync awaits are
///      bound only by the caller's token (default: none). A grandchild that
///      inherits the stdout pipe and holds it open after ngrok exits keeps
///      ReadToEndAsync from ever completing. The GrandchildHang fake echoes
///      the version line, spawns a lingering `ping` grandchild inheriting
///      the pipes, and exits immediately — the probe must still finish
///      within its budget and keep the stdout installed signal.
///
/// The noisy-failure tests are guards: a broken binary that writes error
/// output and exits non-zero must still report not-installed (mere
/// non-empty stdout is NOT an installed signal).
/// </summary>
[Collection("NgrokVersionProbe")]
public class NgrokProbeIssue104Tests
{
    private enum FakeBehavior
    {
        Healthy,
        NoisyFail,
        GrandchildHang,
    }

    // ------------------------------------------------------------------
    // Fake process manager replicating the real manager's lifecycle:
    // Exited handler subscribed at start (before any caller wait) removes
    // and DISPOSES the Process — the race at the heart of bug (1).
    // ------------------------------------------------------------------

    private sealed class FakeProcessManager : IProcessManager
    {
        private readonly ConcurrentDictionary<int, Process> _processes = new();
        private readonly string _scriptPath;

        public List<ProcessStartInfo> Captured { get; } = new();
        public List<int> StartedPids { get; } = new();
        public List<int> KilledPids { get; } = new();

        public FakeProcessManager(string scriptPath) => _scriptPath = scriptPath;

        public Task<Process> StartProcessAsync(ProcessStartInfo startInfo, CancellationToken ct = default)
        {
            lock (Captured) { Captured.Add(startInfo); }

            var rewritten = new ProcessStartInfo(_scriptPath, startInfo.Arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = startInfo.RedirectStandardOutput,
                RedirectStandardError = startInfo.RedirectStandardError,
            };
            foreach (System.Collections.DictionaryEntry entry in startInfo.EnvironmentVariables)
            {
                rewritten.EnvironmentVariables[(string)entry.Key] = (string)entry.Value!;
            }

            var process = new Process { StartInfo = rewritten };
            process.EnableRaisingEvents = true;
            // Subscribed BEFORE the caller ever waits, mirroring
            // ProcessManager.OnProcessExited: disposal wins the race against
            // any WaitForExitAsync continuation.
            process.Exited += (sender, args) =>
            {
                if (sender is Process exited)
                {
                    _processes.TryRemove(exited.Id, out _);
                    exited.Dispose();
                }
            };

            if (!process.Start())
            {
                throw new InvalidOperationException($"fake manager could not start {startInfo.FileName}");
            }

            lock (Captured) { StartedPids.Add(process.Id); }
            _processes[process.Id] = process;
            return Task.FromResult(process);
        }

        public IReadOnlyList<ProcessInfo> GetActiveProcesses() =>
            _processes.Values
                .Select(p =>
                {
                    try { return new ProcessInfo(p.Id, p.ProcessName, p.StartTime, true); }
                    catch { return null; }
                })
                .OfType<ProcessInfo>()
                .ToList();

        public Task KillProcessAsync(int processId, CancellationToken ct = default)
        {
            lock (Captured) { KilledPids.Add(processId); }

            if (_processes.TryRemove(processId, out var process))
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception)
                {
                    // Already gone.
                }
                finally
                {
                    process.Dispose();
                }
            }

            return Task.CompletedTask;
        }

        public async Task KillAllProcessesAsync(CancellationToken ct = default)
        {
            foreach (var pid in _processes.Keys.ToList())
            {
                await KillProcessAsync(pid, ct);
            }
        }

        public async ValueTask DisposeAsync() => await KillAllProcessesAsync();
    }

    // ------------------------------------------------------------------
    // Fake IDataService (DispatchProxy): only GetWebServerSettingsAsync is
    // exercised by InitializeAsync; TestNgrokInstallation touches no data.
    // ------------------------------------------------------------------

    public class FakeDataHandler : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod?.Name switch
            {
                nameof(IDataService.GetWebServerSettingsAsync) =>
                    Task.FromResult(new WebServerSettings()),
                nameof(IDataService.SaveWebServerSettingsAsync) => Task.CompletedTask,
                _ => throw new NotImplementedException(
                    $"Fake IDataService: '{targetMethod?.Name}' is not needed by these tests."),
            };
        }

        public static IDataService Create() =>
            DispatchProxy.Create<IDataService, FakeDataHandler>();
    }

    private static WebServerSettingsViewModel SettingsVm(
        FakeProcessManager manager, NgrokService? ngrokService = null) =>
        new(NullLogger<WebServerSettingsViewModel>.Instance, FakeDataHandler.Create(), manager,
            coordinatorService: null, ngrokService: ngrokService);

    // ------------------------------------------------------------------
    // Profile seam: working current-profile + credentials path (a temp dir)
    // so NgrokService can persist/load the token in test 2; everything else
    // throws, mirroring NgrokServicePipeDrainTests.ThrowingProfileService.
    // ------------------------------------------------------------------

    private sealed class StubProfileService : IProfileService
    {
        private readonly string _credentialsDir;

        public StubProfileService(string credentialsDir) => _credentialsDir = credentialsDir;

        public string? GetCurrentProfileName() => "default";
        public Task<Profile> GetCurrentProfileAsync() => Task.FromResult(new Profile { Name = "default" });
        public Task<IEnumerable<Profile>> GetProfilesAsync() => throw new NotImplementedException();
        public Task<Profile> CreateProfileAsync(string name, string? displayName = null, string? pinCode = null) => throw new NotImplementedException();
        public Task SwitchProfileAsync(string name, string? pinCode = null) => throw new NotImplementedException();
        public Task DeleteProfileAsync(string name) => throw new NotImplementedException();
        public string GetProfileDataPath(string profileName) => throw new NotImplementedException();
        public string GetProfileCredentialsPath(string profileName) => _credentialsDir;
        public Task<bool> ValidatePinAsync(string profileName, string pinCode) => throw new NotImplementedException();
        public Task UpdateProfilePinAsync(string profileName, string? currentPin, string? newPin) => throw new NotImplementedException();
        public Task UpdateProfileAsync(Profile profile) => throw new NotImplementedException();
        public Task<string> ExportProfileAsync(string profileName, string destinationPath) => throw new NotImplementedException();
        public Task<Profile> ImportProfileAsync(string zipPath) => throw new NotImplementedException();
    }

    private static string WriteFakeNgrok(FakeBehavior behavior)
    {
        var dir = Path.Combine(Path.GetTempPath(), "vyral-ngrok104-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "fake-ngrok.cmd");

        var versionBranch = behavior switch
        {
            FakeBehavior.NoisyFail =>
                "echo fatal: failed to start ngrok agent 1>&2\r\n" +
                "echo panic: something broke\r\n" +
                "exit /b 3",
            // Echoes the version line, then leaves a `ping` grandchild that
            // inherits cmd's stdout/stderr pipes and holds them open for
            // ~29s after the fake ngrok itself has exited. EOF on
            // ReadToEndAsync therefore arrives only when ping ends — the
            // post-exit pipe hang of bug (2).
            FakeBehavior.GrandchildHang =>
                "echo ngrok version 3.5.0\r\n" +
                "start \"\" ping -n 30 127.0.0.1 >nul\r\n" +
                "exit /b 0",
            _ => "echo ngrok version 3.5.0\r\nexit /b 0",
        };

        var script =
            "@echo off\r\n" +
            "if \"%~1\"==\"version\" goto :version\r\n" +
            "exit /b 3\r\n" +
            ":version\r\n" +
            versionBranch + "\r\n";

        File.WriteAllText(path, script);
        return path;
    }

    private static async Task<NgrokService> NgrokServiceWithSavedTokenAsync(
        FakeProcessManager manager, string credentialsDir)
    {
        var service = new NgrokService(
            NullLogger<NgrokService>.Instance, new StubProfileService(credentialsDir), manager);
        await service.SaveAuthTokenAsync("test-token-value");
        return service;
    }

    // ------------------------------------------------------------------
    // Bug (1a): TestNgrokInstallationAsync reads ExitCode + StandardOutput
    // after exit on the disposed Process -> healthy ngrok shows
    // "Ngrok not found".
    // ------------------------------------------------------------------

    [Fact]
    public async Task TestNgrokInstallation_HealthyInstall_ReportsInstalled()
    {
        var manager = new FakeProcessManager(WriteFakeNgrok(FakeBehavior.Healthy));
        var vm = SettingsVm(manager);

        await vm.TestNgrokInstallationCommand.ExecuteAsync(null);

        Assert.True(vm.ErrorMessage is null,
            $"Healthy ngrok reported an error: '{vm.ErrorMessage}' (Status='{vm.Status}'). " +
            "The Test probe reads ExitCode/StandardOutput after the ProcessManager disposed the Process on exit.");
        Assert.Contains("Ngrok installed", vm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ngrok version", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TestNgrokInstallation_NoisyFailingProbe_ReportsNotFound()
    {
        var manager = new FakeProcessManager(WriteFakeNgrok(FakeBehavior.NoisyFail));
        var vm = SettingsVm(manager);

        await vm.TestNgrokInstallationCommand.ExecuteAsync(null);

        // Guard: error output without a version line must NOT count as installed.
        Assert.NotNull(vm.ErrorMessage);
        Assert.Contains("Ngrok not found", vm.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------
    // Bug (1b): WebServerSettingsViewModel.IsNgrokInstalledAsync returns
    // `process.ExitCode == 0` inside a catch-all that returns false; the
    // disposed-Process read throws, so CheckSetupStatusAsync reports
    // setup incomplete (blocking webhook-server setup) for a healthy ngrok.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Initialize_HealthyNgrokWithToken_ReportsSetupComplete()
    {
        var manager = new FakeProcessManager(WriteFakeNgrok(FakeBehavior.Healthy));
        var credentialsDir = Path.Combine(Path.GetTempPath(), "vyral-ngrok104-creds-" + Guid.NewGuid().ToString("N"));
        var ngrokService = await NgrokServiceWithSavedTokenAsync(manager, credentialsDir);
        var vm = SettingsVm(manager, ngrokService);

        await vm.InitializeAsync();

        Assert.True(vm.IsSetupComplete,
            "Healthy ngrok + saved token reported setup incomplete: IsNgrokInstalledAsync reads " +
            "ExitCode on the disposed Process and its catch-all returns false (issue #104).");
    }

    [Fact]
    public async Task Initialize_NoisyFailingNgrokWithToken_ReportsSetupIncomplete()
    {
        var manager = new FakeProcessManager(WriteFakeNgrok(FakeBehavior.NoisyFail));
        var credentialsDir = Path.Combine(Path.GetTempPath(), "vyral-ngrok104-creds-" + Guid.NewGuid().ToString("N"));
        var ngrokService = await NgrokServiceWithSavedTokenAsync(manager, credentialsDir);
        var vm = SettingsVm(manager, ngrokService);

        await vm.InitializeAsync();

        // Guard: a panic-and-exit-nonzero binary must not pass setup.
        Assert.False(vm.IsSetupComplete);
    }

    // ------------------------------------------------------------------
    // Same duplicate-probe defect in the setup wizard (found while fixing
    // #104): CheckInstallationAsync reads ExitCode after the wait with no
    // fallback, so the disposed-Process throw lands in its catch and a
    // healthy ngrok reports "Ngrok is not installed" in Step 1.
    // ------------------------------------------------------------------

    [Fact]
    public async Task WizardCheckInstallation_HealthyInstall_ReportsInstalled()
    {
        var manager = new FakeProcessManager(WriteFakeNgrok(FakeBehavior.Healthy));
        var ngrokService = new NgrokService(
            NullLogger<NgrokService>.Instance,
            new StubProfileService(Path.GetTempPath()),
            manager);
        var webServerService = new WebServerService(
            NullLogger<WebServerService>.Instance,
            new ServiceCollection().BuildServiceProvider());
        var vm = new NgrokSetupWizardViewModel(
            NullLogger<NgrokSetupWizardViewModel>.Instance,
            FakeDataHandler.Create(),
            ngrokService,
            webServerService,
            manager,
            new ServiceCollection().BuildServiceProvider());

        // The constructor already fired one check-and-forget probe; run the
        // command to completion for a deterministic assertion.
        await vm.CheckInstallationCommand.ExecuteAsync(null);

        Assert.True(vm.IsNgrokInstalled,
            $"Healthy ngrok reported not installed in the wizard (StatusMessage='{vm.StatusMessage}').");
        Assert.Contains("Ngrok is installed", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------
    // Bug (2): NgrokService probe hangs past its 5s budget when a grandchild
    // holds the stdout pipe open after ngrok exits. The probe is private,
    // so invoke it via reflection to isolate it from StartTunnelAsync's
    // retry delays.
    // ------------------------------------------------------------------

    [Fact]
    public async Task NgrokServiceProbe_GrandchildHoldsPipeOpen_CompletesWithinBudgetAndKeepsSignal()
    {
        var manager = new FakeProcessManager(WriteFakeNgrok(FakeBehavior.GrandchildHang));
        var service = new NgrokService(
            NullLogger<NgrokService>.Instance,
            new StubProfileService(Path.GetTempPath()),
            manager);

        var probe = typeof(NgrokService).GetMethod(
            "IsNgrokInstalledAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.True(probe is not null, "NgrokService.IsNgrokInstalledAsync not found — update the #104 tests");

        var stopwatch = Stopwatch.StartNew();
        var probeTask = (Task<bool>)probe!.Invoke(service, new object?[] { CancellationToken.None })!;

        var winner = await Task.WhenAny(probeTask, Task.Delay(TimeSpan.FromSeconds(15)));
        Assert.True(
            ReferenceEquals(winner, probeTask),
            $"Probe still running after {stopwatch.Elapsed.TotalSeconds:0.0}s — the post-exit " +
            "ReadToEndAsync awaits are unbounded when a grandchild holds the pipe open (issue #104).");

        var installed = await probeTask;
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15),
            $"Probe took {stopwatch.Elapsed.TotalSeconds:0.0}s, past its 5s budget plus teardown grace.");
        Assert.True(installed,
            "Healthy ngrok (version line emitted before exit) reported not-installed after the " +
            "pipe-hold: bounding the reads must not lose the stdout installed signal (issue #104).");
    }
}
