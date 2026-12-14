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
/// Reproduction / regression tests for issue #152 (PR #145 follow-ups):
///
///   1. PROBE LATENCY: when a grandchild process inherits ngrok's stdout
///      pipe and holds it open after ngrok exits, every probe waits out
///      the full 5s drain deadline plus the 2s teardown observation
///      (~7s wall-clock) even though the version line was already
///      captured. The probe must early-exit once the version line is
///      seen (bounded short drain grace), keep hang protection (a hung
///      probe is still killed at the 5s budget), and return well under
///      the previous ~7s bound while still reporting installed.
///
///   2. TRIPLICATION: the probe logic exists in three copies
///      (NgrokService.IsNgrokInstalledAsync, WebServerSettingsViewModel
///      and NgrokSetupWizardViewModel probes). There must be ONE shared
///      helper (NgrokVersionProbe in VyralBot.Core ProcessManagement)
///      and all three call sites must delegate to it — the probe spawn
///      ("ngrok" + "version" ProcessStartInfo) and its pipe pumps may
///      exist in exactly one source file.
/// </summary>
[Collection("NgrokVersionProbe")]
public class NgrokProbeIssue152Tests
{
    /// <summary>
    /// The previous wall-clock bound: 5s drain deadline (shared CTS) +
    /// 2s teardown observation ≈ 7.2s measured isolated. The fixed probe
    /// returns in ~1s isolated; this 5s bound keeps the assertion well
    /// under the old behavior while tolerating thread-pool contention
    /// when the full suite runs hundreds of tests in parallel (the old
    /// code exceeds it even isolated).
    /// </summary>
    private static readonly TimeSpan FastBound = TimeSpan.FromSeconds(5);

    // ------------------------------------------------------------------
    // Fake process manager replicating the real manager's lifecycle:
    // Exited handler subscribed at start removes and DISPOSES the
    // Process (same pattern as NgrokProbeIssue104Tests).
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

    private sealed class StubProfileService : IProfileService
    {
        public string? GetCurrentProfileName() => "default";
        public Task<Profile> GetCurrentProfileAsync() => Task.FromResult(new Profile { Name = "default" });
        public Task<IEnumerable<Profile>> GetProfilesAsync() => throw new NotImplementedException();
        public Task<Profile> CreateProfileAsync(string name, string? displayName = null, string? pinCode = null) => throw new NotImplementedException();
        public Task SwitchProfileAsync(string name, string? pinCode = null) => throw new NotImplementedException();
        public Task DeleteProfileAsync(string name) => throw new NotImplementedException();
        public string GetProfileDataPath(string profileName) => Path.GetTempPath();
        public string GetProfileCredentialsPath(string profileName) => Path.GetTempPath();
        public Task<bool> ValidatePinAsync(string profileName, string pinCode) => throw new NotImplementedException();
        public Task UpdateProfilePinAsync(string profileName, string? currentPin, string? newPin) => throw new NotImplementedException();
        public Task UpdateProfileAsync(Profile profile) => throw new NotImplementedException();
        public Task<string> ExportProfileAsync(string profileName, string destinationPath) => throw new NotImplementedException();
        public Task<Profile> ImportProfileAsync(string zipPath) => throw new NotImplementedException();
    }

    /// <summary>
    /// Fake ngrok whose `version` invocation echoes the version line,
    /// leaves a `ping` grandchild inheriting the stdout/stderr pipes
    /// (holding them open ~29s), and exits immediately — the
    /// grandchild-holding-pipe case of issue #152 item 1.
    /// </summary>
    private static string WriteGrandchildHoldNgrok()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vyral-ngrok152-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "fake-ngrok.cmd");

        var script =
            "@echo off\r\n" +
            "if \"%~1\"==\"version\" goto :version\r\n" +
            "exit /b 3\r\n" +
            ":version\r\n" +
            "echo ngrok version 3.5.0\r\n" +
            "start \"\" ping -n 30 127.0.0.1 >nul\r\n" +
            "exit /b 0\r\n";

        File.WriteAllText(path, script);
        return path;
    }

    // ------------------------------------------------------------------
    // (1) Latency: grandchild holds the pipe → probe must return well
    // under the previous ~7s bound at every call site, still report
    // installed, and still terminate (no hang).
    // ------------------------------------------------------------------

    [Fact]
    public async Task NgrokServiceProbe_GrandchildHoldsPipe_ReturnsWellUnderPreviousBoundAndReportsInstalled()
    {
        var manager = new FakeProcessManager(WriteGrandchildHoldNgrok());
        var service = new NgrokService(
            NullLogger<NgrokService>.Instance, new StubProfileService(), manager);

        var probe = typeof(NgrokService).GetMethod(
            "IsNgrokInstalledAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.True(probe is not null, "NgrokService.IsNgrokInstalledAsync not found");

        var stopwatch = Stopwatch.StartNew();
        var probeTask = (Task<bool>)probe!.Invoke(service, new object?[] { CancellationToken.None })!;

        var winner = await Task.WhenAny(probeTask, Task.Delay(TimeSpan.FromSeconds(15)));
        Assert.True(
            ReferenceEquals(winner, probeTask),
            $"Probe still running after {stopwatch.Elapsed.TotalSeconds:0.0}s — grandchild-held pipe hangs the probe (issue #152).");

        var installed = await probeTask;
        Assert.True(installed,
            "Healthy ngrok (version line emitted before exit) reported not-installed.");
        Assert.True(stopwatch.Elapsed < FastBound,
            $"Probe took {stopwatch.Elapsed.TotalSeconds:0.0}s with the version line already captured — " +
            $"expected well under the previous ~7s bound (< {FastBound.TotalSeconds:0}s): the drain wait must early-exit once the version line is seen (issue #152).");
    }

    [Fact]
    public async Task SettingsProbe_GrandchildHoldsPipe_ReturnsWellUnderPreviousBoundAndReportsInstalled()
    {
        var manager = new FakeProcessManager(WriteGrandchildHoldNgrok());
        var vm = new WebServerSettingsViewModel(
            NullLogger<WebServerSettingsViewModel>.Instance, FakeDataHandler.Create(), manager,
            coordinatorService: null, ngrokService: null);

        var stopwatch = Stopwatch.StartNew();
        await vm.TestNgrokInstallationCommand.ExecuteAsync(null);
        stopwatch.Stop();

        Assert.Contains("Ngrok installed", vm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.True(stopwatch.Elapsed < FastBound,
            $"Settings probe took {stopwatch.Elapsed.TotalSeconds:0.0}s with the version line already captured — " +
            $"expected well under the previous ~7s bound (< {FastBound.TotalSeconds:0}s) (issue #152).");
    }

    [Fact]
    public async Task WizardProbe_GrandchildHoldsPipe_ReturnsWellUnderPreviousBoundAndReportsInstalled()
    {
        var manager = new FakeProcessManager(WriteGrandchildHoldNgrok());
        var ngrokService = new NgrokService(
            NullLogger<NgrokService>.Instance, new StubProfileService(), manager);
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

        // The constructor already fired one check-and-forget probe; run
        // the command to completion and time that invocation.
        var stopwatch = Stopwatch.StartNew();
        await vm.CheckInstallationCommand.ExecuteAsync(null);
        stopwatch.Stop();

        Assert.True(vm.IsNgrokInstalled,
            $"Healthy ngrok reported not installed in the wizard (StatusMessage='{vm.StatusMessage}').");
        Assert.True(stopwatch.Elapsed < FastBound,
            $"Wizard probe took {stopwatch.Elapsed.TotalSeconds:0.0}s with the version line already captured — " +
            $"expected well under the previous ~7s bound (< {FastBound.TotalSeconds:0}s) (issue #152).");
    }

    // ------------------------------------------------------------------
    // (2) Triplication: exactly one probe implementation (the shared
    // NgrokVersionProbe helper); all three call sites delegate to it.
    // ------------------------------------------------------------------

    private static readonly string[] CallSitePaths =
    {
        "VyralBot/src/VyralBot.Api/Services/NgrokService.cs",
        "VyralBot/src/VyralBot.UI/ViewModels/WebServerSettingsViewModel.cs",
        "VyralBot/src/VyralBot.UI/ViewModels/NgrokSetupWizardViewModel.cs",
    };

    private const string HelperRelativePath =
        "VyralBot/src/VyralBot.Core/Services/ProcessManagement/NgrokVersionProbe.cs";

    [Fact]
    public void ProbeLogic_ExistsInExactlyOneSharedHelper_AndAllCallSitesDelegateToIt()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);

        // The shared helper exists and owns the probe spawn.
        var helperPath = Path.Combine(root, HelperRelativePath);
        Assert.True(File.Exists(helperPath),
            $"Shared ngrok version probe helper not found at {helperPath} — the probe logic is still triplicated across NgrokService + both ViewModels (issue #152).");
        var helperSource = File.ReadAllText(helperPath);
        Assert.Contains("NgrokVersionProbe", helperSource);
        Assert.Contains("Arguments = \"version\"", helperSource);

        // All three call sites delegate to the helper and carry no probe
        // implementation of their own (no version-probe spawn, no pumps).
        foreach (var relative in CallSitePaths)
        {
            var source = File.ReadAllText(Path.Combine(root, relative));
            Assert.Contains("NgrokVersionProbe", source);
            Assert.DoesNotContain("Arguments = \"version\"", source);
            Assert.DoesNotContain("PumpProbeLinesAsync", source);
        }

        // Exactly one .cs file under src/ contains the probe spawn.
        var srcRoot = Path.Combine(root, "VyralBot", "src");
        var owners = Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                     && !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                     && !p.Contains("VerifyBin", StringComparison.OrdinalIgnoreCase))
            .Where(p => File.ReadAllText(p).Contains("Arguments = \"version\"", StringComparison.Ordinal))
            .Select(p => Path.GetRelativePath(root, p))
            .ToList();

        Assert.Single(owners);
        Assert.Equal(Path.GetRelativePath(root, helperPath), owners[0]);
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 14 && dir != null; i++)
            {
                if (File.Exists(Path.Combine(dir.FullName, CallSitePaths[0])))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        return null;
    }
}
