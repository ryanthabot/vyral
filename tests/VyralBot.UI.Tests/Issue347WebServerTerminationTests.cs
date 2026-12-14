using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.EventBus;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #347: three termination defects in <see cref="WebServerService"/>.
/// 1. Deadlock: no <c>ConfigureAwait(false)</c> anywhere in the file, so a
///    lifecycle await started on the WPF UI thread captures the UI
///    SynchronizationContext; <see cref="WebServerService.Dispose"/> then
///    sync-blocks on that same thread (<c>GetResult()</c>) and starves the
///    very continuation that must release the lifecycle gate.
/// 2. False success: the success path after the readiness await checks only
///    <c>runTask.IsCompleted</c> before <c>FlipRunningIfCurrent</c>/return
///    true, with no <c>_disposed</c>/run-token recheck — an in-flight start
///    can return true on an instance Dispose has already condemned.
/// 3. Unbounded gate hold: <c>app.DisposeAsync()</c> is awaited under the
///    lifecycle gate with no bound at both sites (failed-start teardown and
///    stop), so a hung host disposal blocks every queued Start/Stop/Dispose
///    forever.
///
/// Scheduling-dependent races are staged deterministically: (1) holds the
/// gate by reflection, queues a Start and then a Dispose on a real
/// single-threaded SynchronizationContext, then releases the gate — the
/// queued continuations can only run if they do not capture that context;
/// (2) flips <c>_disposed</c> by reflection while the start is provably
/// still in flight; (3) stages a host whose service disposal never
/// completes. Each behavioural test is paired with a deterministic source
/// pin, mirroring the #333 approach.
/// Runs in <see cref="SoundServiceBroadcasterCollectionDefinition"/>
/// (DisableParallelization): these tests own the process-wide static
/// broadcaster slot, exactly like the #257/#276/#289/#311/#333 tests.
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue347WebServerTerminationTests
{
    // ------------------------------------------------------------------
    // 1a. Behavioural deadlock: gate held by a third party; a Start queues
    // on the gate from the sync-context thread, then Dispose is posted to
    // that same thread and sync-blocks inside GetResult while queueing its
    // own stop behind Start. Releasing the holder can only unblock Dispose
    // if Start's (and the stop's) gate continuations run WITHOUT capturing
    // the blocked context (ConfigureAwait(false) -> thread pool). Pre-fix
    // they capture it, the pump thread is blocked in Dispose, and nothing
    // ever runs again: disposeDone never signals.
    // ------------------------------------------------------------------

    [Fact]
    public async Task DisposeOnSynchronizationContextThread_QueuedStartDoesNotDeadlock()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness();
        using var context = new SingleThreadSynchronizationContext();
        var gate = (SemaphoreSlim)RequiredField(typeof(WebServerService), "_lifecycleGate")
            .GetValue(harness.Server)!;
        var holderHeld = false;
        var holderReleased = false;
        var disposeDoneSignal = new ManualResetEventSlim(false);
        Task<bool>? startTask = null;
        try
        {
            // Third party holds the lifecycle gate.
            Assert.True(gate.Wait(0), "test setup: could not acquire the lifecycle gate");
            holderHeld = true;

            // Start from the sync-context thread: runs synchronously until
            // it suspends at the gate wait (capturing this context), then
            // the posted callback returns.
            var startReturned = new ManualResetEventSlim(false);
            context.PostAction(() =>
            {
                startTask = harness.Server.StartAsync(0);
                startReturned.Set();
            });
            Assert.True(startReturned.Wait(TimeSpan.FromSeconds(10)),
                "test setup: StartAsync never suspended on the held gate");
            Assert.False(startTask!.IsCompleted,
                "test setup: StartAsync must be queued on the gate, not completed");

            // Dispose on that same pump thread: flips _disposed, queues its
            // stop behind Start, then blocks in GetResult.
            context.PostAction(() =>
            {
                try { harness.Server.Dispose(); } catch { }
                finally { disposeDoneSignal.Set(); }
            });

            await WaitUntilAsync(
                () => ReadDisposed(harness.Server),
                "Dispose to flip _disposed on the sync-context thread");
            // Let the pump thread register its gate waiter before release.
            await Task.Delay(150);

            // Release the holder: Start is now runnable. Pre-fix its
            // continuation posts to the pump thread, which is blocked in
            // Dispose's GetResult -> permanent deadlock.
            gate.Release();
            holderReleased = true;

            var completed = disposeDoneSignal.Wait(TimeSpan.FromSeconds(10));
            Assert.True(completed,
                "Dispose deadlocked on the SynchronizationContext thread: the queued Start's " +
                "continuation captures the blocked context (missing ConfigureAwait(false)), so " +
                "the gate is never released and Dispose's GetResult never returns");

            Assert.NotNull(startTask);
            Assert.False(await startTask!.WaitAsync(TimeSpan.FromSeconds(10)),
                "a start queued behind Dispose must fail cleanly with false, not succeed");
            Assert.False(harness.Server.IsRunning);
        }
        finally
        {
            if (holderHeld && !holderReleased)
            {
                try { gate.Release(); } catch { }
            }
            if (startTask != null)
            {
                try { await startTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            }
            // Only Dispose again when the first Dispose demonstrably
            // completed — a second sync-blocking Dispose on a deadlocked
            // gate would hang this test thread forever (that IS the bug).
            if (disposeDoneSignal.IsSet)
            {
                try { harness.Server.Dispose(); } catch { }
            }
            else
            {
                try { await harness.Server.StopAsync().WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            }
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // 1b. Source pin: every await in the lifecycle file must use
    // ConfigureAwait(false) so no continuation captures a caller's
    // SynchronizationContext (WPF UI thread included).
    // ------------------------------------------------------------------

    [Fact]
    public void EveryAwait_UsesConfigureAwaitFalse_SourcePin()
    {
        var source = ReadWebServerServiceSource();

        var awaits = FindAwaitStatements(source);
        Assert.True(awaits.Count >= 10,
            $"expected at least 10 await statements in WebServerService.cs, found {awaits.Count}");
        foreach (var statement in awaits)
        {
            Assert.True(statement.Contains("ConfigureAwait(false)", StringComparison.Ordinal),
                $"await without ConfigureAwait(false) can capture a SynchronizationContext " +
                $"and deadlock against Dispose's sync block (issue #347): {statement.Trim()}");
        }
    }

    // ------------------------------------------------------------------
    // 2a. Behavioural false success: flip _disposed by reflection while a
    // real start is provably still in flight (its app installed, task not
    // completed). The start must then report failure and not install
    // running state. Pre-fix it reaches FlipRunningIfCurrent/return true
    // with no recheck and returns true on a disposed instance. Attempts
    // where the flip loses the race entirely (start already completed) are
    // discarded and retried with a fresh harness.
    // ------------------------------------------------------------------

    [Fact]
    public async Task DisposedFlippedDuringInFlightStart_StartMustNotReturnTrue()
    {
        var staged = false;
        string? lastOutcome = null;

        for (var attempt = 1; attempt <= 5 && !staged; attempt++)
        {
            var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
            AudioWebSocketBroadcaster.BroadcastAsync = null;
            AudioWebSocketBroadcaster.ResetClientCount();

            var harness = CreateHarness();
            try
            {
                var startTask = Task.Run(() => harness.Server.StartAsync(0));

                // Spin until this generation's app is installed (long
                // before ApplicationStarted can fire) or the start ends.
                while (RequiredField(typeof(WebServerService), "_app").GetValue(harness.Server) == null
                       && !startTask.IsCompleted)
                {
                    Thread.SpinWait(200);
                }

                if (startTask.IsCompleted)
                {
                    lastOutcome = $"attempt {attempt}: start completed before _app was observed";
                    continue;
                }

                // Simulate Dispose's first move mid-start.
                RequiredField(typeof(WebServerService), "_disposed").SetValue(harness.Server, true);
                if (startTask.IsCompleted)
                {
                    lastOutcome = $"attempt {attempt}: start completed in the flip window";
                    continue;
                }

                staged = true;
                var result = await startTask.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.False(result,
                    "in-flight StartAsync returned true after _disposed was flipped mid-start: " +
                    "the success path must recheck _disposed/the run token before reporting running");
                Assert.False(harness.Server.IsRunning,
                    "server reports running on a disposed instance after a mid-start Dispose flip");
                Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);
            }
            finally
            {
                // Dispose on a thread-pool thread (no captured context) so
                // cleanup itself cannot deadlock pre-fix.
                try { await Task.Run(() => harness.Server.Dispose()).WaitAsync(TimeSpan.FromSeconds(15)); }
                catch { }
                harness.Bus.Dispose();
                harness.Provider.Dispose();
                AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
                AudioWebSocketBroadcaster.ResetClientCount();
            }
        }

        Assert.True(staged,
            $"could not stage a mid-start _disposed flip in 5 attempts ({lastOutcome})");
    }

    // ------------------------------------------------------------------
    // 2a2. Behavioural false success via cancellation: register our own
    // ApplicationStarted callback that cancels this generation's CTS when
    // the token fires. Registration is staged via the #311 capture seam:
    // poll until _runTask is installed (the server's own started callback
    // is registered just before the run task is dispatched), then register
    // ours — CancellationTokenSource executes callbacks LIFO, so ours
    // runs BEFORE the server's TrySetResult callback in the same firing:
    // the token is provably cancelled before the readiness continuations
    // (RunContinuationsAsynchronously) are even scheduled, hence before
    // FlipRunningIfCurrent, while the run task has not yet completed its
    // shutdown. The start must report false, not running, and leave no
    // broadcast delegate installed. Attempts where registration loses
    // the race entirely (start already completed) are discarded/retried.
    // ------------------------------------------------------------------

    [Fact]
    public async Task CancelViaApplicationStartedCallback_StartMustNotReturnTrue()
    {
        var staged = false;

        for (var attempt = 1; attempt <= 5 && !staged; attempt++)
        {
            var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
            AudioWebSocketBroadcaster.BroadcastAsync = null;
            AudioWebSocketBroadcaster.ResetClientCount();

            var harness = CreateHarness();
            var callbackFired = new ManualResetEventSlim(false);
            try
            {
                var startTask = Task.Run(() => harness.Server.StartAsync(0));

                // Poll until the run task is installed: the server's own
                // ApplicationStarted callback (started.TrySetResult) is
                // registered immediately before that assignment, so
                // registering ours now makes ours the LIFO-first callback.
                while (!startTask.IsCompleted
                       && RequiredField(typeof(WebServerService), "_runTask").GetValue(harness.Server) == null)
                {
                    Thread.SpinWait(200);
                }
                if (startTask.IsCompleted)
                    continue;

                var lifetime = RequiredField(typeof(WebServerService), "_appLifetime")
                    .GetValue(harness.Server) as IHostApplicationLifetime;
                if (lifetime == null)
                    continue;

                var ctsField = RequiredField(typeof(WebServerService), "_cts");
                var server = harness.Server;
                using var registration = lifetime.ApplicationStarted.Register(() =>
                {
                    var cts = (CancellationTokenSource?)ctsField.GetValue(server);
                    try { cts?.Cancel(); } catch { }
                    callbackFired.Set();
                });

                if (startTask.IsCompleted)
                    continue;

                // The callback fires synchronously with ApplicationStarted;
                // wait until it has cancelled (or the start ends first).
                var winner = await Task.WhenAny(
                    startTask,
                    Task.Run(() => callbackFired.Wait(TimeSpan.FromSeconds(15))));
                if (!callbackFired.IsSet || startTask.IsCompleted)
                    continue;

                staged = true;
                var result = await startTask.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.False(result,
                    "StartAsync returned true after its run token was cancelled by the " +
                    "ApplicationStarted callback: the success path must recheck the run token");
                Assert.False(harness.Server.IsRunning,
                    "server reports running after its run token was cancelled during start");
                Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);
                Assert.Null(Capture(harness.Server).Broadcast);
            }
            finally
            {
                try { await Task.Run(() => harness.Server.Dispose()).WaitAsync(TimeSpan.FromSeconds(15)); }
                catch { }
                harness.Bus.Dispose();
                harness.Provider.Dispose();
                AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
                AudioWebSocketBroadcaster.ResetClientCount();
            }
        }

        Assert.True(staged,
            "could not stage an ApplicationStarted-callback cancellation in 5 attempts");
    }

    // ------------------------------------------------------------------
    // 2b. Source pin: between the readiness await (await started.Task)
    // and FlipRunningIfCurrent on the success path there must be a
    // recheck of _disposed and this generation's run token.
    // ------------------------------------------------------------------

    [Fact]
    public void SuccessPath_RechecksDisposedAndRunTokenBeforeFlip_SourcePin()
    {
        var source = ReadWebServerServiceSource();

        var readiness = source.IndexOf("await started.Task", StringComparison.Ordinal);
        Assert.True(readiness >= 0, "readiness await (await started.Task) not found");
        var flip = source.IndexOf("FlipRunningIfCurrent(generation)", readiness, StringComparison.Ordinal);
        Assert.True(flip > readiness,
            "FlipRunningIfCurrent(generation) not found after the readiness await");

        var segment = source.Substring(readiness, flip - readiness);
        Assert.Contains("_disposed", segment);
        Assert.Contains("runToken.IsCancellationRequested", segment);
    }

    // ------------------------------------------------------------------
    // 3a. Behavioural unbounded hold: stage a host whose service disposal
    // never completes into _app, then Stop. Pre-fix StopAsync awaits
    // app.DisposeAsync() unbounded under the gate and hangs forever;
    // post-fix the wait is bounded (~5s, like the run-task waits) and Stop
    // completes, clearing the generation.
    // ------------------------------------------------------------------

    [Fact]
    public async Task StopWithHungHostDisposal_CompletesWithinBound()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness();
        WebApplication? stagedApp = null;
        CancellationTokenSource? stagedCts = null;
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddSingleton<HangingDisposableService>();
            stagedApp = builder.Build();
            // Force creation so provider disposal actually awaits it.
            var hanging = stagedApp.Services.GetRequiredService<HangingDisposableService>();

            stagedCts = new CancellationTokenSource();
            RequiredField(typeof(WebServerService), "_generation").SetValue(harness.Server, 1);
            RequiredField(typeof(WebServerService), "_cts").SetValue(harness.Server, stagedCts);
            RequiredField(typeof(WebServerService), "_runTask").SetValue(harness.Server, Task.CompletedTask);
            RequiredField(typeof(WebServerService), "_app").SetValue(harness.Server, stagedApp);

            var stopTask = Task.Run(() => harness.Server.StopAsync());
            // Wait until the stop has acquired the gate and suspended
            // inside the hung host disposal (signalled by the hanging
            // service itself), then queue a Start behind it: the queued
            // Start can only drain if the bounded disposal releases the
            // gate (issue #347 defect 3 is a GATE hold, not just a slow stop).
            await WaitUntilAsync(
                () => hanging.DisposeStarted.IsSet,
                "the staged stop to suspend inside the hung host disposal");
            var queuedStart = Task.Run(() => harness.Server.StartAsync(0));
            try
            {
                await Task.WhenAll(stopTask, queuedStart).WaitAsync(TimeSpan.FromSeconds(25));
            }
            catch (TimeoutException)
            {
                Assert.Fail(
                    "StopAsync (and the Start queued behind it) hung beyond 25s on a host " +
                    "whose disposal never completes: app.DisposeAsync() is awaited unbounded " +
                    "under the lifecycle gate");
            }

            // The stop tore the staged generation down; the queued start
            // then built a fresh one cleanly.
            Assert.True(await queuedStart,
                "the Start queued behind the hung stop must succeed once the bounded disposal releases the gate");
            Assert.True(harness.Server.IsRunning);
        }
        finally
        {
            try { await harness.Server.StopAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            try { await Task.Run(() => harness.Server.Dispose()).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { }
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // 3b. Source pin: BOTH disposal sites (failed-start teardown and
    // StopAsyncCore) route through the shared bounded-disposal routine,
    // which bounds app.DisposeAsync() against a deadline (a single ~5s
    // total teardown budget shared with the run-task wait since issue
    // #396; the standalone DisposeAppBoundedAsync wrapper grants one full
    // budget), logs a warning on timeout, and tracks the abandoned task
    // so its eventual fault is observed (issue #366 extracted the routine
    // from the two per-site awaits so the timeout/pending/fault behaviour
    // is also pinned behaviourally at both sites — see Issue366 tests; the
    // original per-site "await app.DisposeAsync" shape is gone). Issue
    // #372 adds the reap retry on top of the same pending slot: the next
    // lifecycle call (Stop top / Start before binding) re-awaits the
    // tracked disposal (issue #424: Stop within the shared teardown
    // deadline, Start for the requested port only), pinned below
    // alongside the routine checks.
    // ------------------------------------------------------------------

    [Fact]
    public void HostDisposeAsyncAwaits_BoundedWithWarning_SourcePin()
    {
        var source = ReadWebServerServiceSource();

        // #423 item 5 (same seam as #402/#396): balanced-brace extraction
        // instead of a fixed-length slice. The slice started at the
        // DisposeAppBoundedAsync WRAPPER (~450 chars: it only forwards
        // with a fresh deadline) and spilled into
        // DisposeAppBoundedUntilAsync, which is where all four asserts
        // below actually live — the slice was load-bearing (main later
        // widened it 3000->4000 for the #433 guarded-log/track-before-log
        // expansion of the Until routine; extraction makes the window
        // moot). Extract the Until routine for the asserts and pin the
        // wrapper forward separately.
        var wrapperBody = ExtractMethodBody(source, "private async Task<bool> DisposeAppBoundedAsync");
        Assert.Contains("DisposeAppBoundedUntilAsync(", wrapperBody);
        Assert.Contains("NewTeardownDeadline()", wrapperBody);
        var helperBody = ExtractMethodBody(source, "private async Task<bool> DisposeAppBoundedUntilAsync");
        Assert.Contains("app.DisposeAsync().AsTask()", helperBody);
        Assert.Contains("WaitAsync(RemainingTeardownBudget(teardownDeadline))", helperBody);
        Assert.Contains("LogWarning", helperBody);
        Assert.Contains("TrackPendingDisposal(disposalTask, port)", helperBody);

        var callSites = FindAll(source, "DisposeAppBoundedUntilAsync(app,");
        Assert.True(callSites.Count >= 2,
            $"expected at least 2 DisposeAppBoundedUntilAsync call sites (failed-start teardown + stop), found {callSites.Count}");

        // Issue #372 reap retry: both lifecycle entries (Stop top and
        // Start before binding/refusal) re-await the tracked pending
        // disposal through ReapPendingHostDisposalAsync. Issue #424: the
        // Stop site passes the shared teardown deadline (created before
        // the reap) and the Start site passes onlyPort (requested
        // explicit port) — neither site may revert to a fresh
        // unbounded-by-sharing parameterless reap. Issue #440 supersedes
        // the port-0 half: port 0 passes completedOnly (sweep settled
        // entries, never wait on a hung other-port disposal) instead of
        // the old reap-all wait.
        var reapSites = FindAll(source, "ReapPendingHostDisposalAsync(");
        Assert.True(reapSites.Count >= 2,
            $"expected at least 2 ReapPendingHostDisposalAsync sites (stop + start), found {reapSites.Count}");
        Assert.Contains("ReapPendingHostDisposalAsync(teardownDeadline: teardownDeadline)", source);
        Assert.Contains("onlyPort: port == 0 ? null : port, completedOnly: port == 0", source);
    }

    // ------------------------------------------------------------------
    // Harness / helpers
    // ------------------------------------------------------------------

    private sealed class HangingDisposableService : IAsyncDisposable
    {
        private readonly TaskCompletionSource _never =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Signalled synchronously when disposal reaches this service.</summary>
        public ManualResetEventSlim DisposeStarted { get; } = new(false);

        public ValueTask DisposeAsync()
        {
            DisposeStarted.Set();
            return new ValueTask(_never.Task);
        }
    }

    /// <summary>
    /// A minimal single-threaded SynchronizationContext (the shape of the
    /// WPF DispatcherSynchronizationContext): work posted to it runs on one
    /// dedicated pump thread, so a sync block on that thread starves every
    /// queued continuation exactly like a blocked UI thread.
    /// </summary>
    private sealed class SingleThreadSynchronizationContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
        private readonly Thread _thread;

        public SingleThreadSynchronizationContext()
        {
            _thread = new Thread(Pump) { IsBackground = true, Name = "Issue347SyncPump" };
            _thread.Start();
        }

        public void PostAction(Action action) => Post(_ => action(), null);

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public override void Send(SendOrPostCallback d, object? state) =>
            throw new NotSupportedException("Synchronous Send is not used by async continuations.");

        private void Pump()
        {
            SynchronizationContext.SetSynchronizationContext(this);
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
            {
                try { callback(state); } catch { }
            }
        }

        public void Dispose()
        {
            try { _queue.CompleteAdding(); } catch { }
            try { _queue.Dispose(); } catch { }
        }
    }

    private sealed class CapturedGeneration
    {
        public object? App;
        public CancellationTokenSource? Cts;
        public Task? RunTask;
        public Func<string, Task>? Broadcast;
    }

    private sealed record Harness347(WebServerService Server, EventBus Bus, ServiceProvider Provider);

    private static Harness347 CreateHarness()
    {
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();
        var server = new WebServerService(NullLogger<WebServerService>.Instance, provider);
        return new Harness347(server, eventBus, provider);
    }

    private static CapturedGeneration Capture(WebServerService server) => new()
    {
        App = RequiredField(typeof(WebServerService), "_app").GetValue(server),
        Cts = (CancellationTokenSource?)RequiredField(typeof(WebServerService), "_cts").GetValue(server),
        RunTask = (Task?)RequiredField(typeof(WebServerService), "_runTask").GetValue(server),
        Broadcast = (Func<string, Task>?)RequiredField(typeof(WebServerService), "_audioBroadcast").GetValue(server),
    };

    private static bool ReadDisposed(WebServerService server)
        => (bool)RequiredField(typeof(WebServerService), "_disposed").GetValue(server)!;

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out waiting for {what}.");
            await Task.Delay(10);
        }
    }

    private static string ReadWebServerServiceSource()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        return File.ReadAllText(Path.Combine(
            root, "VyralBot/src/VyralBot.Api/Services/WebServerService.cs"));
    }

    /// <summary>
    /// Balanced-brace method-body extraction (Issue413 precedent, #423
    /// item 5): substring from the method's opening brace to its
    /// matching close, so pin asserts cannot be satisfied by
    /// neighbouring methods the way fixed-length slices could.
    /// </summary>
    private static string ExtractMethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"method '{signature}' not found");
        var openBrace = source.IndexOf('{', start);
        Assert.True(openBrace >= 0, $"method '{signature}' has no body opening brace");

        var depth = 0;
        for (var i = openBrace; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return source.Substring(openBrace, i - openBrace + 1);
            }
        }
        Assert.Fail($"method '{signature}' body never closes");
        return string.Empty;
    }

    private static List<int> FindAll(string source, string needle)
    {
        var hits = new List<int>();
        var index = 0;
        while ((index = source.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            hits.Add(index);
            index += needle.Length;
        }
        return hits;
    }

    /// <summary>
    /// Every <c>await ...;</c> statement in the file, ignoring comment
    /// lines (the file's comments mention "await" in prose). A statement
    /// runs to its terminating ';' so multi-line awaits are captured whole.
    /// </summary>
    private static List<string> FindAwaitStatements(string source)
    {
        var codeLines = new List<string>();
        foreach (var line in source.Split('\n'))
        {
            if (line.TrimStart().StartsWith("//", StringComparison.Ordinal))
                continue;
            codeLines.Add(line);
        }
        var code = string.Join("\n", codeLines);

        var statements = new List<string>();
        var index = 0;
        while ((index = code.IndexOf("await ", index, StringComparison.Ordinal)) >= 0)
        {
            var end = code.IndexOf(';', index);
            if (end < 0) break;
            statements.Add(code.Substring(index, end - index + 1));
            index = end + 1;
        }
        return statements;
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(
                    dir.FullName, "VyralBot/src/VyralBot.Api/Services/WebServerService.cs");
                if (File.Exists(candidate))
                    return dir.FullName;

                dir = dir.Parent;
            }
        }
        return null;
    }

    private static FieldInfo RequiredField(Type type, string name)
        => type.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
           ?? throw new InvalidOperationException($"{type.Name}.{name} moved — update the #347 tests");
}
