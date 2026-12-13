using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VyralBot.Core.Services.ProcessManagement;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Reproduction / regression tests for issue #315 (follow-up of PR #299 /
/// issue #224): the post-exit drain in <see cref="NgrokVersionProbe"/> stops
/// after one 100ms slice + a fixed 500ms grace whether or not the version
/// line was captured. Under extreme thread-pool starvation the version line
/// written before exit may not yet have been pumped into the stdout buffer
/// when that grace expires, so the probe false-negatives a healthy install.
///
/// Acceptance: extend the post-exit grace while the stdout buffer is still
/// growing (poll buffer length/content progress; stop when stable for one
/// slice or the hard cap is reached — the cap must stay well under the old
/// 5s+2s bound). Two consequences are pinned here:
///  - a version line that arrives late — after the old ~600ms cut-off but
///    within the extended grace — must still be detected;
///  - a pipe that stays silent (never grows, held open by a grandchild)
///    must still terminate, at the hard cap, well under the old ~7s bound:
///    silence is indistinguishable from a starved pump that has not run
///    yet, so polling continues to the cap when nothing was ever captured.
///
/// Guards preserved (#81/#104/#152/#224): the exit wait itself keeps the
/// full 5s budget, a hung probe is killed via the manager, and the
/// grew-then-stable case still stops promptly (covered by the existing
/// #224 tests, whose fakes always emit stdout before exiting).
/// </summary>
[Collection("NgrokVersionProbe")]
public class NgrokProbeIssue315Tests
{
    /// <summary>
    /// Upper bound for both tests: under the previous ~7s wall-clock
    /// (5s drain deadline + 2s teardown). Nominal durations are ~3.5s
    /// (silent: 3s hard cap + final observation; delayed: ~2s arrival +
    /// stability window), so 6s leaves load headroom the #152/#224 5s
    /// bound would not have for these inherently longer probes, while
    /// still pinning "well under the old ~7s" for the production cap.
    /// </summary>
    private static readonly TimeSpan FastBound = TimeSpan.FromSeconds(6);

    /// <summary>
    /// Lower bound for the silent-pipe test: the extended grace must poll
    /// to its hard cap (~3s) when the stdout buffer never grows, instead of
    /// giving up after the old fixed ~600ms (one 100ms slice + 500ms grace).
    /// Deliberately loose (2.4s) to tolerate cap/slice scheduling jitter.
    /// </summary>
    private static readonly TimeSpan SilentCapFloor = TimeSpan.FromSeconds(2.4);

    // ------------------------------------------------------------------
    // Fake process manager replicating the real manager's lifecycle:
    // Exited handler subscribed at start removes and DISPOSES the
    // Process (same pattern as NgrokProbeIssue224Tests).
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

    // Fakes are .cmd pairs: the main script starts a grandchild in the same
    // console (start /B) that inherits the redirected stdout pipe, then
    // exits immediately — so the probe's process-exit wait returns while
    // the pumps are still open, exactly the post-exit drain situation.
    // (Verified standalone: main exits in ~0.1s, the grandchild's echo
    // lands in the inherited pipe ~2s later via `ping -n 3`.)
    private static string WriteFakeNgrokDelayedPump()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vyral-ngrok315-delayed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        // Grandchild: stay silent ~2s (past the old 100ms slice + 500ms
        // grace), then deliver the version line, then hold the inherited
        // pipe open so EOF never arrives during the probe. The hold pings
        // outlast the probe and expire on their own, as in the #224 fakes.
        File.WriteAllText(Path.Combine(dir, "hold.cmd"),
            "@echo off\r\n" +
            "ping -n 3 127.0.0.1 >nul\r\n" +
            "echo ngrok version 3.5.0\r\n" +
            "ping -n 10 127.0.0.1 >nul\r\n");
        var path = Path.Combine(dir, "fake-ngrok.cmd");
        File.WriteAllText(path,
            "@echo off\r\n" +
            "if \"%~1\"==\"version\" goto :version\r\n" +
            "exit /b 3\r\n" +
            ":version\r\n" +
            "start \"\" /B \"%~dp0hold.cmd\"\r\n" +
            "exit /b 0\r\n");
        return path;
    }

    private static string WriteFakeNgrokSilentPipe()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vyral-ngrok315-silent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        // Grandchild: hold the inherited pipe open silently far longer
        // than any grace/cap, writing nothing to stdout.
        File.WriteAllText(Path.Combine(dir, "hold.cmd"),
            "@echo off\r\n" +
            "ping -n 12 127.0.0.1 >nul\r\n");
        var path = Path.Combine(dir, "fake-ngrok.cmd");
        File.WriteAllText(path,
            "@echo off\r\n" +
            "if \"%~1\"==\"version\" goto :version\r\n" +
            "exit /b 3\r\n" +
            ":version\r\n" +
            "start \"\" /B \"%~dp0hold.cmd\"\r\n" +
            "exit /b 0\r\n");
        return path;
    }

    // ------------------------------------------------------------------
    // #315 delayed pump: the version line arrives ~2s after the probe
    // process exited — after the old one-slice + 500ms grace expired, but
    // within the extended grace. The probe must still detect it.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Probe_VersionLineArrivesLateWithinExtendedGrace_DetectsInstalled()
    {
        var manager = new FakeProcessManager(WriteFakeNgrokDelayedPump());

        var stopwatch = Stopwatch.StartNew();
        var probeTask = NgrokVersionProbe.ProbeAsync(manager);
        var winner = await Task.WhenAny(probeTask, Task.Delay(TimeSpan.FromSeconds(15)));
        Assert.True(
            ReferenceEquals(winner, probeTask),
            $"Probe still running after {stopwatch.Elapsed.TotalSeconds:0.0}s — the post-exit drain must stay bounded (issue #315).");
        var result = await probeTask;
        stopwatch.Stop();

        Assert.False(result.TimedOut,
            "Probe process exited promptly; TimedOut must stay false (only a hung probe times out).");
        Assert.True(NgrokVersionProbe.ContainsVersionSignal(result.Stdout),
            $"Version line arriving ~2s after exit (past the old 100ms slice + 500ms grace) was missed, " +
            $"stdout captured: '{result.Stdout}' — the post-exit grace must extend while the buffer is " +
            $"still growing / not yet pumped, up to a hard cap well under the old ~7s bound (issue #315).");
        Assert.True(NgrokVersionProbe.IsInstalled(result),
            "Healthy ngrok whose version line arrived late within the extended grace reported not installed (issue #315).");
        Assert.True(stopwatch.Elapsed < FastBound,
            $"Probe took {stopwatch.Elapsed.TotalSeconds:0.0}s — expected well under the previous ~7s bound (< {FastBound.TotalSeconds:0}s) (issue #315).");
    }

    // ------------------------------------------------------------------
    // #315 silent pipe: nothing is ever written, a grandchild holds the
    // pipe. Silence cannot be distinguished from a starved pump that has
    // not run yet, so the extended grace polls to its hard cap — and must
    // terminate there, well under the old ~7s bound, not-installed.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Probe_SilentPipeHeldByGrandchild_TerminatesAtHardCapWellUnderOldBoundAndReportsNotInstalled()
    {
        var manager = new FakeProcessManager(WriteFakeNgrokSilentPipe());

        var stopwatch = Stopwatch.StartNew();
        var probeTask = NgrokVersionProbe.ProbeAsync(manager);
        var winner = await Task.WhenAny(probeTask, Task.Delay(TimeSpan.FromSeconds(15)));
        Assert.True(
            ReferenceEquals(winner, probeTask),
            $"Probe still running after {stopwatch.Elapsed.TotalSeconds:0.0}s — the silent-pipe drain must terminate at its hard cap (issue #315).");
        var result = await probeTask;
        stopwatch.Stop();

        Assert.False(result.TimedOut,
            "Probe process exited promptly; TimedOut must stay false (only a hung probe times out).");
        Assert.False(NgrokVersionProbe.ContainsVersionSignal(result.Stdout),
            $"Silent pipe must not contain the version signal, got: '{result.Stdout}'.");
        Assert.False(NgrokVersionProbe.IsInstalled(result),
            "Silent-pipe probe (no version line ever) reported installed.");
        Assert.True(stopwatch.Elapsed >= SilentCapFloor,
            $"Silent-pipe probe returned after {stopwatch.Elapsed.TotalSeconds:0.0}s — it gave up after the old fixed " +
            $"~600ms grace instead of polling to the hard cap. A silent buffer is indistinguishable from a starved " +
            $"pump that has not run yet, so the grace must extend to the cap when nothing was captured (issue #315).");
        Assert.True(stopwatch.Elapsed < FastBound,
            $"Silent-pipe probe took {stopwatch.Elapsed.TotalSeconds:0.0}s — the hard cap must stay well under the " +
            $"previous ~7s bound (< {FastBound.TotalSeconds:0}s) (issue #315).");
    }
}
