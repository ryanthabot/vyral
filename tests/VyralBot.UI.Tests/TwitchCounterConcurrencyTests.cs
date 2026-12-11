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
/// and then delays — mirroring a real DB read whose result is fixed at
/// query time and race window widened — so concurrent pre-fix handlers
/// deterministically collide. The fixed contract: N concurrent follows
/// move the counter by exactly N (and likewise for subscribes), and each
/// event is still published exactly once (#52 behaviour preserved).
/// </summary>
public class TwitchCounterConcurrencyTests
{
    private const int ConcurrentEvents = 20;
    private const int InitialFollowers = 100;
    private const int InitialSubscribers = 50;

    /// <summary>
    /// In-memory IDataService with real variable behavior for the two
    /// Twitch counters. Interface REIMPLEMENTATION over the wave-2 fake
    /// (same pattern as Wave10GiveawayDataService) so calls through
    /// IDataService bind to the <c>new</c> members below.
    /// </summary>
    private sealed class CounterRaceDataService : Wave2TestDataService, IDataService
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase)
        {
            ["twitch-followercount"] = InitialFollowers.ToString(),
            ["twitch-subscribercount"] = InitialSubscribers.ToString()
        };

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

            // The snapshot is fixed at read time (like a DB SELECT result);
            // the delay widens the read-modify-write window so concurrently
            // running handlers interleave the way they do against SQLite.
            await Task.Delay(40).ConfigureAwait(false);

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

        public new async Task UpdateVariableValueAsync(string name, string? value)
        {
            await Task.Delay(10).ConfigureAwait(false);
            lock (_gate)
            {
                _values[name] = value ?? string.Empty;
            }
        }
    }

    /// <summary>Thread-safe bus that counts follow/subscribe publishes.</summary>
    private sealed class CountingBus : IEventBus
    {
        public int FollowCount;
        public int SubscribeCount;
        public readonly ConcurrentBag<object> Published = new();

        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            if (@event is TwitchFollowEvent)
            {
                Interlocked.Increment(ref FollowCount);
            }
            else if (@event is TwitchSubscribeEvent)
            {
                Interlocked.Increment(ref SubscribeCount);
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
        var bus = new CountingBus();
        var (service, handler) = CreateService(data, bus, "ChannelFollow");

        for (var i = 0; i < ConcurrentEvents; i++)
        {
            handler.DynamicInvoke(null, MakeFollowArgs($"viewer{i}"));
        }

        await WaitUntilAsync(() => Volatile.Read(ref bus.FollowCount) >= ConcurrentEvents, timeoutMs: 15000);

        Assert.Equal(ConcurrentEvents, Volatile.Read(ref bus.FollowCount));
        Assert.Equal(
            (InitialFollowers + ConcurrentEvents).ToString(),
            data.SnapshotValue("twitch-followercount"));
        _ = service;
    }

    [Fact]
    public async Task ConcurrentSubscribes_DoNotLoseIncrements()
    {
        var data = new CounterRaceDataService();
        var bus = new CountingBus();
        var (service, handler) = CreateService(data, bus, "ChannelSubscribe");

        for (var i = 0; i < ConcurrentEvents; i++)
        {
            handler.DynamicInvoke(null, MakeSubscribeArgs($"viewer{i}"));
        }

        await WaitUntilAsync(() => Volatile.Read(ref bus.SubscribeCount) >= ConcurrentEvents, timeoutMs: 15000);

        Assert.Equal(ConcurrentEvents, Volatile.Read(ref bus.SubscribeCount));
        Assert.Equal(
            (InitialSubscribers + ConcurrentEvents).ToString(),
            data.SnapshotValue("twitch-subscribercount"));
        _ = service;
    }

    // ----------------------------------------------------------------------
    // Helpers
    // ----------------------------------------------------------------------

    private static (TwitchEventSubService Service, Delegate Handler) CreateService(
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

        return (service, handler);
    }

    private static ChannelFollowArgs MakeFollowArgs(string username)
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

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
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
