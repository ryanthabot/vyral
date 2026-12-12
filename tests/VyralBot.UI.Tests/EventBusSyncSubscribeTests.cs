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
        await WaitUntilAsync(() => Volatile.Read(ref received) >= 1);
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
        // elapses and it registers), plus a margin for any roll-back the
        // fail-fast path performs when that registration lands.
        await WaitUntilAsync(() => fakeImpl.RegistrationCompleted);
        Assert.True(fakeImpl.RegistrationCompleted);
        await Task.Delay(300);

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
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent => Task.CompletedTask;

        public async Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            await Task.Delay(50, cancellationToken);
            throw new InvalidOperationException("registration blew up after the await");
        }

        public void Unsubscribe(Guid subscriptionId) { }

        public int SubscriptionCount => 0;
    }

    [Fact]
    public async Task LegacyFake_FaultingAfterAwait_SubscribeFailsFastAndFaultIsContained()
    {
        IEventBus fake = new FaultingAfterAwaitFakeBus();

        Assert.Throws<NotSupportedException>(
            () => fake.Subscribe<TestEvent>(_ => Task.CompletedTask));

        // Give the in-flight task time to fault and the roll-back
        // continuation time to observe it; nothing may escape or crash.
        await Task.Delay(300);
        Assert.Equal(0, fake.SubscriptionCount);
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
