using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.EventBus;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #333 (held follow-ups from the PR #330 / issue #311 review):
/// 1. <c>_generation</c> must be stamped under <c>_stateLock</c> so the
///    increment is atomic with respect to the teardown checks
///    (<c>Flip*IfCurrent</c> / <c>ClearFieldsIfCurrent</c>) that read the
///    generation under the same lock — a bare <c>++_generation</c> is a
///    non-atomic read-modify-write that can lose an update or be observed
///    stale by a concurrent teardown.
/// 2. <see cref="WebServerService.StartAsync"/> /
///    <see cref="WebServerService.StopAsync"/> after
///    <see cref="WebServerService.Dispose"/> must fail cleanly under an
///    explicit disposed flag (Start returns honest <c>false</c> per its
///    existing bool contract; Stop is an idempotent no-op per its existing
///    nothing-running contract) instead of throwing an obscure
///    <see cref="ObjectDisposedException"/> from the disposed lifecycle
///    gate, or resurrecting listener/delegate state.
///
/// The generation race is scheduling-dependent under the lifecycle gate,
/// so the churn test is paired with a deterministic source-order pin
/// (stamp inside <c>lock (_stateLock)</c>), exactly like the #289 pin.
/// Runs in <see cref="SoundServiceBroadcasterCollectionDefinition"/>
/// (DisableParallelization): these tests own the process-wide static
/// broadcaster slot, exactly like the #257/#276/#289/#311 tests.
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue333WebServerGenerationAndDisposeTests
{
    // ------------------------------------------------------------------
    // 1a. Behavioural: concurrent start/stop churn. Generation samples
    // must be monotonic non-decreasing, and after a final stop every
    // generation's run task must be completed (teardown acted only on
    // the generation it owned — no orphaned listener, no stale delegate).
    // ------------------------------------------------------------------

    [Fact]
    public async Task ConcurrentStartStopChurn_GenerationMonotonic_NoOrphanedGeneration()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness();
        var generations = new List<CapturedGeneration>();
        var samples = new List<int>();
        var churnDone = 0;
        Task? poller = null;
        try
        {
            poller = Task.Run(async () =>
            {
                while (Volatile.Read(ref churnDone) == 0)
                {
                    samples.Add(ReadGeneration(harness.Server));
                    await Task.Delay(5);
                }
                samples.Add(ReadGeneration(harness.Server));
            });

            // Issue overlapping lifecycle ops without awaiting each: the
            // #311 gate serializes them, but the run-task finally (which
            // reads _generation under _stateLock) runs outside the gate.
            var ops = new List<Task>();
            for (var i = 0; i < 3; i++)
            {
                ops.Add(harness.Server.StartAsync(0));
                generations.Add(Capture(harness.Server));
                ops.Add(harness.Server.StopAsync());
                generations.Add(Capture(harness.Server));
            }

            await Task.WhenAll(ops).WaitAsync(TimeSpan.FromSeconds(60));
            generations.Add(Capture(harness.Server));
        }
        finally
        {
            Volatile.Write(ref churnDone, 1);
            if (poller != null)
            {
                try { await poller.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            }
        }

        try
        {
            // Generation never goes backwards as observed by any reader.
            for (var i = 1; i < samples.Count; i++)
            {
                Assert.True(samples[i] >= samples[i - 1],
                    $"generation went backwards during churn: {samples[i - 1]} -> {samples[i]} " +
                    $"(samples: [{string.Join(", ", samples)}])");
            }
            Assert.True(ReadGeneration(harness.Server) > 0,
                "churn performed effective starts, so generation must have been stamped");

            // Settle: a final stop must leave a fully stopped, consistent
            // state with no orphaned generation still listening.
            await harness.Server.StopAsync();
            Assert.False(harness.Server.IsRunning);
            Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);
            Assert.Null(Capture(harness.Server).App);
            Assert.Null(Capture(harness.Server).Broadcast);
            foreach (var generation in generations)
            {
                Assert.True(generation.RunTask?.IsCompleted ?? true,
                    "a captured generation's run task is still running after churn + final stop " +
                    "(orphaned Kestrel listener — teardown acted on the wrong generation)");
            }
        }
        finally
        {
            await ForceTeardownAsync(harness, generations);
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // 1b. Source pin: the ONLY write that stamps a new generation must
    // sit inside lock (_stateLock), and StopAsyncCore must not capture
    // the generation with a bare lock-free read.
    // ------------------------------------------------------------------

    [Fact]
    public void GenerationStamp_UnderStateLock_SourcePin()
    {
        var source = ReadWebServerServiceSource();

        var stamps = FindAll(source, "++_generation");
        Assert.True(stamps.Count >= 1,
            "expected at least one generation stamp (++_generation) in WebServerService");

        foreach (var stampIndex in stamps)
        {
            Assert.True(IsInsideStateLockBlock(source, stampIndex),
                "generation stamp (++_generation) is not inside a lock (_stateLock) block — " +
                "the increment must be atomic w.r.t. the under-lock teardown checks " +
                "(Flip*IfCurrent / ClearFieldsIfCurrent)");
        }

        Assert.DoesNotContain("var generation = _generation;", source);
    }

    // ------------------------------------------------------------------
    // 2a. Behavioural: Start/Stop after Dispose (never started) must
    // fail cleanly — Start honest false, Stop idempotent no-op — with
    // no listener/delegate/fields resurrected. Buggy code throws
    // ObjectDisposedException from the disposed lifecycle gate.
    // ------------------------------------------------------------------

    [Fact]
    public async Task DisposeThenStartStop_CleanFailure_NoResurrection()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness();
        try
        {
            harness.Server.Dispose();

            // Must return false, not throw ObjectDisposedException.
            Assert.False(await harness.Server.StartAsync(0),
                "StartAsync after Dispose must fail cleanly with false");

            // Must complete cleanly (idempotent no-op), not throw ODE.
            await harness.Server.StopAsync();

            Assert.False(harness.Server.IsRunning,
                "server resurrected after Dispose + StartAsync");
            Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);
            var captured = Capture(harness.Server);
            Assert.Null(captured.App);
            Assert.Null(captured.Cts);
            Assert.Null(captured.RunTask);
            Assert.Null(captured.Broadcast);
        }
        finally
        {
            try { harness.Server.Dispose(); } catch { }
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // 2b. Behavioural: Dispose while running tears the generation down,
    // and a subsequent Start/Stop still fails cleanly without
    // resurrecting a listener or the broadcast delegate.
    // ------------------------------------------------------------------

    [Fact]
    public async Task DisposeWhileRunning_ThenStartStop_CleanFailure_NoResurrection()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness();
        var generations = new List<CapturedGeneration>();
        try
        {
            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0");
            generations.Add(Capture(harness.Server));
            Assert.NotNull(AudioWebSocketBroadcaster.BroadcastAsync);

            harness.Server.Dispose();

            Assert.False(harness.Server.IsRunning);
            Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);

            Assert.False(await harness.Server.StartAsync(0),
                "StartAsync after Dispose (while previously running) must fail cleanly with false");
            await harness.Server.StopAsync();

            Assert.False(harness.Server.IsRunning,
                "server resurrected after Dispose + StartAsync");
            Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);
            var captured = Capture(harness.Server);
            Assert.Null(captured.App);
            Assert.Null(captured.Cts);
            Assert.Null(captured.RunTask);
            Assert.Null(captured.Broadcast);
            foreach (var generation in generations)
            {
                Assert.True(generation.RunTask?.IsCompleted ?? true,
                    "the disposed generation's run task is still running");
            }
        }
        finally
        {
            try { await harness.Server.StopAsync(); } catch { }
            try { harness.Server.Dispose(); } catch { }
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // 2b2. Review regression: concurrent Dispose calls racing callers
    // ALREADY QUEUED on _lifecycleGate must all complete. Disposing the
    // gate after the first disposer's stop does NOT fault queued async
    // waiters (SemaphoreSlim.Dispose leaves them hanging forever — only
    // a wait STARTED on an already-disposed semaphore throws ODE), so
    // the first disposer strands every waiter queued behind the next
    // acquirer: a shutdown hang in Dispose's own GetResult.
    //
    // Staging is deterministic. A reflection-staged slow stop
    // (non-null _cts defeats the core's nothing-to-teardown early
    // return; _runTask is a never-completing TCS task) suspends at its
    // bounded 5s run-task wait while holding the gate. Three chain
    // links queue behind the holder in order — first disposer D1, slow
    // disposer D2, victim disposer D3 — each ViaGate core likewise
    // suspending 5s on the staged run task. Generation bumps via
    // reflection during the first two windows keep each slow core's
    // ClearFieldsIfCurrent from clearing the staged fields (its
    // captured generation no longer current), so the staged slow
    // state survives until D2's core, which finally clears it.
    // Pre-fix timeline: holder releases -> D1 (slow, 5s) releases ->
    // D2 acquires and suspends 5s while D1's thread, unblocked from
    // GetResult, disposes the gate -> D2's release hits the disposed
    // gate and never signals D3, which hangs forever; the bounded
    // WhenAll below times out and fails. Post-fix (gate never
    // disposed, left for GC) D2 releases normally and D3 completes.
    // ------------------------------------------------------------------

    [Fact]
    public async Task ConcurrentDisposes_QueuedBehindInFlightStop_AllComplete_NoHang()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness();
        var stagedCts = new CancellationTokenSource();
        var stagedRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            // Generation-1 slow stop staged in the shared fields.
            RequiredField(typeof(WebServerService), "_generation").SetValue(harness.Server, 1);
            RequiredField(typeof(WebServerService), "_cts").SetValue(harness.Server, stagedCts);
            RequiredField(typeof(WebServerService), "_runTask").SetValue(harness.Server, stagedRun.Task);

            // Holder: acquires the gate synchronously, then suspends
            // for 5s at the staged run-task wait, gate held throughout.
            var holderStop = harness.Server.StopAsync();
            Assert.False(holderStop.IsCompleted,
                "staged holder stop must be in flight holding the lifecycle gate");

            // D1: flips _disposed, then queues its teardown stop first.
            var dispose1 = Task.Run(() => harness.Server.Dispose());
            await WaitUntilAsync(
                () => (bool)(RequiredField(typeof(WebServerService), "_disposed").GetValue(harness.Server)!),
                "first concurrent Dispose to flip _disposed");
            // D1's queue registration follows the flip on its own thread
            // with no intervening await; a short settle inside the 5s
            // holder window makes the queue order below deterministic.
            await Task.Delay(50);

            // Bump generation so the holder's finally (captured gen 1)
            // does not clear the staged fields D1/D2 will capture.
            RequiredField(typeof(WebServerService), "_generation").SetValue(harness.Server, 2);

            // D2 (slow link) and D3 (victim) queue behind D1, in order.
            var dispose2 = Task.Run(() => harness.Server.Dispose());
            await Task.Delay(50);
            var dispose3 = Task.Run(() => harness.Server.Dispose());

            // Holder times out (~5s) and releases to D1, whose core
            // likewise suspends ~5s on the staged run task. Bump the
            // generation during D1's window so D1's finally (captured
            // gen 2) also leaves the staged fields intact for D2.
            await Task.Delay(TimeSpan.FromSeconds(6));
            RequiredField(typeof(WebServerService), "_generation").SetValue(harness.Server, 3);

            var all = new List<Task> { holderStop, dispose1, dispose2, dispose3 };
            try
            {
                await Task.WhenAll(all).WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (TimeoutException)
            {
                Assert.Fail(
                    "a lifecycle caller queued on _lifecycleGate hung after concurrent Dispose calls — " +
                    "disposing the gate does not fault already-queued async waiters, it strands them forever");
            }

            Assert.False(harness.Server.IsRunning);
            Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);
            var captured = Capture(harness.Server);
            Assert.Null(captured.App);
            Assert.Null(captured.Cts);
            Assert.Null(captured.RunTask);
            Assert.Null(captured.Broadcast);
        }
        finally
        {
            try { await harness.Server.StopAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            try { harness.Server.Dispose(); } catch { }
            try { stagedCts.Dispose(); } catch { }
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // 2c. Source pin: an explicit disposed flag guards the public
    // lifecycle entry points (checked before the gate is awaited, so a
    // post-Dispose call never touches the disposed gate).
    // ------------------------------------------------------------------

    [Fact]
    public void DisposedFlag_GuardsStartAndStop_SourcePin()
    {
        var source = ReadWebServerServiceSource();

        Assert.Contains("bool _disposed", source);
        Assert.Contains("_disposed", source);

        var startBody = ExtractMethodBody(source, "public async Task<bool> StartAsync(int port = 5000)");
        var stopBody = ExtractMethodBody(source, "public async Task StopAsync()");
        Assert.Contains("_disposed", startBody);
        Assert.Contains("_disposed", stopBody);

        // The guard must be evaluated before the gate wait in both, so a
        // post-Dispose call cannot throw ODE from the disposed gate.
        // StopAsync delegates the gate wait to StopAsyncViaGate (Dispose's
        // teardown bypasses the public guard through that same helper),
        // so accept either form — the invariant is guard-before-gate in
        // the public entry path.
        Assert.True(
            startBody.IndexOf("_disposed", StringComparison.Ordinal)
            < startBody.IndexOf("_lifecycleGate.WaitAsync", StringComparison.Ordinal),
            "StartAsync must check the disposed flag before awaiting the lifecycle gate");
        var stopGateIndex = stopBody.IndexOf("_lifecycleGate.WaitAsync", StringComparison.Ordinal);
        if (stopGateIndex < 0)
            stopGateIndex = stopBody.IndexOf("StopAsyncViaGate()", StringComparison.Ordinal);
        Assert.True(stopGateIndex >= 0,
            "StopAsync must reach the lifecycle gate (directly or via StopAsyncViaGate)");
        Assert.True(
            stopBody.IndexOf("_disposed", StringComparison.Ordinal) < stopGateIndex,
            "StopAsync must check the disposed flag before awaiting the lifecycle gate");
    }

    // ------------------------------------------------------------------
    // Harness / helpers (mirrors the #311 harness)
    // ------------------------------------------------------------------

    private sealed class CapturedGeneration
    {
        public object? App;
        public CancellationTokenSource? Cts;
        public Task? RunTask;
        public Func<string, Task>? Broadcast;
    }

    private sealed record Harness333(WebServerService Server, EventBus Bus, ServiceProvider Provider);

    private static Harness333 CreateHarness()
    {
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();
        var server = new WebServerService(NullLogger<WebServerService>.Instance, provider);
        return new Harness333(server, eventBus, provider);
    }

    private static CapturedGeneration Capture(WebServerService server) => new()
    {
        App = RequiredField(typeof(WebServerService), "_app").GetValue(server),
        Cts = (CancellationTokenSource?)RequiredField(typeof(WebServerService), "_cts").GetValue(server),
        RunTask = (Task?)RequiredField(typeof(WebServerService), "_runTask").GetValue(server),
        Broadcast = (Func<string, Task>?)RequiredField(typeof(WebServerService), "_audioBroadcast").GetValue(server),
    };

    private static int ReadGeneration(WebServerService server)
        => (int)RequiredField(typeof(WebServerService), "_generation").GetValue(server)!;

    private static async Task ForceTeardownAsync(Harness333 harness, List<CapturedGeneration> generations)
    {
        try { generations.Add(Capture(harness.Server)); } catch { }
        try { await harness.Server.StopAsync(); } catch { }

        var seenApps = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var generation in generations)
        {
            try { generation.Cts?.Cancel(); } catch { }
            if (generation.RunTask != null)
            {
                try { await generation.RunTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }
            if (generation.App is IAsyncDisposable disposableApp && seenApps.Add(generation.App))
            {
                try { await disposableApp.DisposeAsync(); } catch { }
            }
            try { generation.Cts?.Dispose(); } catch { }
        }

        try { harness.Server.Dispose(); } catch { }
        harness.Bus.Dispose();
        harness.Provider.Dispose();
    }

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
    /// True when <paramref name="index"/> lies inside the brace block of
    /// the nearest preceding <c>lock (_stateLock)</c> (brace counting
    /// from that lock's opening brace).
    /// </summary>
    private static bool IsInsideStateLockBlock(string source, int index)
    {
        const string lockText = "lock (_stateLock)";
        var lockIndex = source.LastIndexOf(lockText, index, StringComparison.Ordinal);
        if (lockIndex < 0)
            return false;

        var openBrace = source.IndexOf('{', lockIndex + lockText.Length);
        if (openBrace < 0 || openBrace > index)
            return false;

        var depth = 0;
        for (var i = openBrace; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return index < i; // block closed before the stamp
            }
            if (i == index)
                return depth >= 1;
        }
        return false;
    }

    private static string ExtractMethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"method '{signature}' not found in WebServerService.cs");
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
           ?? throw new InvalidOperationException($"{type.Name}.{name} moved — update the #333 tests");
}
