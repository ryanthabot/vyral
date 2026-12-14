using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TwitchLib.EventSub.Websockets;
using TwitchLib.EventSub.Websockets.Core.EventArgs.Channel;
using TwitchLib.EventSub.Websockets.Extensions;
using TwitchLib.EventSub.Websockets.Core.Models;
using VyralBot.Core.Services.EventBus;
using VyralBot.Data;
using VyralBot.Data.Entities;
using VyralBot.Integrations.Twitch;
using VyralBot.Integrations.Twitch.Events;
using Xunit;
using FollowPayload = TwitchLib.EventSub.Core.SubscriptionTypes.Channel.ChannelFollow;
using SubscribePayload = TwitchLib.EventSub.Core.SubscriptionTypes.Channel.ChannelSubscribe;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #55: Twitch follow/subscribe handlers run concurrently as
/// fire-and-forget (<c>_ = SafeHandleAsync(...)</c>) and each performs an
/// unsynchronised read-modify-write of the persisted
/// <c>twitch-followercount</c> / <c>twitch-subscribercount</c> variables
/// across two awaits (GetVariableByNameAsync, then
/// UpdateVariableValueAsync(count + 1)). Simultaneous events (raid, hype
/// train) both read the same count and write count+1, silently losing
/// increments.
///
/// The fake data service below snapshots the stored value at Get entry
/// and then blocks on a test-controlled gate — mirroring a real DB read
/// whose result is fixed at query time, with the read-modify-write window
/// held open deterministically instead of by wall-clock delay — so
/// concurrent pre-fix handlers deterministically collide. The fixed
/// contract: N concurrent follows move the counter by exactly N (and
/// likewise for subscribes), and each event is still published exactly
/// once (#52 behaviour preserved).
///
/// Issue #227: the previous harness widened the window with
/// Task.Delay(40/10) and awaited completion by polling FollowCount
/// against a 15s deadline that silently returned on expiry — under
/// full-suite parallel load the handlers (fire-and-forget on the thread
/// pool) could legitimately finish past that deadline and the test then
/// failed on a stale count. Completion is now awaited on a TCS signal
/// from the bus; the only timeout is a 60s diagnostic backstop so a
/// genuinely broken dispatch fails loudly instead of hanging the suite
/// (same pattern as the #212 TimerGating deflake). Correctness never
/// depends on the backstop: see TwitchCounterFlakeProbeTests, which
/// holds completion past the old 15s deadline and still passes.
/// </summary>
public class TwitchCounterConcurrencyTests
{
    private const int ConcurrentEvents = 20;
    private const int InitialFollowers = 100;
    private const int InitialSubscribers = 50;

    /// <summary>Diagnostic backstop only — completion is signal-gated, never deadline-gated.</summary>
    internal static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// In-memory IDataService with real variable behavior for the two
    /// Twitch counters. Interface REIMPLEMENTATION over the wave-2 fake
    /// (same pattern as Wave10GiveawayDataService) so calls through
    /// IDataService bind to the <c>new</c> members below.
    ///
    /// Every read snapshots the stored value under the lock (fixed at
    /// query time, like a DB SELECT result) and then awaits
    /// <see cref="ReleaseReads"/>; the test completes that gate only
    /// after firing all handlers synchronously. Handlers run until their
    /// first incomplete await, so at release time either the production
    /// gate has serialised the handlers (exactly one holder inside the
    /// read-modify-write, the rest queued) or — if the #59 gate ever
    /// regresses away — every handler has already snapshotted the same
    /// stale value and all writes collide deterministically. Reads after
    /// release observe the completed gate and never block.
    /// </summary>
    internal sealed class CounterRaceDataService : Wave2TestDataService, IDataService
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase)
        {
            ["twitch-followercount"] = InitialFollowers.ToString(),
            ["twitch-subscribercount"] = InitialSubscribers.ToString()
        };

        /// <summary>Completed by the first read: a handler is inside the read-modify-write.</summary>
        public TaskCompletionSource<object?> FirstGetEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completed by the test to let snapshotted reads return.</summary>
        public TaskCompletionSource<object?> ReleaseReads { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string? SnapshotValue(string name)
        {
            lock (_gate)
            {
                return _values.TryGetValue(name, out var value) ? value : null;
            }
        }

        public new async Task<Variable?> GetVariableByNameAsync(string name)
        {
            string? snapshot;
            lock (_gate)
            {
                snapshot = _values.TryGetValue(name, out var value) ? value : null;
            }

            FirstGetEntered.TrySetResult(null);
            await ReleaseReads.Task.ConfigureAwait(false);

            if (snapshot == null)
            {
                return null;
            }

            return new Variable
            {
                Id = name,
                Name = name,
                DisplayName = name,
                Category = "Twitch",
                Value = snapshot
            };
        }

        public new Task UpdateVariableValueAsync(string name, string? value)
        {
            lock (_gate)
            {
                _values[name] = value ?? string.Empty;
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Thread-safe bus that counts follow/subscribe publishes and signals
    /// completion on a TCS when the expected count is reached, so tests
    /// await the signal instead of polling against a wall-clock deadline.
    /// </summary>
    internal sealed class CountingBus(int expectedPublishes) : IEventBus
    {
        public int FollowCount;
        public int SubscribeCount;
        public readonly ConcurrentBag<object> Published = new();

        public TaskCompletionSource<object?> FollowCompletion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<object?> SubscribeCompletion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            if (@event is TwitchFollowEvent)
            {
                if (Interlocked.Increment(ref FollowCount) >= expectedPublishes)
                {
                    FollowCompletion.TrySetResult(null);
                }
            }
            else if (@event is TwitchSubscribeEvent)
            {
                if (Interlocked.Increment(ref SubscribeCount) >= expectedPublishes)
                {
                    SubscribeCompletion.TrySetResult(null);
                }
            }

            Published.Add(@event!);
            return Task.CompletedTask;
        }

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
            => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }

        public int SubscriptionCount => 0;
    }

    [Fact]
    public async Task ConcurrentFollows_DoNotLoseIncrements()
    {
        var data = new CounterRaceDataService();
        var bus = new CountingBus(ConcurrentEvents);
        var (service, handler, provider) = CreateService(data, bus, "ChannelFollow");

        try
        {
            // Firing is synchronous up to each handler's first incomplete
            // await (the gated read / the production gate), so after this
            // loop the interleaving is fully determined — see
            // CounterRaceDataService. No sleeps anywhere in this harness.
            for (var i = 0; i < ConcurrentEvents; i++)
            {
                handler.DynamicInvoke(null, MakeFollowArgs($"viewer{i}"));
            }

            await data.FirstGetEntered.Task.WaitAsync(SignalTimeout);
            data.ReleaseReads.TrySetResult(null);

            await bus.FollowCompletion.Task.WaitAsync(SignalTimeout);

            Assert.Equal(ConcurrentEvents, Volatile.Read(ref bus.FollowCount));
            Assert.Equal(
                (InitialFollowers + ConcurrentEvents).ToString(),
                data.SnapshotValue("twitch-followercount"));
        }
        finally
        {
            // Release even on failure so no handler is left blocked on the
            // gate (per-test isolation: nothing leaks into other tests).
            data.ReleaseReads.TrySetResult(null);
            service.Dispose();
            provider.Dispose();
        }
    }

    [Fact]
    public async Task ConcurrentSubscribes_DoNotLoseIncrements()
    {
        var data = new CounterRaceDataService();
        var bus = new CountingBus(ConcurrentEvents);
        var (service, handler, provider) = CreateService(data, bus, "ChannelSubscribe");

        try
        {
            for (var i = 0; i < ConcurrentEvents; i++)
            {
                handler.DynamicInvoke(null, MakeSubscribeArgs($"viewer{i}"));
            }

            await data.FirstGetEntered.Task.WaitAsync(SignalTimeout);
            data.ReleaseReads.TrySetResult(null);

            await bus.SubscribeCompletion.Task.WaitAsync(SignalTimeout);

            Assert.Equal(ConcurrentEvents, Volatile.Read(ref bus.SubscribeCount));
            Assert.Equal(
                (InitialSubscribers + ConcurrentEvents).ToString(),
                data.SnapshotValue("twitch-subscribercount"));
        }
        finally
        {
            data.ReleaseReads.TrySetResult(null);
            service.Dispose();
            provider.Dispose();
        }
    }

    // ----------------------------------------------------------------------
    // Helpers
    // ----------------------------------------------------------------------

    internal static (TwitchEventSubService Service, Delegate Handler, ServiceProvider Provider) CreateService(
        CounterRaceDataService data, CountingBus bus, string eventFieldName)
    {
        var clientProvider = new ServiceCollection()
            .AddLogging()
            .AddTwitchLibEventSubWebsockets()
            .BuildServiceProvider();
        var client = clientProvider.GetRequiredService<EventSubWebsocketClient>();
        var service = new TwitchEventSubService(
            NullLogger<TwitchEventSubService>.Instance, bus, data, client);

        var field = typeof(EventSubWebsocketClient).GetField(
                eventFieldName, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{eventFieldName} event moved — update the #55 tests");
        var handler = field.GetValue(client) as Delegate
            ?? throw new InvalidOperationException(
                $"no {eventFieldName} subscribers — service did not subscribe");

        return (service, handler, clientProvider);
    }

    internal static ChannelFollowArgs MakeFollowArgs(string username)
        => new()
        {
            Notification = new EventSubNotification<FollowPayload>
            {
                Payload = new EventSubNotificationPayload<FollowPayload>
                {
                    Event = new FollowPayload
                    {
                        UserId = "user-1",
                        UserName = username,
                        UserLogin = username.ToLowerInvariant(),
                        BroadcasterUserId = "broadcaster-1",
                        BroadcasterUserName = "Broadcaster",
                        BroadcasterUserLogin = "broadcaster",
                        FollowedAt = DateTimeOffset.UtcNow
                    }
                }
            }
        };

    private static ChannelSubscribeArgs MakeSubscribeArgs(string username)
        => new()
        {
            Notification = new EventSubNotification<SubscribePayload>
            {
                Payload = new EventSubNotificationPayload<SubscribePayload>
                {
                    Event = new SubscribePayload
                    {
                        UserId = "user-1",
                        UserName = username,
                        UserLogin = username.ToLowerInvariant(),
                        BroadcasterUserId = "broadcaster-1",
                        BroadcasterUserName = "Broadcaster",
                        BroadcasterUserLogin = "broadcaster",
                        Tier = "1000",
                        IsGift = false
                    }
                }
            }
        };
}
