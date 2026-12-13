using System.Diagnostics;
using System.Text;

namespace VyralBot.Core.Services.ProcessManagement;

/// <summary>
/// The single shared implementation of the `ngrok version` install probe
/// (issue #152 consolidation; previously triplicated in NgrokService,
/// WebServerSettingsViewModel and NgrokSetupWizardViewModel).
///
/// Semantics preserved exactly from the #104/#81 fixes:
/// - The probe runs through the tracked <see cref="IProcessManager"/>
///   (zero-orphans rule); a hung probe is killed via the manager.
/// - Stdout is captured line by line into a buffer and stderr is drained
///   but discarded (never an installed signal), with both reads started
///   BEFORE the bounded wait so a chatty probe cannot deadlock on a full
///   pipe. Nothing is read from the Process after the wait — the manager
///   disposes it on exit (issue #104).
/// - The installed signal is stdout containing <see cref="VersionSignal"/>
///   ("ngrok version"); mere non-empty output from a broken binary is not
///   enough. <see cref="IsInstalled"/> additionally honours a readable
///   ExitCode when available (NgrokService's original precedence).
/// - All waits are bounded: 5s for process exit (shared deadline), a
///   short grace for the post-exit drain, and a 2s teardown observation
///   after killing a hung probe.
///
/// Latency fix (#152 item 1, completed by #224): once the process has
/// exited, the post-exit drain no longer waits out the whole remaining
/// deadline — a grandchild holding the inherited pipe open would
/// otherwise stretch every probe to ~7s (5s drain + 2s teardown). The
/// drain gets a short grace instead, whether or not the version line
/// was captured: anything the exited process wrote before exiting
/// flushes into the buffer during the grace, and more bytes cannot turn
/// a non-version stdout into the installed signal (stderr is never a
/// signal). Hang protection is unchanged because the exit wait itself
/// is still bounded by the 5s budget, and a probe that never exits is
/// still killed via the manager and owes its teardown observation.
/// </summary>
public static class NgrokVersionProbe
{
    /// <summary>The stdout substring that marks a real `ngrok version` line.</summary>
    public const string VersionSignal = "ngrok version";

    /// <summary>Overall budget for the probe process to exit.</summary>
    private static readonly TimeSpan ProbeBudget = TimeSpan.FromSeconds(5);

    /// <summary>
    /// First post-exit drain slice: a healthy probe reaches EOF inside
    /// it (the pipe closes on exit), so no grace is spent at all. If the
    /// pumps are still open after the slice the pipe is being held by a
    /// grandchild, and the drain stops after
    /// <see cref="DrainGraceAfterExit"/> instead of polling to the deadline.
    /// </summary>
    private static readonly TimeSpan DrainPollInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Post-exit drain grace once the process has exited but a grandchild
    /// still holds the inherited pipe open: long enough for trailing pipe
    /// data written before exit to flush into the buffer, short enough
    /// that the held pipe cannot stretch the probe toward the old ~7s
    /// wall-clock. Applies whether or not the version line was captured
    /// (#224): the process has exited, so no later byte can change the
    /// verdict.
    /// </summary>
    private static readonly TimeSpan DrainGraceAfterExit = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Bounded observation of the pumps after killing a HUNG probe
    /// (teardown grace). The post-exit path does not owe this: the
    /// process already exited, so the short drain grace applies instead.
    /// </summary>
    private static readonly TimeSpan TeardownGrace = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Outcome of one probe run. <see cref="TimedOut"/> is true only when
    /// the probe process itself hung past the budget (its stdout is then
    /// null, matching the ViewModel probes' original contract); a
    /// post-exit drain timeout still reports the stdout captured before
    /// the deadline. <see cref="ExitCode"/> is null when it could not be
    /// read (the manager disposed the Process on exit — the usual path).
    /// </summary>
    public readonly record struct Result(string? Stdout, bool TimedOut, int? ExitCode);

    /// <summary>True when captured stdout contains a real version line.</summary>
    public static bool ContainsVersionSignal(string? stdout) =>
        stdout?.Contains(VersionSignal, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// NgrokService's installed decision, preserved exactly: a hung probe
    /// is not installed; a readable ExitCode decides; otherwise (the
    /// disposed-Process usual path) only a captured version line counts.
    /// </summary>
    public static bool IsInstalled(Result result)
    {
        if (result.TimedOut)
        {
            return false;
        }

        if (result.ExitCode is { } exitCode)
        {
            return exitCode == 0;
        }

        return ContainsVersionSignal(result.Stdout);
    }

    /// <summary>
    /// Runs `ngrok version` through <paramref name="processManager"/> and
    /// returns the captured stdout (null when ngrok could not be started
    /// or the probe process hung), whether the probe process itself timed
    /// out, and the exit code when readable.
    /// </summary>
    public static async Task<Result> ProbeAsync(
        IProcessManager processManager,
        CancellationToken ct = default)
    {
        Process process;
        try
        {
            process = await processManager.StartProcessAsync(new ProcessStartInfo
            {
                FileName = "ngrok",
                Arguments = "version",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return new Result(null, false, null);
        }

        var pid = process.Id;

        // The manager disposes the Process object the moment it exits, so
        // capture the readers now and never touch the Process after the
        // wait except for a best-effort ExitCode read below. Stdout is
        // captured LINE BY LINE into a buffer (not ReadToEndAsync): if a
        // drain below times out, whatever the probe already emitted
        // stays available as the installed signal. Stderr is drained but
        // never captured — its content is not an installed signal (a
        // broken binary's panic must not count).
        var stdoutBuffer = new StringBuilder();
        var bufferLock = new object();
        var outputPump = PumpLinesAsync(process.StandardOutput, stdoutBuffer, bufferLock, ct);
        var errorPump = PumpLinesAsync(process.StandardError, null, null, ct);

        using var timeout = new CancellationTokenSource(ProbeBudget);
        var deadline = DateTime.UtcNow + ProbeBudget;
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Hung probe: reap it through the manager so no child leaks,
            // then observe the reads so their teardown faults are not
            // left unobserved.
            await KillQuietlyAsync(processManager, pid).ConfigureAwait(false);
            await ObserveQuietlyAsync(TeardownGrace, outputPump, errorPump).ConfigureAwait(false);
            return new Result(null, true, null);
        }

        // Bound the post-exit drain. EOF normally arrives with process
        // exit, but a grandchild that inherited the pipe and outlives
        // ngrok would otherwise hold the reads open — the old code waited
        // out the full remaining deadline plus teardown (~7s total).
        // #152 shortened this only once the version line had been
        // captured; #224 bounds the no-version case the same way: the
        // process has exited, so after one short slice the still-open
        // pumps mean the pipe is being held, not merely slow. Trailing
        // data written before exit flushes into the buffer during the
        // grace below (the snapshot after this block picks it up), and
        // no later byte can change the verdict — a non-version stdout
        // never becomes the installed signal and stderr is never one.
        // The exit wait above keeps the full 5s budget for a genuinely
        // hung probe (killed via the manager, with its teardown
        // observation), so hang protection is unchanged.
        var pumps = Task.WhenAll(outputPump, errorPump);
        if (!pumps.IsCompleted)
        {
            var remaining = deadline - DateTime.UtcNow;
            var drained = false;
            if (remaining > TimeSpan.Zero)
            {
                var slice = remaining < DrainPollInterval ? remaining : DrainPollInterval;
                drained = await DrainWaitAsync(pumps, slice).ConfigureAwait(false);
            }

            if (!drained)
            {
                await KillQuietlyAsync(processManager, pid).ConfigureAwait(false);
                await ObserveQuietlyAsync(
                    DrainGraceAfterExit, outputPump, errorPump).ConfigureAwait(false);
            }
        }

        var stdout = Snapshot(stdoutBuffer, bufferLock);

        // Best-effort: with the real ProcessManager the ExitCode read
        // usually throws (the object was already disposed on exit). In
        // that case ExitCode is simply unavailable, and callers fall
        // back to the captured-stdout version signal.
        int? exitCode;
        try
        {
            exitCode = process.ExitCode;
        }
        catch (Exception)
        {
            exitCode = null;
        }

        return new Result(stdout, false, exitCode);
    }

    private static string Snapshot(StringBuilder buffer, object bufferLock)
    {
        lock (bufferLock)
        {
            return buffer.ToString();
        }
    }

    /// <summary>
    /// Drains one probe pipe line by line until EOF so a chatty probe cannot
    /// block on a full OS pipe, optionally capturing stdout into a locked
    /// buffer. Capturing incrementally (instead of ReadToEndAsync) means a
    /// drain that times out still leaves the version line emitted before
    /// exit available as the installed signal (#104). Every teardown fault
    /// (kill, disposal, caller cancellation) just ends the pump.
    /// </summary>
    private static async Task PumpLinesAsync(
        StreamReader reader, StringBuilder? capture, object? captureLock, CancellationToken ct)
    {
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
            {
                if (capture is not null)
                {
                    lock (captureLock!)
                    {
                        capture.AppendLine(line);
                    }
                }
            }
        }
        catch (Exception)
        {
            // Pipe torn down (process killed / disposed / caller cancelled).
        }
    }

    private static async Task KillQuietlyAsync(IProcessManager processManager, int pid)
    {
        try
        {
            await processManager.KillProcessAsync(pid, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Already gone / untracked after exit — nothing to reap.
        }
    }

    /// <summary>
    /// Waits up to <paramref name="bound"/> for the pumps to drain,
    /// returning false on expiry. WaitAsync(TimeSpan) faults with
    /// TimeoutException (the token overload uses OperationCanceledException);
    /// either expiry just means "not drained yet".
    /// </summary>
    private static async Task<bool> DrainWaitAsync(Task pumps, TimeSpan bound)
    {
        try
        {
            await pumps.WaitAsync(bound).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Observes probe read tasks after a kill, bounded, swallowing teardown
    /// faults so nothing surfaces as an unobserved task exception.
    /// </summary>
    private static async Task ObserveQuietlyAsync(TimeSpan bound, params Task[] reads)
    {
        try
        {
            await Task.WhenAll(reads).WaitAsync(bound).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Timeout or teardown race — the pumps swallow their own exits.
        }
    }
}
