using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.EventBus;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #45: IEventBus offered only Task&lt;Guid&gt; SubscribeAsync, backed by a
/// purely synchronous dictionary insert. MainViewModel's constructor therefore
/// captured subscription ids with .GetAwaiter().GetResult() (sync-over-async,
/// banned by repo rules) and fire-and-forgot a third subscription. Correctness
/// rested on SubscribeAsync happening to complete synchronously.
///
/// These tests pin the fix:
///  - a synchronous Guid Subscribe&lt;TEvent&gt;(handler) on IEventBus/EventBus
///    that registers immediately (no task to block on);
///  - Subscribe and SubscribeAsync share one registration core / registry;
///  - SubscribeAsync behaviour is unchanged for existing async callers;
///  - hand-written fakes implementing only the pre-existing members still
///    compile (default interface implementation) and work through Subscribe;
///  - MainViewModel's constructor uses the sync API for all three
///    subscriptions and stores their Guids directly (no sync-over-async).
/// </summary>
public class EventBusSyncSubscribeTests
{
    private sealed record TestEvent : EventBase
    {
        public int Value { get; init; }
    }

    /// <summary>
    /// Hand-written fake implementing ONLY the members that existed before
    /// issue #45 (no Subscribe). It must still compile against the extended
    /// IEventBus, and calling Subscribe through the interface must work
    /// (default interface implementation delegating to SubscribeAsync).
    /// </summary>
    private sealed class LegacyFakeBus : IEventBus
    {
        private readonly Dictionary<Type, List<(Guid Id, Delegate Handler)>> _subscriptions = new();

        public int SubscriptionCount => _subscriptions.Values.Sum(list => list.Count);

        public async Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            ArgumentNullException.ThrowIfNull(@event);
            if (!_subscriptions.TryGetValue(typeof(TEvent), out var handlers))
            {
                return;
            }

            foreach (var (_, handler) in handlers.ToList())
            {
                await (Task)handler.DynamicInvoke(@event)!;
            }
        }

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            ArgumentNullException.ThrowIfNull(handler);
            var id = Guid.NewGuid();
            if (!_subscriptions.TryGetValue(typeof(TEvent), out var handlers))
            {
                handlers = new List<(Guid, Delegate)>();
                _subscriptions[typeof(TEvent)] = handlers;
            }

            handlers.Add((id, handler));
            return Task.FromResult(id);
        }

        public void Unsubscribe(Guid subscriptionId)
        {
            foreach (var handlers in _subscriptions.Values)
            {
                handlers.RemoveAll(entry => entry.Id == subscriptionId);
            }
        }
    }

    [Fact]
    public async Task Subscribe_ReturnsIdSynchronously_AndHandlerRunsOnPublish()
    {
        using var bus = new EventBus(NullLogger<EventBus>.Instance);
        IEventBus iface = bus;
        var received = 0;
        var lastValue = 0;

        // Synchronous call — no Task, nothing to block on.
        Guid id = iface.Subscribe<TestEvent>(e =>
        {
            Interlocked.Increment(ref received);
            Interlocked.Exchange(ref lastValue, e.Value);
            return Task.CompletedTask;
        });

        Assert.NotEqual(Guid.Empty, id);
        Assert.Equal(1, bus.SubscriptionCount);

        await bus.PublishAsync(new TestEvent { Source = "test", Value = 42 });
        // Poll the VALUE, not the receipt counter (#228-adjacent race found
        // in the full-suite runs): the handler increments `received`
        // before exchanging `lastValue`, so waking on the counter can
        // observe lastValue still unset when the handler thread is
        // preempted between the two writes under parallel load.
        await WaitUntilAsync(() => Volatile.Read(ref lastValue) == 42);
        Assert.Equal(42, Volatile.Read(ref lastValue));

        bus.Unsubscribe(id);
        Assert.Equal(0, bus.SubscriptionCount);

        await bus.PublishAsync(new TestEvent { Source = "test", Value = 7 });
        await Task.Delay(150);
        Assert.Equal(1, Volatile.Read(ref received));
    }

    [Fact]
    public async Task SubscribeAndSubscribeAsync_ShareOneRegistry()
    {
        using var bus = new EventBus(NullLogger<EventBus>.Instance);
        IEventBus iface = bus;
        var syncHits = 0;
        var asyncHits = 0;

        var syncId = iface.Subscribe<TestEvent>(e =>
        {
            Interlocked.Increment(ref syncHits);
            return Task.CompletedTask;
        });
        var asyncId = await iface.SubscribeAsync<TestEvent>(e =>
        {
            Interlocked.Increment(ref asyncHits);
            return Task.CompletedTask;
        });

        Assert.NotEqual(Guid.Empty, syncId);
        Assert.NotEqual(Guid.Empty, asyncId);
        Assert.NotEqual(syncId, asyncId);
        Assert.Equal(2, bus.SubscriptionCount);

        await bus.PublishAsync(new TestEvent { Source = "test", Value = 1 });
        await WaitUntilAsync(() =>
            Volatile.Read(ref syncHits) >= 1 && Volatile.Read(ref asyncHits) >= 1);

        // Unsubscribing either id works the same way regardless of how it
        // was created — one shared registration core.
        bus.Unsubscribe(syncId);
        Assert.Equal(1, bus.SubscriptionCount);
        bus.Unsubscribe(asyncId);
        Assert.Equal(0, bus.SubscriptionCount);
    }

    [Fact]
    public void Subscribe_NullHandler_Throws()
    {
        using var bus = new EventBus(NullLogger<EventBus>.Instance);
        IEventBus iface = bus;

        var ex = Assert.Throws<ArgumentNullException>(() => iface.Subscribe<TestEvent>(null!));
        Assert.Equal("handler", ex.ParamName);
        Assert.Equal(0, bus.SubscriptionCount);
    }

    [Fact]
    public async Task LegacyFake_WithoutSubscribe_StillWorksViaInterface()
    {
        // Compiles only if IEventBus.Subscribe has a default implementation
        // (LegacyFakeBus does not implement Subscribe itself).
        IEventBus fake = new LegacyFakeBus();
        var received = 0;

        Guid id = fake.Subscribe<TestEvent>(e =>
        {
            received++;
            return Task.CompletedTask;
        });

        Assert.NotEqual(Guid.Empty, id);
        Assert.Equal(1, fake.SubscriptionCount);

        await fake.PublishAsync(new TestEvent { Source = "test", Value = 3 });
        Assert.Equal(1, received);

        fake.Unsubscribe(id);
        Assert.Equal(0, fake.SubscriptionCount);
    }

    /// <summary>
    /// Legacy fake whose SubscribeAsync does NOT complete synchronously.
    /// The default Subscribe must fail fast (NotSupportedException) rather
    /// than block — blocking here is exactly the deadlock/stall risk from
    /// issue #45 if this ran on a UI thread.
    /// </summary>
    private sealed class SlowFakeBus : IEventBus
    {
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent => Task.CompletedTask;

        public async Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            await Task.Delay(50, cancellationToken);
            return Guid.NewGuid();
        }

        public void Unsubscribe(Guid subscriptionId) { }

        public int SubscriptionCount => 0;
    }

    [Fact]
    public void LegacyFake_WithIncompleteSubscribeAsync_SubscribeFailsFastInsteadOfBlocking()
    {
        IEventBus fake = new SlowFakeBus();

        Assert.Throws<NotSupportedException>(
            () => fake.Subscribe<TestEvent>(_ => Task.CompletedTask));
    }

    /// <summary>
    /// Issue #113: legacy fake whose SubscribeAsync awaits before registering
    /// (or registers, then awaits). The default Subscribe fails fast, but the
    /// in-flight SubscribeAsync keeps running and registers a handler the
    /// caller never received an id for — an orphaned subscription that can
    /// never be unsubscribed. After the in-flight registration completes, no
    /// subscription may remain and the handler must never fire.
    /// </summary>
    private sealed class AwaitingFakeBus(bool registerBeforeAwait) : IEventBus
    {
        private readonly Dictionary<Type, List<(Guid Id, Delegate Handler)>> _subscriptions = new();

        public int SubscriptionCount => _subscriptions.Values.Sum(list => list.Count);

        public bool RegistrationCompleted { get; private set; }

        public async Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            if (!_subscriptions.TryGetValue(typeof(TEvent), out var handlers))
            {
                return;
            }

            foreach (var (_, handler) in handlers.ToList())
            {
                await (Task)handler.DynamicInvoke(@event)!;
            }
        }

        public async Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            ArgumentNullException.ThrowIfNull(handler);
            var id = Guid.NewGuid();

            void Register()
            {
                if (!_subscriptions.TryGetValue(typeof(TEvent), out var handlers))
                {
                    handlers = new List<(Guid, Delegate)>();
                    _subscriptions[typeof(TEvent)] = handlers;
                }

                handlers.Add((id, handler));
                RegistrationCompleted = true;
            }

            if (registerBeforeAwait)
            {
                Register();
                await Task.Delay(50, cancellationToken);
            }
            else
            {
                await Task.Delay(50, cancellationToken);
                Register();
            }

            return id;
        }

        public void Unsubscribe(Guid subscriptionId)
        {
            foreach (var handlers in _subscriptions.Values)
            {
                handlers.RemoveAll(entry => entry.Id == subscriptionId);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyFake_RegisteringAfterAwait_SubscribeDoesNotOrphanSubscription(bool registerBeforeAwait)
    {
        var fakeImpl = new AwaitingFakeBus(registerBeforeAwait);
        IEventBus fake = fakeImpl;
        var received = 0;

        var ex = Assert.Throws<NotSupportedException>(
            () => fake.Subscribe<TestEvent>(e =>
            {
                received++;
                return Task.CompletedTask;
            }));
        // Loud and actionable: names the roll-back and both supported paths.
        Assert.Contains("rolled back", ex.Message);
        Assert.Contains("await SubscribeAsync", ex.Message);

        // Let the in-flight SubscribeAsync run to completion (its await
        // elapses and it registers), then poll for the roll-back the
        // fail-fast path performs when that registration lands (#228:
        // signal-wait on the count, not a fixed post-registration sleep).
        await WaitUntilAsync(() => fakeImpl.RegistrationCompleted);
        Assert.True(fakeImpl.RegistrationCompleted);
        await WaitUntilAsync(() => fakeImpl.SubscriptionCount == 0);

        Assert.Equal(0, fakeImpl.SubscriptionCount);

        await fake.PublishAsync(new TestEvent { Source = "test", Value = 9 });
        Assert.Equal(0, received);
    }

    /// <summary>
    /// Issue #113, faulted tail: a fake whose in-flight SubscribeAsync
    /// faults after an await registered nothing the roll-back owns an ID
    /// for. Subscribe still fails fast with NotSupportedException (not the
    /// fake's later fault), and the fault is observed by the roll-back
    /// continuation instead of surfacing as unobserved.
    /// </summary>
    private sealed class FaultingAfterAwaitFakeBus : IEventBus
    {
        /// <summary>
        /// #317 item 4: recorded in a <c>finally</c> during the fault
        /// unwind — AFTER the throw, mirroring
        /// <see cref="SpeculativeFakeBus"/>'s <c>_settled</c> flag
        /// (CompleteAfterGateAsync). The pre-#317 placement signalled
        /// BEFORE the throw, so a test waking on this signal could
        /// observe the fake before its task had faulted and before the
        /// default Subscribe's ExecuteSynchronously roll-back
        /// continuation had observed the exception — the opposite of
        /// the production fault ordering (throw → task faults →
        /// continuation runs). Tests therefore gate on
        /// <see cref="SubscribeTask"/> settlement; this signal is the
        /// finally-recorded marker only.
        /// </summary>
        public TaskCompletionSource FaultSignal { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The in-flight SubscribeAsync task, kept so tests can await its deterministic fault settlement (#165/#317 pattern).</summary>
        public Task<Guid>? SubscribeTask { get; private set; }

        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent => Task.CompletedTask;

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            SubscribeTask = FaultAfterDelayAsync(cancellationToken);
            return SubscribeTask;
        }

        private async Task<Guid> FaultAfterDelayAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(50, cancellationToken);
            try
            {
                throw new InvalidOperationException("registration blew up after the await");
            }
            finally
            {
                FaultSignal.TrySetResult();
            }
        }

        public void Unsubscribe(Guid subscriptionId) { }

        public int SubscriptionCount => 0;
    }

    [Fact]
    public async Task LegacyFake_FaultingAfterAwait_SubscribeFailsFastAndFaultIsContained()
    {
        var fakeImpl = new FaultingAfterAwaitFakeBus();
        IEventBus fake = fakeImpl;

        Assert.Throws<NotSupportedException>(
            () => fake.Subscribe<TestEvent>(_ => Task.CompletedTask));

        // #317 item 4: gate on the fake's own task settlement, not on
        // FaultSignal alone. FaultSignal is set in a finally during
        // unwind (before the async builder faults the task), whereas
        // the roll-back continuation is attached ExecuteSynchronously
        // and runs inline as the task transitions to Faulted — so
        // awaiting SubscribeTask to its fault guarantees the exception
        // has been observed by the continuation (the #165 speculative-
        // fake pattern); nothing may escape or crash.
        await Assert.ThrowsAsync<InvalidOperationException>(() => fakeImpl.SubscribeTask!);
        Assert.True(fakeImpl.FaultSignal.Task.IsCompleted,
            "finally-recorded FaultSignal must be complete once the task has faulted");
        Assert.Equal(0, fake.SubscriptionCount);
    }

    /// <summary>
    /// #317 item 4 source-order pin: FaultSignal is recorded after the
    /// throw, in the finally (throw &lt; finally &lt; signal), matching
    /// the production fault ordering the behavioural test above gates
    /// on. A regression to the pre-#317 pre-throw signal fails here
    /// even on a run where the race happens not to bite.
    /// </summary>
    [Fact]
    public void FaultingAfterAwaitFake_SignalsInFinallyAfterThrow()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException("Could not locate the repo root from " + AppContext.BaseDirectory);
        var source = File.ReadAllText(Path.Combine(
            root, "tests", "VyralBot.UI.Tests", "EventBusSyncSubscribeTests.cs"));

        var fakeStart = source.IndexOf("class FaultingAfterAwaitFakeBus", StringComparison.Ordinal);
        Assert.True(fakeStart >= 0, "FaultingAfterAwaitFakeBus not found");
        var sectionEnd = source.IndexOf(
            "LegacyFake_FaultingAfterAwait_SubscribeFailsFastAndFaultIsContained",
            fakeStart, StringComparison.Ordinal);
        Assert.True(sectionEnd > fakeStart, "faulting-fake test not found after the fake");
        var section = source[fakeStart..sectionEnd];

        var throwIdx = section.IndexOf(
            "throw new InvalidOperationException(\"registration blew up after the await\")",
            StringComparison.Ordinal);
        var finallyIdx = section.IndexOf("finally", throwIdx, StringComparison.Ordinal);
        var signalIdx = section.IndexOf("FaultSignal.TrySetResult()", throwIdx, StringComparison.Ordinal);
        Assert.True(throwIdx >= 0, "fault throw not found in fake");
        Assert.True(finallyIdx > throwIdx && signalIdx > finallyIdx,
            $"FaultSignal must be recorded in a finally after the throw (throw@{throwIdx}, finally@{finallyIdx}, signal@{signalIdx})");
        Assert.Contains("SubscribeTask = FaultAfterDelayAsync", section);
    }

    // ------------------------------------------------------------------
    // Issue #147 (Part A): gating the speculative registration.
    //
    // The default Subscribe wraps the caller's handler so a registration
    // made by an in-flight SubscribeAsync that Subscribe has already
    // rejected (NotSupportedException) can never fire: not during the
    // roll-back window before the in-flight task settles, and not ever
    // after it faults/cancels/returns null (those paths own no ID, so no
    // roll-back Unsubscribe is possible there). Only a synchronously
    // completed SubscribeAsync enables the wrapped handler, just before
    // Subscribe returns its ID.
    // ------------------------------------------------------------------

    private enum SpeculativeOutcome
    {
        SucceedAfterGate,
        FaultAfterGate,
        CancelAfterGate,
        SyncCancelled,
        SyncFaulted,
        NullTask,
    }

    /// <summary>
    /// Legacy fake that registers the handler it was given immediately and
    /// then settles however <paramref name="outcome"/> says, controlled by
    /// <see cref="Gate"/> so "during the window" assertions are deterministic
    /// (no depends-on-timing sleeps in the arrange/act phase).
    /// </summary>
    private sealed class SpeculativeFakeBus(SpeculativeOutcome outcome) : IEventBus
    {
        private readonly Dictionary<Type, List<(Guid Id, Delegate Handler)>> _subscriptions = new();
        private int _settled;

        public TaskCompletionSource Gate { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool RegistrationCompleted { get; private set; }

        public bool Settled => Volatile.Read(ref _settled) != 0;

        /// <summary>
        /// Issue #165: the task handed back to the default Subscribe, kept
        /// so tests can await deterministic settlement (fault/cancel) of
        /// the in-flight registration instead of sleeping a grace period
        /// after the gate. Null only on the NullTask outcome.
        /// </summary>
        public Task<Guid>? SubscribeTask { get; private set; }

        public int SubscriptionCount => _subscriptions.Values.Sum(list => list.Count);

        private Guid Register<TEvent>(Func<TEvent, Task> handler)
            where TEvent : IEvent
        {
            var id = Guid.NewGuid();
            if (!_subscriptions.TryGetValue(typeof(TEvent), out var handlers))
            {
                handlers = new List<(Guid, Delegate)>();
                _subscriptions[typeof(TEvent)] = handlers;
            }

            handlers.Add((id, handler));
            RegistrationCompleted = true;
            return id;
        }

        public async Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            if (!_subscriptions.TryGetValue(typeof(TEvent), out var handlers))
            {
                return;
            }

            foreach (var (_, handler) in handlers.ToList())
            {
                await (Task)handler.DynamicInvoke(@event)!;
            }
        }

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            ArgumentNullException.ThrowIfNull(handler);
            switch (outcome)
            {
                case SpeculativeOutcome.SyncCancelled:
                    Register(handler);
                    SubscribeTask = Task.FromCanceled<Guid>(new CancellationToken(true));
                    return SubscribeTask;
                case SpeculativeOutcome.SyncFaulted:
                    Register(handler);
                    SubscribeTask = Task.FromException<Guid>(
                        new InvalidOperationException("sync registration fault"));
                    return SubscribeTask;
                case SpeculativeOutcome.NullTask:
                    Register(handler);
                    SubscribeTask = null;
                    return null!;
                default:
                    SubscribeTask = CompleteAfterGateAsync(handler);
                    return SubscribeTask;
            }
        }

        private async Task<Guid> CompleteAfterGateAsync<TEvent>(Func<TEvent, Task> handler)
            where TEvent : IEvent
        {
            var id = Register(handler);
            try
            {
                await Gate.Task.ConfigureAwait(false);
                switch (outcome)
                {
                    case SpeculativeOutcome.FaultAfterGate:
                        throw new InvalidOperationException("registration faulted after the gate");
                    case SpeculativeOutcome.CancelAfterGate:
                        throw new TaskCanceledException("registration cancelled after the gate");
                    default:
                        return id;
                }
            }
            finally
            {
                Volatile.Write(ref _settled, 1);
            }
        }

        public void Unsubscribe(Guid subscriptionId)
        {
            foreach (var handlers in _subscriptions.Values)
            {
                handlers.RemoveAll(entry => entry.Id == subscriptionId);
            }
        }
    }

    [Fact]
    public async Task Subscribe_SpeculativeRegistrationSucceedingLater_HandlerMutedDuringRollBackWindow()
    {
        var fakeImpl = new SpeculativeFakeBus(SpeculativeOutcome.SucceedAfterGate);
        IEventBus fake = fakeImpl;
        var received = 0;

        Assert.Throws<NotSupportedException>(
            () => fake.Subscribe<TestEvent>(e =>
            {
                received++;
                return Task.CompletedTask;
            }));
        Assert.True(fakeImpl.RegistrationCompleted);

        // The registration is live in the fake right now, but the in-flight
        // SubscribeAsync has not settled and Subscribe already rejected it:
        // the speculative handler must not fire during the roll-back window.
        await fake.PublishAsync(new TestEvent { Source = "test", Value = 1 });
        Assert.Equal(0, received);

        fakeImpl.Gate.SetResult();
        await WaitUntilAsync(() => fakeImpl.SubscriptionCount == 0);
        Assert.Equal(0, fakeImpl.SubscriptionCount);

        await fake.PublishAsync(new TestEvent { Source = "test", Value = 2 });
        Assert.Equal(0, received);
    }

    [Fact]
    public async Task Subscribe_SpeculativeRegistrationFaultingLater_HandlerNeverFires()
    {
        var fakeImpl = new SpeculativeFakeBus(SpeculativeOutcome.FaultAfterGate);
        IEventBus fake = fakeImpl;
        var received = 0;

        Assert.Throws<NotSupportedException>(
            () => fake.Subscribe<TestEvent>(e =>
            {
                received++;
                return Task.CompletedTask;
            }));

        // During the window, before the fault lands. The entry is present
        // in the fake's registry right now but muted by the gate.
        await fake.PublishAsync(new TestEvent { Source = "test", Value = 1 });
        Assert.Equal(0, received);
        Assert.Equal(1, fakeImpl.SubscriptionCount);

        fakeImpl.Gate.SetResult();
        // Issue #165: await the fake's own task for deterministic
        // settlement (its ExecuteSynchronously roll-back continuation has
        // run by completion) instead of a grace-period sleep.
        await Assert.ThrowsAsync<InvalidOperationException>(() => fakeImpl.SubscribeTask!);
        Assert.True(fakeImpl.Settled);

        // After the fault there is no ID to roll back with, so only the gate
        // can keep this handler silent — forever. Issue #165 pin: the
        // muted entry remains in this broken fake's registry (the caller
        // was never issued an ID to unsubscribe with, and production
        // EventBus never registers speculatively), so SubscriptionCount
        // stays 1 — but it is inert: repeated publishes deliver nothing
        // and the count does not change.
        Assert.Equal(1, fakeImpl.SubscriptionCount);
        await fake.PublishAsync(new TestEvent { Source = "test", Value = 2 });
        Assert.Equal(0, received);
        Assert.Equal(1, fakeImpl.SubscriptionCount);
        await fake.PublishAsync(new TestEvent { Source = "test", Value = 3 });
        Assert.Equal(0, received);
        Assert.Equal(1, fakeImpl.SubscriptionCount);
    }

    [Fact]
    public async Task Subscribe_SpeculativeRegistrationCancellingLater_HandlerNeverFires()
    {
        var fakeImpl = new SpeculativeFakeBus(SpeculativeOutcome.CancelAfterGate);
        IEventBus fake = fakeImpl;
        var received = 0;

        Assert.Throws<NotSupportedException>(
            () => fake.Subscribe<TestEvent>(e =>
            {
                received++;
                return Task.CompletedTask;
            }));

        await fake.PublishAsync(new TestEvent { Source = "test", Value = 1 });
        Assert.Equal(0, received);
        Assert.Equal(1, fakeImpl.SubscriptionCount);

        fakeImpl.Gate.SetResult();
        // Issue #165: deterministic settlement via the fake's own task
        // (see the faulted variant), no grace-period sleep.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fakeImpl.SubscribeTask!);
        Assert.True(fakeImpl.Settled);

        // Issue #165 inert pin (see the faulted variant): no ID was ever
        // issued, so the muted entry stays in the fake's registry at
        // count 1, delivers nothing, and the count is stable.
        Assert.Equal(1, fakeImpl.SubscriptionCount);
        await fake.PublishAsync(new TestEvent { Source = "test", Value = 2 });
        Assert.Equal(0, received);
        Assert.Equal(1, fakeImpl.SubscriptionCount);
        await fake.PublishAsync(new TestEvent { Source = "test", Value = 3 });
        Assert.Equal(0, received);
        Assert.Equal(1, fakeImpl.SubscriptionCount);
    }

    [Fact]
    public async Task Subscribe_SynchronouslyCancelledTask_ThrowsCancellationAndHandlerNeverFires()
    {
        var fakeImpl = new SpeculativeFakeBus(SpeculativeOutcome.SyncCancelled);
        IEventBus fake = fakeImpl;
        var received = 0;

        // A synchronously-completed (cancelled) SubscribeAsync surfaces its
        // original cancellation from Subscribe, not NotSupportedException.
        Assert.ThrowsAny<OperationCanceledException>(
            () => fake.Subscribe<TestEvent>(e =>
            {
                received++;
                return Task.CompletedTask;
            }));

        // The fake registered before returning the cancelled task, but no ID
        // was ever handed out, so the handler must stay gated off.
        await fake.PublishAsync(new TestEvent { Source = "test", Value = 1 });
        Assert.Equal(0, received);

        // Issue #165 inert pin: the muted entry remains in the fake's
        // registry at count 1 (no ID exists to roll back with), delivers
        // nothing on repeated publishes, and the count is stable.
        Assert.Equal(1, fakeImpl.SubscriptionCount);
        await fake.PublishAsync(new TestEvent { Source = "test", Value = 2 });
        Assert.Equal(0, received);
        Assert.Equal(1, fakeImpl.SubscriptionCount);
    }

    [Fact]
    public async Task Subscribe_SynchronouslyFaultedTask_ThrowsOriginalFaultAndHandlerNeverFires()
    {
        var fakeImpl = new SpeculativeFakeBus(SpeculativeOutcome.SyncFaulted);
        IEventBus fake = fakeImpl;
        var received = 0;

        var ex = Assert.Throws<InvalidOperationException>(
            () => fake.Subscribe<TestEvent>(e =>
            {
                received++;
                return Task.CompletedTask;
            }));
        Assert.Contains("sync registration fault", ex.Message);

        await fake.PublishAsync(new TestEvent { Source = "test", Value = 1 });
        Assert.Equal(0, received);

        // Issue #165 inert pin: see SyncCancelled — muted entry pinned at
        // count 1, inert across repeated publishes.
        Assert.Equal(1, fakeImpl.SubscriptionCount);
        await fake.PublishAsync(new TestEvent { Source = "test", Value = 2 });
        Assert.Equal(0, received);
        Assert.Equal(1, fakeImpl.SubscriptionCount);
    }

    [Fact]
    public async Task Subscribe_NullTaskFromSubscribeAsync_HandlerNeverFires()
    {
        var fakeImpl = new SpeculativeFakeBus(SpeculativeOutcome.NullTask);
        IEventBus fake = fakeImpl;
        var received = 0;

        // A broken fake returning a null task: Subscribe still fails fast
        // with NotSupportedException (it cannot return an ID), and the
        // handler the fake registered before returning null must not fire.
        Assert.Throws<NotSupportedException>(
            () => fake.Subscribe<TestEvent>(e =>
            {
                received++;
                return Task.CompletedTask;
            }));

        await fake.PublishAsync(new TestEvent { Source = "test", Value = 1 });
        Assert.Equal(0, received);

        // Issue #165 inert pin: see SyncCancelled — muted entry pinned at
        // count 1, inert across repeated publishes.
        Assert.Equal(1, fakeImpl.SubscriptionCount);
        await fake.PublishAsync(new TestEvent { Source = "test", Value = 2 });
        Assert.Equal(0, received);
        Assert.Equal(1, fakeImpl.SubscriptionCount);
    }

    [Fact]
    public void MainViewModel_Constructor_UsesSyncSubscribeWithoutBlocking()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        var path = Path.Combine(root, "VyralBot/src/VyralBot.UI/ViewModels/MainViewModel.cs");
        Assert.True(File.Exists(path), $"Expected source file at {path}");
        var source = File.ReadAllText(path);

        // No sync-over-async capture of subscription ids in the constructor.
        Assert.DoesNotContain("SubscribeAsync<NavigateToPageEvent>", source);
        Assert.DoesNotContain("SubscribeAsync<PlatformConnectionChangedEvent>", source);
        Assert.DoesNotContain("SubscribeAsync<ProfileSwitchedEvent>", source);
        Assert.DoesNotContain(".GetAwaiter().GetResult()", source);

        // All three constructor subscriptions use the synchronous API and
        // store their Guids directly.
        Assert.Contains("Subscribe<NavigateToPageEvent>", source);
        Assert.Contains("Subscribe<PlatformConnectionChangedEvent>", source);
        Assert.Contains("Subscribe<ProfileSwitchedEvent>", source);
        Assert.Contains("_navigateToPageSubscriptionId = eventBus.Subscribe<NavigateToPageEvent>", source);
        Assert.Contains("_platformConnectionSubscriptionId = eventBus.Subscribe<PlatformConnectionChangedEvent>", source);
        Assert.Contains("_profileSwitchedSubscriptionId = eventBus.Subscribe<ProfileSwitchedEvent>", source);
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, "VyralBot/src/VyralBot.UI/ViewModels/MainViewModel.cs");
                if (File.Exists(candidate))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        return null;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }
    }
}
