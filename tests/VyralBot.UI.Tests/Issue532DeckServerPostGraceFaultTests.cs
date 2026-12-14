using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Integrations.StreamStatus;
using VyralBot.UI.Services.VyralDeck;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #532 (held follow-up from PR #525/#485): DeckServer.StartAsync
/// claims running only if the run task has not completed after the 300ms
/// bind grace. A bind fault landing JUST AFTER that check (heavy load
/// delaying the fault surfacing) left _isRunning=true while the host was
/// dead, until the next lifecycle call observed it — status/broadcasts
/// claimed running on a crashed host in that window; a fault after the
/// claim likewise flipped the flag in the run task's finally but fired no
/// IsRunningChanged(false) and left the discovery responder / state pump
/// running behind a dead host.
///
/// Post-fix shape: StartAsync stamps a generation under _stateLock,
/// attaches a generation-guarded exit observer to the run task at
/// dispatch, and makes the running claim under the same lock with a
/// liveness recheck. The observer flips _isRunning=false, fires
/// IsRunningChanged(false), stops pump + discovery and logs the honest
/// fault state — but only for the still-current generation, so intentional
/// StopAsync / failed-start teardown (which advance the generation BEFORE
/// cancelling) never false-alarm.
///
/// Staging uses the internal RunTaskFactoryForTests seam (controllable
/// fake run task, per the issue acceptance): the fake faults at a chosen
/// instant — just after the grace check/claim, or already-faulted inside
/// the grace — so no timing race is involved. #485's real-Kestrel
/// inside-grace staging and #402/#411/#437 bounded teardown are covered by
/// their own suites and must stay green alongside this one.
/// </summary>
public class Issue532DeckServerPostGraceFaultTests
{
    // ------------------------------------------------------------------
    // 1. Fault just AFTER the grace check/claim: the server must flip
    //    IsRunning false, fire IsRunningChanged(false) last, stop its
    //    pump/discovery, and log the honest fault state — all within a
    //    bounded wait and WITHOUT any lifecycle call. Pre-fix the claim
    //    overwrote the dead generation (or the finally flipped the flag
    //    silently): IsRunning stayed true / no false event ever fired.
    // ------------------------------------------------------------------

    [Fact]
    public async Task RunTaskFaultJustAfterGraceCheck_RunningFlipsFalseAndStatusHonestWithinBoundedTime()
    {
        var logger = new CapturingLogger532<DeckServer>();
        var harness = CreateServer(logger);
        var runningEvents = new ConcurrentQueue<bool>();
        harness.IsRunningChanged += (_, running) => runningEvents.Enqueue(running);
        var logLines = new ConcurrentQueue<string>();
        harness.LogLine += line => logLines.Enqueue(line);

        var runTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = runTcs.Task.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default);
        var factoryUsed = new ManualResetEventSlim(false);
        harness.RunTaskFactoryForTests = token =>
        {
            factoryUsed.Set();
            token.Register(() => runTcs.TrySetCanceled());
            return runTcs.Task;
        };

        try
        {
            var port = PickFreePort();
            var started = await harness.StartAsync(port).WaitAsync(TimeSpan.FromSeconds(20));

            Assert.True(factoryUsed.IsSet,
                "staging proof: the fake run-task factory was never used — the test would pass vacuously");
            Assert.True(started);
            Assert.True(harness.IsRunning,
                "staging proof: server must report running after StartAsync returns true");
            Assert.Contains(true, runningEvents);

            // Fault lands just after the grace check + claim — the exact
            // instant #485's completed-check can no longer see.
            runTcs.SetException(new InvalidOperationException(
                "bind fault landing just after the grace check (test #532)"));

            await WaitUntilAsync(
                () => !harness.IsRunning
                      && runningEvents.Contains(false)
                      && logLines.Any(l => l.Contains("unexpectedly", StringComparison.OrdinalIgnoreCase)),
                "the post-grace fault to self-report (IsRunning=false + IsRunningChanged(false) + honest log) without a lifecycle call",
                TimeSpan.FromSeconds(3));

            Assert.False(harness.IsRunning,
                "DeckServer still reports IsRunning=true although the run task faulted just " +
                "after the grace check: the generation-guarded exit observer must flip it " +
                "false promptly without a lifecycle call (issue #532)");
            Assert.False(runningEvents.ToArray()[^1],
                "the last IsRunningChanged event must be false — status must not end on a claimed-running dead host");
            Assert.Contains(logger.Entries,
                e => e.Level == LogLevel.Error
                     && e.Message.Contains("exited unexpectedly", StringComparison.OrdinalIgnoreCase));

            // The dead generation's pump/discovery must not leak: StopAsync
            // is a no-op once _isRunning is false, so the observer stops them.
            Assert.True(GetPrivateField(harness, "_statePump") is null,
                "state pump of the dead generation was left running behind the crashed host");
            Assert.True(GetPrivateField(harness, "_discoveryUdp") is null,
                "discovery responder of the dead generation was left running behind the crashed host");
        }
        finally
        {
            harness.RunTaskFactoryForTests = null;
            try { await harness.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            try { harness.Dispose(); } catch { }
            await DisposeStagedAppAsync(harness);
        }
    }

    // ------------------------------------------------------------------
    // 2. Intentional stop must not false-alarm: StopAsync advances the
    //    generation before cancelling, so the run task's completion is
    //    the observer's stale-generation no-op — exactly one false event
    //    (StopAsync's own), clean stopped state, no "unexpectedly" log.
    // ------------------------------------------------------------------

    [Fact]
    public async Task IntentionalStop_RunTaskCompletionDoesNotFalseAlarmAsUnexpectedExit()
    {
        var logger = new CapturingLogger532<DeckServer>();
        var harness = CreateServer(logger);
        var runningEvents = new ConcurrentQueue<bool>();
        harness.IsRunningChanged += (_, running) => runningEvents.Enqueue(running);
        var logLines = new ConcurrentQueue<string>();
        harness.LogLine += line => logLines.Enqueue(line);

        var runTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factoryUsed = new ManualResetEventSlim(false);
        harness.RunTaskFactoryForTests = token =>
        {
            factoryUsed.Set();
            token.Register(() => runTcs.TrySetResult());
            return runTcs.Task;
        };

        try
        {
            var port = PickFreePort();
            var started = await harness.StartAsync(port).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(factoryUsed.IsSet,
                "staging proof: the fake run-task factory was never used");
            Assert.True(started);
            Assert.True(harness.IsRunning);

            await harness.StopAsync().WaitAsync(TimeSpan.FromSeconds(20));

            Assert.True(runTcs.Task.IsCompleted,
                "staging proof: StopAsync's cancellation never completed the fake run task — " +
                "the observer no-false-alarm leg would pass vacuously");
            Assert.False(harness.IsRunning);

            // Give the observer continuation (queued on the completed run
            // task) its chance to (wrongly) fire before asserting absence.
            await Task.Delay(TimeSpan.FromSeconds(1));

            Assert.True(runningEvents.Count(e => !e) == 1,
                "exactly one IsRunningChanged(false) (StopAsync's own) — the exit observer " +
                "must not add a false-alarm false for an intentional stop (issue #532)");
            Assert.DoesNotContain(logLines,
                l => l.Contains("unexpectedly", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(logger.Entries,
                e => e.Message.Contains("exited unexpectedly", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            harness.RunTaskFactoryForTests = null;
            try { await harness.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            try { harness.Dispose(); } catch { }
            await DisposeStagedAppAsync(harness);
        }
    }

    // ------------------------------------------------------------------
    // 3. Fault INSIDE the grace (already-completed fake): #485 semantics
    //    preserved through the new locked claim — StartAsync returns
    //    false, no running event, IsRunning false, failed-start teardown
    //    clears the generation fields. The observer (wasRunning=false)
    //    must not add a running-era false event or an unexpected-exit log.
    // ------------------------------------------------------------------

    [Fact]
    public async Task RunTaskFaultInsideGrace_StartReturnsFalseNoRunningEventTeardownClearsGeneration()
    {
        var logger = new CapturingLogger532<DeckServer>();
        var harness = CreateServer(logger);
        var runningEvents = new ConcurrentQueue<bool>();
        harness.IsRunningChanged += (_, running) => runningEvents.Enqueue(running);
        var logLines = new ConcurrentQueue<string>();
        harness.LogLine += line => logLines.Enqueue(line);

        var runTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = runTcs.Task.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default);
        runTcs.SetException(new InvalidOperationException(
            "bind fault inside the grace window (test #532)"));
        var factoryUsed = new ManualResetEventSlim(false);
        harness.RunTaskFactoryForTests = _ =>
        {
            factoryUsed.Set();
            return runTcs.Task;
        };

        try
        {
            var port = PickFreePort();
            var result = await harness.StartAsync(port).WaitAsync(TimeSpan.FromSeconds(20));

            Assert.True(factoryUsed.IsSet,
                "staging proof: the fake run-task factory was never used");
            Assert.False(result,
                "StartAsync must return false when the run task already faulted inside the grace (#485)");
            Assert.False(harness.IsRunning);
            Assert.DoesNotContain(true, runningEvents);

            // Let the observer continuation run: it observed a
            // never-claimed generation, so it must stay silent (#532).
            await Task.Delay(TimeSpan.FromSeconds(1));
            Assert.DoesNotContain(true, runningEvents);
            Assert.Empty(runningEvents.ToArray());

            Assert.Null(GetPrivateField(harness, "_runTask"));
            Assert.Null(GetPrivateField(harness, "_app"));
            await harness.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(harness.IsRunning);
        }
        finally
        {
            harness.RunTaskFactoryForTests = null;
            try { await harness.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            try { harness.Dispose(); } catch { }
            await DisposeStagedAppAsync(harness);
        }
    }

    // ------------------------------------------------------------------
    // 4. Deterministic source pin (companion to the behavioural tests):
    //    (a) the exit observer is attached at dispatch, before the
    //        running claim; (b) the claim is a locked recheck of run-task
    //        liveness + generation; (c) the observer is generation-
    //        guarded, flips + fires false + logs honestly + stops
    //        pump/discovery; (d) StopAsync stamps the next generation
    //        BEFORE cancelling the run token.
    // ------------------------------------------------------------------

    [Fact]
    public void ObserverWiring_SourcePin_AttachAtDispatchLockedClaimGenerationGuardedStop()
    {
        var source = ReadDeckServerSource();

        var startBody = SourcePin.ExtractMethodBody(source,
            "public async Task<bool> StartAsync(int port = DefaultPort)");
        var attachAt = startBody.IndexOf("AttachRunTaskExitObserver(runTask, runGeneration)", StringComparison.Ordinal);
        var claimAt = startBody.IndexOf("_isRunning = true;", StringComparison.Ordinal);
        Assert.True(attachAt >= 0,
            "StartAsync must attach the run-task exit observer at dispatch (issue #532)");
        Assert.True(claimAt > attachAt,
            "the exit observer must be attached before the _isRunning=true claim (issue #532)");

        var delayAt = startBody.IndexOf("await Task.Delay(300)", StringComparison.Ordinal);
        var lockAt = startBody.IndexOf("lock (_stateLock)", delayAt);
        Assert.True(lockAt > delayAt,
            "the running claim must sit in a locked recheck after the grace delay (issue #532)");
        var claimSegment = startBody.Substring(lockAt, claimAt - lockAt);
        Assert.Contains("runTask.IsCompleted", claimSegment);
        Assert.Contains("_runGeneration != runGeneration", claimSegment);

        var observerBody = SourcePin.ExtractMethodBody(source,
            "private void OnRunTaskExited(int generation, Task completed)");
        Assert.Contains("completed.IsFaulted", observerBody);
        Assert.Contains("_runGeneration != generation", observerBody);
        Assert.Contains("_isRunning = false", observerBody);
        Assert.Contains("IsRunningChanged?.Invoke(this, false)", observerBody);
        Assert.Contains("exited unexpectedly", observerBody);
        Assert.Contains("StopStatePump()", observerBody);
        Assert.Contains("StopDiscoveryResponder()", observerBody);

        var stopBody = SourcePin.ExtractMethodBody(source, "public async Task StopAsync()");
        var stampAt = stopBody.IndexOf("StampNextRunGeneration()", StringComparison.Ordinal);
        var cancelAt = stopBody.IndexOf("_cts.Cancel()", StringComparison.Ordinal);
        Assert.True(stampAt >= 0 && cancelAt > stampAt,
            "StopAsync must advance the run generation BEFORE cancelling the run token, " +
            "so the intentional completion cannot false-alarm (issue #532)");
    }

    // ------------------------------------------------------------------
    // Harness / helpers (mirrors the #485 CreateServer shape)
    // ------------------------------------------------------------------

    private static DeckServer CreateServer(ILogger<DeckServer> logger)
    {
        var data = new IntegrationWave8DataService();
        var pairing = new DeckPairingStore(data, NullLogger<DeckPairingStore>.Instance);
        var layout = new DeckLayoutStore(data, NullLogger<DeckLayoutStore>.Instance);
        var provider = new ServiceCollection().BuildServiceProvider();
        var obs = new ObsRemoteBridge(NullLogger<ObsRemoteBridge>.Instance);
        var executor = new DeckActionExecutor(provider, NullLogger<DeckActionExecutor>.Instance, obs);
        var live = new StreamLiveRegistry();
        return new DeckServer(logger, pairing, layout, executor, live, provider);
    }

    private static int PickFreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, TimeSpan bound)
    {
        var deadline = DateTime.UtcNow + bound;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out after {bound.TotalSeconds}s waiting for {what}.");
            await Task.Delay(20);
        }
    }

    private static object? GetPrivateField(DeckServer server, string name)
    {
        var field = typeof(DeckServer).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"DeckServer field '{name}' not found — update the #532 tests");
        return field.GetValue(server);
    }

    // The seam path builds a real WebApplication whose RunAsync never ran;
    // a crash-path StopAsync is a no-op, so dispose a still-installed host
    // here to avoid leaking it across the suite.
    private static async Task DisposeStagedAppAsync(DeckServer server)
    {
        try
        {
            if (GetPrivateField(server, "_app") is IAsyncDisposable app)
            {
                await app.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        catch
        {
        }
    }

    private static string ReadDeckServerSource()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        return File.ReadAllText(Path.Combine(
            root, "VyralBot/src/VyralBot.UI/Services/VyralDeck/DeckServer.cs"));
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(
                    dir.FullName,
                    "VyralBot/src/VyralBot.UI/Services/VyralDeck/DeckServer.cs");
                if (File.Exists(candidate))
                    return dir.FullName;

                dir = dir.Parent;
            }
        }

        return null;
    }

    private sealed class CapturingLogger532<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public IReadOnlyCollection<(LogLevel Level, string Message, Exception? Exception)> Entries
            => _entries.ToArray();

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _entries.Enqueue((logLevel, formatter(state, exception), exception));

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }
}
