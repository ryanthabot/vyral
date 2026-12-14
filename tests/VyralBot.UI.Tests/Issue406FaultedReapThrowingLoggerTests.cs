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
/// 3./4. Issue #418 (PR #415 review follow-up): the two adjacent reap
///    lines — the timeout line ("still did not complete", entry
///    retained, reap reports pending) and the clean line ("Reaped
///    pending…", settled entry pruned, reap reports cleared) — get
///    the same try/catch guard, proven by direct-reap probes aiming
///    the throwing logger at each line in turn.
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
    /// Logger that throws only on one reap line (the formatted message
    /// containing <see cref="ThrowOnMessageSubstring"/>, "faulted on reap"
    /// by default for the original #406 probes) — the single log call
    /// under test. Every other call is recorded normally, so the
    /// track-time continuation's own (already guarded) fault line and
    /// the ordinary lifecycle logs are unaffected. The #418 probes aim
    /// it at the timeout line ("still did not complete") and the clean
    /// line ("Reaped pending").
    /// </summary>
    private sealed class ThrowingOnFaultedReapLogger : ILogger<WebServerService>
    {
        private readonly object _gate = new();
        private readonly List<string> _messages = new();

        public string ThrowOnMessageSubstring { get; set; } = "faulted on reap";

        public ManualResetEventSlim FaultedReapLogAttempted { get; } = new(false);
        public ManualResetEventSlim TimeoutReapLogAttempted { get; } = new(false);
        public ManualResetEventSlim CleanReapLogAttempted { get; } = new(false);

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
                FaultedReapLogAttempted.Set();
            if (message.Contains("still did not complete", StringComparison.Ordinal))
                TimeoutReapLogAttempted.Set();
            if (message.Contains("Reaped pending", StringComparison.Ordinal))
                CleanReapLogAttempted.Set();
            if (message.Contains(ThrowOnMessageSubstring, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "throwing logger fault on reap log (tests #406/#418)");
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

    // ------------------------------------------------------------------
    // Probe 3 (issue #418, deterministic direct reap): throwing logger
    // on the timeout line ("still did not complete") must not fault
    // the reap; the still-pending entry stays tracked (retained per
    // semantics) and the reap reports pending (false) after its bound.
    // ------------------------------------------------------------------

    [Fact]
    public async Task TimeoutReap_ThrowingLogger_DoesNotFaultReap_EntryRetained()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var logger = new ThrowingOnFaultedReapLogger
        {
            ThrowOnMessageSubstring = "still did not complete",
        };
        var (server, eventBus, provider) = CreateHarness(logger);
        try
        {
            var pendingDisposals =
                (Dictionary<int, Task>)RequiredField("_pendingDisposals").GetValue(server)!;
            var port = GetFreePort();
            var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingDisposals[port] = never.Task;

            var reapMethod = typeof(WebServerService).GetMethod(
                    "ReapPendingHostDisposalAsync",
                    BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException(
                    "ReapPendingHostDisposalAsync moved — update the #406/#418 tests");

            // Pre-fix the throwing logger's exception escapes the
            // TimeoutException catch (this await throws) instead of
            // the reap returning false with the entry retained.
            var reapTask = (Task<bool>)reapMethod.Invoke(server, null)!;
            var stillPending = await reapTask.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.True(logger.TimeoutReapLogAttempted.IsSet,
                "the timeout-reap log line was never attempted — the probe did not stage a timed-out reap");
            Assert.False(stillPending,
                "reap of a still-running disposal must report pending (false)");
            Assert.True(
                pendingDisposals.TryGetValue(port, out var tracked)
                && ReferenceEquals(tracked, never.Task),
                "still-pending entry must stay tracked after a timed-out reap despite the throwing logger");

            pendingDisposals.Remove(port);
            never.TrySetResult();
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
    // Probe 4 (issue #418, deterministic direct reap): throwing logger
    // on the clean line ("Reaped pending …") must not fault the reap;
    // the settled entry is pruned (cleared per semantics) and the reap
    // reports nothing still tracked (true).
    // ------------------------------------------------------------------

    [Fact]
    public async Task CleanReap_ThrowingLogger_DoesNotFaultReap_SettledEntryPruned()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var logger = new ThrowingOnFaultedReapLogger
        {
            ThrowOnMessageSubstring = "Reaped pending",
        };
        var (server, eventBus, provider) = CreateHarness(logger);
        try
        {
            var pendingDisposals =
                (Dictionary<int, Task>)RequiredField("_pendingDisposals").GetValue(server)!;
            var port = GetFreePort();
            pendingDisposals[port] = Task.CompletedTask;

            var reapMethod = typeof(WebServerService).GetMethod(
                    "ReapPendingHostDisposalAsync",
                    BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException(
                    "ReapPendingHostDisposalAsync moved — update the #406/#418 tests");

            // Pre-fix the throwing logger's exception escapes the reap
            // (this await throws) after the prune, faulting the
            // lifecycle caller instead of returning true.
            var reapTask = (Task<bool>)reapMethod.Invoke(server, null)!;
            var stillPending = await reapTask.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.True(logger.CleanReapLogAttempted.IsSet,
                "the clean-reap log line was never attempted — the probe did not stage a clean reap");
            Assert.True(stillPending,
                "reap of a settled disposal must report nothing still tracked");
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
}
