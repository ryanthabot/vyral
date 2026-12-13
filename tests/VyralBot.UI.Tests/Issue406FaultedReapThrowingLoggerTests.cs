using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.EventBus;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #406 (PR #398 review follow-up): the fault-distinguishing reap
/// log added by #390 ("Pending web server host disposal faulted on
/// reap — …") in <c>ReapPendingHostDisposalAsync</c> is NOT guarded
/// against a throwing logger, unlike the track-time continuation's
/// existing guard (#377 def 3). A throwing logger there faults the
/// lifecycle path: the exception escapes the reap (skipping the
/// still-tracked computation and the return) out of
/// StartAsyncCore/StopAsyncCore to the StartAsync/StopAsync caller —
/// even though the settled pending entries were already pruned.
/// The fix must wrap the faulted-reap log in the same try/catch guard
/// so the reap's reporting (settled entries cleared, still-tracked
/// siblings retained, honest return) happens regardless, and the next
/// lifecycle call proceeds.
///
/// Two probes:
/// 1. Direct reap (deterministic): a faulted + a cleanly-completed
///    tracked disposal are reaped while the logger throws only on the
///    "faulted on reap" line. Post-fix the reap returns true (nothing
///    still tracked), both settled entries are pruned, and the log
///    attempt is recorded — the logger fault is swallowed, not
///    propagated.
/// 2. Public lifecycle (the #390 staging): a timed-out stop tracks a
///    hanging disposal; the next StopAsync reaps it and the abandoned
///    disposal faults while the reap awaits it. Post-fix that stop
///    completes without throwing, the pending entry is cleared, and
///    a following StartAsync on a free port succeeds.
///
/// Runs in <see cref="SoundServiceBroadcasterCollectionDefinition"/>
/// (DisableParallelization): starting the real server owns the
/// process-wide static broadcaster slot, exactly like the
/// #390/#377/#372 tests.
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue406FaultedReapThrowingLoggerTests
{
    /// <summary>
    /// Logger that throws only on the faulted-reap line (the formatted
    /// message containing "faulted on reap") — the single unguarded log
    /// call under test. Every other call is recorded normally, so the
    /// track-time continuation's own (already guarded) fault line and
    /// the ordinary lifecycle logs are unaffected.
    /// </summary>
    private sealed class ThrowingOnFaultedReapLogger : ILogger<WebServerService>
    {
        private readonly object _gate = new();
        private readonly List<string> _messages = new();

        public ManualResetEventSlim FaultedReapLogAttempted { get; } = new(false);

        public IReadOnlyList<string> Messages
        {
            get { lock (_gate) return _messages.ToList(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            lock (_gate) _messages.Add(message);
            if (message.Contains("faulted on reap", StringComparison.Ordinal))
            {
                FaultedReapLogAttempted.Set();
                throw new InvalidOperationException(
                    "throwing logger fault on faulted-reap log (test #406)");
            }
        }
    }

    private sealed class ControllableDisposable406 : IAsyncDisposable
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim DisposeStarted { get; } = new(false);

        public ValueTask DisposeAsync()
        {
            DisposeStarted.Set();
            return new ValueTask(_release.Task);
        }

        public void Release() => _release.TrySetResult();

        public void Fault() =>
            _release.TrySetException(new InvalidOperationException(
                "simulated abandoned disposal fault (issue #406 probe)"));
    }

    private static FieldInfo RequiredField(string name) =>
        typeof(WebServerService).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException($"WebServerService.{name} moved — update the #406 tests");

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"Timed out waiting for {what}.");
            }
            await Task.Delay(10);
        }
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static (WebServerService Server, EventBus Bus, ServiceProvider Provider)
        CreateHarness(ThrowingOnFaultedReapLogger logger)
    {
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();
        var server = new WebServerService(logger, provider);
        return (server, eventBus, provider);
    }

    // ------------------------------------------------------------------
    // Probe 1 (deterministic, direct reap): throwing logger on the
    // faulted-reap line must not fault the reap; settled entries are
    // pruned and the reap reports nothing still tracked.
    // ------------------------------------------------------------------

    [Fact]
    public async Task FaultedReap_ThrowingLogger_DoesNotFaultReap_SettledEntriesPruned()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var logger = new ThrowingOnFaultedReapLogger();
        var (server, eventBus, provider) = CreateHarness(logger);
        try
        {
            var pendingDisposals =
                (Dictionary<int, Task>)RequiredField("_pendingDisposals").GetValue(server)!;
            var faultPort = GetFreePort();
            var okPort = GetFreePort();
            while (okPort == faultPort) okPort = GetFreePort();

            pendingDisposals[faultPort] = Task.FromException(
                new InvalidOperationException("staged disposal fault (issue #406 direct reap)"));
            pendingDisposals[okPort] = Task.CompletedTask;

            var reapMethod = typeof(WebServerService).GetMethod(
                    "ReapPendingHostDisposalAsync",
                    BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException(
                    "ReapPendingHostDisposalAsync moved — update the #406 tests");

            // Pre-fix the throwing logger's exception escapes the reap
            // (this await throws), skipping the still-tracked return.
            var reapTask = (Task<bool>)reapMethod.Invoke(server, null)!;
            var stillPending = await reapTask.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.True(logger.FaultedReapLogAttempted.IsSet,
                "the faulted-reap log line was never attempted — the probe did not stage a faulted reap");
            Assert.True(stillPending,
                "reap of fully-settled entries must report nothing still tracked");
            Assert.Empty(pendingDisposals);
        }
        finally
        {
            try { await Task.Run(() => server.Dispose()).WaitAsync(TimeSpan.FromSeconds(10)); }
            catch { }
            eventBus.Dispose();
            provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // Probe 2 (public lifecycle, #390 staging): a faulted reap reached
    // via StopAsync must not fault the stop when the logger throws on
    // the faulted-reap line; pending state clears and the next
    // lifecycle call (StartAsync) proceeds.
    // ------------------------------------------------------------------

    [Fact]
    public async Task FaultedReapViaStopAsync_ThrowingLogger_StopCompletesClearsAndNextStartProceeds()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var logger = new ThrowingOnFaultedReapLogger();
        var (server, eventBus, provider) = CreateHarness(logger);

        WebApplication? stagedApp = null;
        ControllableDisposable406? hanging = null;
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddSingleton<ControllableDisposable406>();
            stagedApp = builder.Build();
            hanging = stagedApp.Services.GetRequiredService<ControllableDisposable406>();

            RequiredField("_generation").SetValue(server, 1);
            RequiredField("_cts").SetValue(server, new CancellationTokenSource());
            RequiredField("_runTask").SetValue(server, Task.CompletedTask);
            RequiredField("_app").SetValue(server, stagedApp);

            // First stop: disposal hangs past its 5s bound and is
            // tracked pending.
            var stopTask = Task.Run(() => server.StopAsync());
            await WaitUntilAsync(() => hanging.DisposeStarted.IsSet,
                "the staged stop to reach host disposal");
            await stopTask.WaitAsync(TimeSpan.FromSeconds(15));

            var pendingDisposals =
                (System.Collections.IDictionary)RequiredField("_pendingDisposals").GetValue(server)!;
            Assert.True(pendingDisposals.Count > 0,
                "Timed-out host disposal was not tracked as pending (_pendingDisposals)");

            // Next lifecycle call reaps: signal-gated staging (no fixed
            // delay, issue #228 guard) — the reap runs under the
            // lifecycle gate, so polling the gate count to 0 proves the
            // reap lifecycle call entered the gate; fault the abandoned
            // disposal while the reap awaits it.
            var reapTask = Task.Run(() => server.StopAsync());
            var gate = (SemaphoreSlim)RequiredField("_lifecycleGate").GetValue(server)!;
            await WaitUntilAsync(() => gate.CurrentCount == 0,
                "the reap lifecycle call to enter the gate (reap awaiting the pending disposal)");

            hanging.Fault();

            // Pre-fix the faulted-reap LogWarning throws in the logger
            // and that exception escapes StopAsync (this await throws);
            // post-fix the stop completes normally.
            await reapTask.WaitAsync(TimeSpan.FromSeconds(15));

            await WaitUntilAsync(() => logger.FaultedReapLogAttempted.IsSet,
                "the faulted-reap log attempt (which throws in the logger) to happen");
            Assert.Empty(pendingDisposals);

            // And the next lifecycle call proceeds honestly.
            var freePort = GetFreePort();
            Assert.True(
                await server.StartAsync(freePort).WaitAsync(TimeSpan.FromSeconds(30)),
                "StartAsync on a free port must succeed after the throwing-logger faulted reap");
        }
        finally
        {
            hanging?.Release();
            try { await Task.Run(() => server.Dispose()).WaitAsync(TimeSpan.FromSeconds(15)); }
            catch { }
            eventBus.Dispose();
            provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }
}
