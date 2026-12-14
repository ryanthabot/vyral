using System;
using System.Collections.Generic;
using System.Net.Http;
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
/// Issue #311: <see cref="WebServerService"/> lifecycle is not serialized.
/// <c>_isRunning</c> is set true only at the END of
/// <see cref="WebServerService.StartAsync"/>, so two overlapping starts both
/// pass the already-running guard and unconditionally overwrite the shared
/// <c>_app</c>/<c>_cts</c>/<c>_runTask</c>/<c>_audioBroadcast</c> fields; the
/// loser's teardown then operates on the winner's fields. A Stop-vs-Start
/// overlap likewise lets the old generation's Stop finally dispose/null the
/// new generation's fields. User-visible: silent loss of browser-source
/// sounds while the server is up, or an orphaned Kestrel listener after Stop.
///
/// The overlap window is deterministic for port 0: the first
/// <see cref="WebServerService.StartAsync(int)"/> call runs synchronously
/// through building/installing its generation and suspends at the readiness
/// await, so a second call issued immediately afterwards is guaranteed to
/// overlap while <c>_isRunning</c> is still false. Capturing the first
/// generation's fields (by reflection, at that synchronous suspension point)
/// makes the orphan observable: after both starts and a Stop, the first
/// generation's run task must be completed — on the buggy code it is still
/// running (a leaked listener no field points at any more).
///
/// Runs in <see cref="SoundServiceBroadcasterCollectionDefinition"/>
/// (DisableParallelization): these tests own the process-wide static
/// broadcaster slot, exactly like the #257/#276/#289 tests.
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue311WebServerLifecycleSerializationTests
{
    // ------------------------------------------------------------------
    // Overlapping starts: StartAsync(0) suspends at the readiness await
    // with _isRunning still false, so the second call overlaps for sure.
    // Invariant: exactly one generation is accounted for — after both
    // starts complete and StopAsync runs, the captured first generation
    // must not still be running, and no broadcast/port state may be left
    // pointing at a dead or missing app.
    // ------------------------------------------------------------------

    [Fact]
    public async Task OverlappingStarts_NoOrphanedFirstGeneration()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness();
        var generations = new List<CapturedGeneration>();
        try
        {
            // First start: runs synchronously up to the readiness await and
            // suspends there with its generation installed in the fields.
            var first = harness.Server.StartAsync(0);
            var firstGeneration = Capture(harness.Server);
            generations.Add(firstGeneration);
            Assert.NotNull(firstGeneration.App);
            Assert.NotNull(firstGeneration.RunTask);

            // Second start overlaps the first (its readiness await has not
            // completed, _isRunning is still false).
            var second = harness.Server.StartAsync(0);
            generations.Add(Capture(harness.Server));

            var results = await Task.WhenAll(first, second)
                .WaitAsync(TimeSpan.FromSeconds(30));
            generations.Add(Capture(harness.Server));

            // At least the winning start must report success and leave a
            // consistent running server (the acceptance allows coalescing
            // — both true, one generation — or the loser failing cleanly).
            // Bug manifestation pinned here: with ephemeral ports (always
            // available) BOTH overlapping starts report failure, because
            // the first start to trip on the overwritten fields runs its
            // failed-start teardown against the second generation
            // (cancels its CTS, disposes its app, nulls the fields),
            // killing the winner too.
            Assert.True(results[0] || results[1],
                $"overlapping starts both reported failure (results: {results[0]}, {results[1]}) " +
                "despite ephemeral ports being always available — the loser's teardown " +
                "operated on the winner's shared _app/_cts/_runTask fields");
            Assert.True(harness.Server.IsRunning,
                "server must report running after overlapping starts where a start succeeded");
            Assert.NotNull(AudioWebSocketBroadcaster.BroadcastAsync);

            await harness.Server.StopAsync();

            // The bug: the first generation was overwritten in the shared
            // fields by the second start, so StopAsync only ever tore down
            // the second generation. The first Kestrel host keeps listening
            // as an orphan no field references any more.
            Assert.True(firstGeneration.RunTask!.IsCompleted,
                "overlapping starts orphaned the first generation: its run task is " +
                "still running after StopAsync (leaked Kestrel listener)");
            Assert.False(harness.Server.IsRunning);
            Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);
        }
        finally
        {
            await ForceTeardownAsync(harness, generations);
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // Stop-vs-Start overlap: gen1 Stop is suspended awaiting its run task
    // when gen2 Start builds and installs its fields. Invariant after both
    // settle: state is self-consistent — a successful start means a live,
    // reachable server with installed broadcast and fields; a failed start
    // means fully stopped with nothing installed. On the buggy code the
    // old Stop finally disposes/nulls gen2 fields and clears its broadcast
    // while _isRunning/_currentPort still claim gen2 is live (dead port,
    // null app/broadcast), or gen2's app is disposed under a live flag.
    // ------------------------------------------------------------------

    [Fact]
    public async Task StopVsStartOverlap_ResultingStateIsConsistent()
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
            AudioWebSocketBroadcaster.BroadcastAsync = null;
            AudioWebSocketBroadcaster.ResetClientCount();

            var harness = CreateHarness();
            var generations = new List<CapturedGeneration>();
            try
            {
                Assert.True(await harness.Server.StartAsync(0),
                    $"attempt {attempt}: gen1 start failed");
                generations.Add(Capture(harness.Server));

                // Stop runs synchronously to its run-task await (cancelled
                // gen1 token, _isRunning already false), then suspends.
                var stop = harness.Server.StopAsync();

                // Start overlaps the in-flight stop.
                var start = harness.Server.StartAsync(0);
                generations.Add(Capture(harness.Server));

                await Task.WhenAll(stop, start).WaitAsync(TimeSpan.FromSeconds(30));
                generations.Add(Capture(harness.Server));

                var current = Capture(harness.Server);
                if (harness.Server.IsRunning)
                {
                    var startResult = await start;
                    Assert.True(startResult,
                        $"attempt {attempt}: server reports running but the overlapping start did not succeed");
                    Assert.NotNull(current.App);
                    Assert.NotNull(current.Cts);
                    Assert.NotNull(current.RunTask);
                    Assert.False(current.RunTask!.IsCompleted,
                        $"attempt {attempt}: IsRunning=true but the run task has completed (stuck-true dead server)");
                    Assert.NotNull(current.Broadcast);
                    Assert.Same(current.Broadcast, AudioWebSocketBroadcaster.BroadcastAsync);
                    Assert.True(await CanConnectAsync(harness.Server.Port),
                        $"attempt {attempt}: IsRunning=true on port {harness.Server.Port} but nothing is listening there");
                }
                else
                {
                    Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);
                }

                await harness.Server.StopAsync();
                Assert.False(harness.Server.IsRunning);
                Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);
            }
            finally
            {
                await ForceTeardownAsync(harness, generations);
                AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
                AudioWebSocketBroadcaster.ResetClientCount();
            }
        }
    }

    // ------------------------------------------------------------------
    // Crash/cancel during start: cancelling the generation token while
    // StartAsync is still in flight must leave consistent state — either
    // the start reports failure and nothing is running/installed, or it
    // reports success with a live run task. _isRunning must never end up
    // true over a completed run task (stuck-true), nor false over a live
    // unaccounted listener.
    // ------------------------------------------------------------------

    [Fact]
    public async Task CancelDuringStart_ResultingStateIsConsistent()
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
            AudioWebSocketBroadcaster.BroadcastAsync = null;
            AudioWebSocketBroadcaster.ResetClientCount();

            var harness = CreateHarness();
            var generations = new List<CapturedGeneration>();
            try
            {
                var start = harness.Server.StartAsync(0);
                var generation = Capture(harness.Server);
                generations.Add(generation);

                // Cancel underneath the in-flight start, synchronously at
                // its readiness suspension point.
                generation.Cts?.Cancel();

                var result = await start.WaitAsync(TimeSpan.FromSeconds(30));
                generations.Add(Capture(harness.Server));

                // Let any exiting run task run its finally.
                if (generation.RunTask != null)
                {
                    try { await generation.RunTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
                }

                var current = Capture(harness.Server);
                if (result)
                {
                    Assert.True(harness.Server.IsRunning,
                        $"attempt {attempt}: start reported success but server is not running");
                    Assert.NotNull(current.RunTask);
                    Assert.False(current.RunTask!.IsCompleted,
                        $"attempt {attempt}: start reported success but the run task has completed (stuck-true dead server)");
                    Assert.NotNull(AudioWebSocketBroadcaster.BroadcastAsync);
                    Assert.True(await CanConnectAsync(harness.Server.Port),
                        $"attempt {attempt}: start reported success on port {harness.Server.Port} but nothing is listening there");
                }
                else
                {
                    Assert.False(harness.Server.IsRunning,
                        $"attempt {attempt}: start reported failure but server claims running");
                    Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);
                }
            }
            finally
            {
                await ForceTeardownAsync(harness, generations);
                AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
                AudioWebSocketBroadcaster.ResetClientCount();
            }
        }
    }

    // ------------------------------------------------------------------
    // Harness / helpers (mirrors the #257/#276/#289 harnesses)
    // ------------------------------------------------------------------

    private sealed class CapturedGeneration
    {
        public object? App;
        public CancellationTokenSource? Cts;
        public Task? RunTask;
        public Func<string, Task>? Broadcast;
    }

    private sealed record Harness311(WebServerService Server, EventBus Bus, ServiceProvider Provider);

    private static Harness311 CreateHarness()
    {
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();
        var server = new WebServerService(NullLogger<WebServerService>.Instance, provider);
        return new Harness311(server, eventBus, provider);
    }

    private static CapturedGeneration Capture(WebServerService server) => new()
    {
        App = RequiredField(typeof(WebServerService), "_app").GetValue(server),
        Cts = (CancellationTokenSource?)RequiredField(typeof(WebServerService), "_cts").GetValue(server),
        RunTask = (Task?)RequiredField(typeof(WebServerService), "_runTask").GetValue(server),
        Broadcast = (Func<string, Task>?)RequiredField(typeof(WebServerService), "_audioBroadcast").GetValue(server),
    };

    private static async Task<bool> CanConnectAsync(int port)
    {
        if (port <= 0)
            return false;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            await http.GetAsync($"http://localhost:{port}/");
            return true; // any HTTP response (even 404) proves a live listener
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Teardown that also reaches generations the buggy lifecycle orphaned:
    /// every captured app/CTS/run-task (deduplicated by reference) is
    /// cancelled, awaited and disposed directly, so a failing repro cannot
    /// leak a listening socket into later tests.
    /// </summary>
    private static async Task ForceTeardownAsync(Harness311 harness, List<CapturedGeneration> generations)
    {
        try { generations.Add(Capture(harness.Server)); } catch { }
        try { await harness.Server.StopAsync(); } catch { }

        var seenApps = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var seenCts = new HashSet<CancellationTokenSource>(ReferenceEqualityComparer.Instance);
        foreach (var generation in generations)
        {
            if (generation.Cts != null && seenCts.Add(generation.Cts))
            {
                try { generation.Cts.Cancel(); } catch { }
            }
            if (generation.RunTask != null)
            {
                try { await generation.RunTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }
            if (generation.App != null && seenApps.Add(generation.App))
            {
                if (generation.App is IAsyncDisposable disposableApp)
                {
                    try { await disposableApp.DisposeAsync(); } catch { }
                }
            }
            if (generation.Cts != null)
            {
                try { generation.Cts.Dispose(); } catch { }
            }
        }

        try { harness.Server.Dispose(); } catch { }
        harness.Bus.Dispose();
        harness.Provider.Dispose();
    }

    private static FieldInfo RequiredField(Type type, string name)
        => type.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
           ?? throw new InvalidOperationException($"{type.Name}.{name} moved — update the #311 tests");
}
