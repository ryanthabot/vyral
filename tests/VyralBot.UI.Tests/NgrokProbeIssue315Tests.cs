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
///
/// Issue #339 pins the remaining drain branch: a buffer that grows
/// continuously (never stable for the 500ms window) keeps polling to the
/// 3s hard cap and terminates there — with the version line among the
/// growing output the verdict is installed, without it not-installed.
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

    /// <summary>
    /// Lower bound for the continuously-growing tests (#339): the flood
    /// grows the buffer in every slice and never satisfies the 500ms
    /// stability window, so the drain must
    /// poll to its 3s hard cap instead of stopping at the first stable
    /// slice. Same loose 2.4s floor rationale as <see cref="SilentCapFloor"/>.
    /// </summary>
    private static readonly TimeSpan GrowingCapFloor = TimeSpan.FromSeconds(2.4);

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

    // Grandchild for #339: emit the first line, then flood junk lines from
    // a counted cmd echo loop (self-clocking: pipe backpressure paces it
    // against the probe's pump, so the buffer grows in every 100ms slice
    // regardless of machine load — unlike a sleep-cadenced loop whose
    // startup/gaps can stall under load). 24000 lines outlasts the 3s hard
    // cap even unthrottled (~3500 lines/s to a fast consumer measured;
    // 6000 finished in ~1.7s and flaked the cap floor once); the trailing
    // ping then holds the inherited pipe open and expires on its own.
    private static string WriteFakeNgrokGrowing(bool withVersionSignal)
    {
        var dir = Path.Combine(Path.GetTempPath(), "vyral-ngrok339-growing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        var firstLine = withVersionSignal ? "ngrok version 3.5.0" : "some junk line";
        File.WriteAllText(Path.Combine(dir, "hold.cmd"),
            "@echo off\r\n" +
            "echo " + firstLine + "\r\n" +
            "set n=0\r\n" +
            ":loop\r\n" +
            "echo growing junk line\r\n" +
            "set /a n+=1\r\n" +
            "if %n% LSS 24000 goto loop\r\n" +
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

    // ------------------------------------------------------------------
    // #339 continuously growing buffer: stdout grows continuously for the
    // whole drain, so the 500ms stability window is never satisfied and
    // polling must continue to the 3s hard cap — terminating there, well
    // under the old 5s+2s bound, with the verdict decided by whether the
    // growing output contained the version line.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Probe_ContinuouslyGrowingBufferWithVersionLine_TerminatesAtHardCapAndReportsInstalled()
    {
        var manager = new FakeProcessManager(WriteFakeNgrokGrowing(withVersionSignal: true));

        var stopwatch = Stopwatch.StartNew();
        var probeTask = NgrokVersionProbe.ProbeAsync(manager);
        var winner = await Task.WhenAny(probeTask, Task.Delay(TimeSpan.FromSeconds(15)));
        Assert.True(
            ReferenceEquals(winner, probeTask),
            $"Probe still running after {stopwatch.Elapsed.TotalSeconds:0.0}s — the growing-buffer drain must terminate at its hard cap (issue #339).");
        var result = await probeTask;
        stopwatch.Stop();

        Assert.False(result.TimedOut,
            "Probe process exited promptly; TimedOut must stay false (only a hung probe times out).");
        Assert.True(NgrokVersionProbe.ContainsVersionSignal(result.Stdout),
            $"Version line in the continuously growing output was missed, stdout captured: '{result.Stdout}' (issue #339).");
        Assert.True(NgrokVersionProbe.IsInstalled(result),
            "Growing output containing the version line reported not installed (issue #339).");
        Assert.True(stopwatch.Elapsed >= GrowingCapFloor,
            $"Growing-buffer probe returned after {stopwatch.Elapsed.TotalSeconds:0.0}s — it stopped before the hard cap " +
            $"even though the buffer never had a 500ms-stable window. Continuous growth must keep polling to the cap (issue #339).");
        Assert.True(stopwatch.Elapsed < FastBound,
            $"Growing-buffer probe took {stopwatch.Elapsed.TotalSeconds:0.0}s — the hard cap must stay well under the " +
            $"previous ~7s bound (< {FastBound.TotalSeconds:0}s) (issue #339).");
    }

    [Fact]
    public async Task Probe_ContinuouslyGrowingBufferWithoutVersionLine_TerminatesAtHardCapAndReportsNotInstalled()
    {
        var manager = new FakeProcessManager(WriteFakeNgrokGrowing(withVersionSignal: false));

        var stopwatch = Stopwatch.StartNew();
        var probeTask = NgrokVersionProbe.ProbeAsync(manager);
        var winner = await Task.WhenAny(probeTask, Task.Delay(TimeSpan.FromSeconds(15)));
        Assert.True(
            ReferenceEquals(winner, probeTask),
            $"Probe still running after {stopwatch.Elapsed.TotalSeconds:0.0}s — the growing-buffer drain must terminate at its hard cap (issue #339).");
        var result = await probeTask;
        stopwatch.Stop();

        Assert.False(result.TimedOut,
            "Probe process exited promptly; TimedOut must stay false (only a hung probe times out).");
        Assert.False(NgrokVersionProbe.ContainsVersionSignal(result.Stdout),
            $"Growing junk output must not contain the version signal, got: '{result.Stdout}'.");
        Assert.False(NgrokVersionProbe.IsInstalled(result),
            "Continuously growing junk output (no version line ever) reported installed (issue #339).");
        Assert.True(stopwatch.Elapsed >= GrowingCapFloor,
            $"Growing-buffer probe returned after {stopwatch.Elapsed.TotalSeconds:0.0}s — it stopped before the hard cap " +
            $"even though the buffer never had a 500ms-stable window. Continuous growth must keep polling to the cap (issue #339).");
        Assert.True(stopwatch.Elapsed < FastBound,
            $"Growing-buffer probe took {stopwatch.Elapsed.TotalSeconds:0.0}s — the hard cap must stay well under the " +
            $"previous ~7s bound (< {FastBound.TotalSeconds:0}s) (issue #339).");
    }
}
