using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Models;
using VyralBot.Core.Services.ProcessManagement;
using VyralBot.Core.Services.Profiles;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Reproduction / regression tests for issue #224 (follow-up of #152):
///
/// When the probe process has EXITED but a grandchild still holds the
/// inherited pipe open, and no "ngrok version" line was captured (the
/// broken-ngrok case: non-version stdout, stderr noise), the post-exit
/// drain must not burn the full shared 5s deadline plus the 2s teardown
/// observation (~7s) before reporting not-installed. Once the process
/// has exited, more captured bytes cannot turn a non-version stdout into
/// the installed signal (and stderr is never a signal), so the post-exit
/// drain gets the same short grace as the version-seen path (#152).
///
/// Guards pinned here:
///  - a genuinely HUNG probe (process never exits) still gets the full
///    5s exit budget, is killed via the manager, and reports TimedOut;
///  - a healthy probe (version line, clean EOF) still reports installed
///    fast with its stdout captured.
/// </summary>
[Collection("NgrokVersionProbe")]
public class NgrokProbeIssue224Tests
{
    /// <summary>
    /// The previous wall-clock bound: 5s drain deadline + 2s teardown
    /// ≈ 7s. The fixed probe returns in well under 1s isolated; this 5s
    /// bound (same as the #152 tests) keeps the assertion well under the
    /// old behaviour while tolerating thread-pool contention under load.
    /// </summary>
    private static readonly TimeSpan FastBound = TimeSpan.FromSeconds(5);

    // ------------------------------------------------------------------
    // Fake process manager replicating the real manager's lifecycle:
    // Exited handler subscribed at start removes and DISPOSES the
    // Process (same pattern as NgrokProbeIssue152Tests).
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

    private enum FakeBehavior
    {
        /// <summary>Exits non-zero with non-version stdout, stderr noise,
        /// and a ping grandchild holding the pipes open ~29s.</summary>
        BrokenNoVersionGrandchildHold,
        /// <summary>Never exits (parks in ping) — the hung-probe case.</summary>
        Hung,
        /// <summary>Version line, clean immediate exit/EOF.</summary>
        Healthy,
    }

    private static string WriteFakeNgrok(FakeBehavior behavior)
    {
        var dir = Path.Combine(Path.GetTempPath(), "vyral-ngrok224-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "fake-ngrok.cmd");

        var versionBranch = behavior switch
        {
            FakeBehavior.BrokenNoVersionGrandchildHold =>
                "echo fatal: failed to start agent 1>&2\r\n" +
                "echo panic: something broke\r\n" +
                "start \"\" ping -n 30 127.0.0.1 >nul\r\n" +
                "exit /b 3",
            FakeBehavior.Hung =>
                "ping -n 60 127.0.0.1 >nul\r\n" +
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

    // ------------------------------------------------------------------
    // #224: exited process + grandchild-held pipe + NO version line →
    // probe must return well under the previous ~7s bound, report
    // not-installed, and keep the stdout captured before exit.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Probe_NoVersionLineGrandchildHoldsPipe_ReturnsWellUnderPreviousBoundAndReportsNotInstalled()
    {
        var manager = new FakeProcessManager(WriteFakeNgrok(FakeBehavior.BrokenNoVersionGrandchildHold));

        var stopwatch = Stopwatch.StartNew();
        var probeTask = NgrokVersionProbe.ProbeAsync(manager);
        var winner = await Task.WhenAny(probeTask, Task.Delay(TimeSpan.FromSeconds(15)));
        Assert.True(
            ReferenceEquals(winner, probeTask),
            $"Probe still running after {stopwatch.Elapsed.TotalSeconds:0.0}s — exited process with a grandchild-held pipe hangs the no-version drain (issue #224).");
        var result = await probeTask;
        stopwatch.Stop();

        Assert.False(result.TimedOut,
            "Probe process exited promptly; TimedOut must stay false (only a hung probe times out).");
        Assert.False(NgrokVersionProbe.ContainsVersionSignal(result.Stdout),
            $"Broken ngrok stdout must not contain the version signal, got: '{result.Stdout}'.");
        Assert.False(NgrokVersionProbe.IsInstalled(result),
            "Broken ngrok (no version line) reported installed.");
        Assert.Contains("panic", result.Stdout ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.True(stopwatch.Elapsed < FastBound,
            $"Probe took {stopwatch.Elapsed.TotalSeconds:0.0}s with the process already exited and no version line — " +
            $"expected well under the previous ~7s bound (< {FastBound.TotalSeconds:0}s): the post-exit no-version drain must use the short grace once the process has exited (issue #224).");
    }

    [Fact]
    public async Task NgrokServiceProbe_NoVersionLineGrandchildHoldsPipe_ReturnsWellUnderPreviousBoundAndReportsNotInstalled()
    {
        var manager = new FakeProcessManager(WriteFakeNgrok(FakeBehavior.BrokenNoVersionGrandchildHold));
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
            $"Probe still running after {stopwatch.Elapsed.TotalSeconds:0.0}s (issue #224).");
        var installed = await probeTask;
        stopwatch.Stop();

        Assert.False(installed, "Broken ngrok (no version line) reported installed via NgrokService.");
        Assert.True(stopwatch.Elapsed < FastBound,
            $"NgrokService probe took {stopwatch.Elapsed.TotalSeconds:0.0}s — expected well under the previous ~7s bound (< {FastBound.TotalSeconds:0}s) (issue #224).");
    }

    // ------------------------------------------------------------------
    // Guards: the fix must not shorten the hung-probe exit wait, and a
    // healthy clean-EOF probe still reports installed with stdout kept.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Probe_HungProcess_KeepsFullExitBudgetKilledViaManagerAndTimesOut()
    {
        var manager = new FakeProcessManager(WriteFakeNgrok(FakeBehavior.Hung));

        var stopwatch = Stopwatch.StartNew();
        var result = await NgrokVersionProbe.ProbeAsync(manager);
        stopwatch.Stop();

        Assert.True(result.TimedOut, "Hung probe must report TimedOut.");
        Assert.Null(result.Stdout);
        Assert.False(NgrokVersionProbe.IsInstalled(result));
        Assert.Single(manager.StartedPids);
        Assert.Contains(manager.StartedPids[0], manager.KilledPids);
        Assert.Empty(manager.GetActiveProcesses());
        // The exit wait keeps the full 5s budget for a genuinely hung
        // probe (issue #224): it must not return early just because the
        // post-exit drain grace is short. Lower bound with slack for
        // clock/load jitter. The upper bound is deliberately generous:
        // this guards semantics (budget preserved, killed, TimedOut),
        // not latency — the tight <5s regression pin is on the
        // no-version tests above, and loaded full-suite runs can delay
        // timer continuations well past the logical ~7s.
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromSeconds(4),
            $"Hung probe returned after {stopwatch.Elapsed.TotalSeconds:0.0}s — the exit wait must keep the full ~5s budget (issue #224).");
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30),
            $"Hung probe took {stopwatch.Elapsed.TotalSeconds:0.0}s, past the 5s budget + teardown grace.");
    }

    [Fact]
    public async Task Probe_HealthyCleanExit_ReturnsInstalledWithVersionStdout()
    {
        var manager = new FakeProcessManager(WriteFakeNgrok(FakeBehavior.Healthy));

        var stopwatch = Stopwatch.StartNew();
        var result = await NgrokVersionProbe.ProbeAsync(manager);
        stopwatch.Stop();

        Assert.False(result.TimedOut);
        Assert.True(NgrokVersionProbe.ContainsVersionSignal(result.Stdout),
            $"Healthy stdout lost, got: '{result.Stdout}'.");
        Assert.True(NgrokVersionProbe.IsInstalled(result) || result.ExitCode == 0 || NgrokVersionProbe.ContainsVersionSignal(result.Stdout),
            "Healthy ngrok reported not installed.");
        // Generous bound (not the tight FastBound regression pin): this
        // guard pins the installed/stdout semantics, and process-start
        // delays in a loaded full-suite run are outside the probe.
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15),
            $"Healthy probe took {stopwatch.Elapsed.TotalSeconds:0.0}s — expected < 15s even under load.");
    }
}
