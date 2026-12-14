using System.Collections.Immutable;
using System.Reflection;
using KickLib.Client.Interfaces;
using KickLib.Client.Models.Args;
using KickLib.Client.Models.Events.Chatroom;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Chat;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.EventBus.Events;
using VyralBot.Data.Entities;
using VyralBot.Integrations.Kick;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #527: <see cref="KickLibChatService.DisconnectAsync"/> (and the
/// transport disconnect in <c>Dispose</c>) only called the KickLib/Pusher
/// transport disconnect when <c>_kickClient.IsConnected</c> was true.
/// KickLib 1.8.0's <c>IsConnected</c> is exactly
/// <c>Pusher.State == ConnectionState.Connected</c>, so during a drop —
/// Pusher in <c>WaitingToReconnect</c>/<c>Connecting</c> with its
/// auto-reconnect loop still armed — an explicit user disconnect was
/// skipped at the transport: the socket resurrected seconds later and
/// chat kept processing after the user had disconnected Kick.
///
/// Verified against the shipped assemblies (decompiled):
///  - <c>Pusher.DisconnectAsync</c> no-ops only when there is no
///    connection at all or <c>State == Disconnected</c>; from
///    <c>WaitingToReconnect</c>/<c>Connecting</c> it disconnects the
///    underlying <c>Connection</c>, which unsubscribes the auto-reconnect
///    handler, disposes the socket and sets <c>State = Disconnected</c> —
///    and the pending reconnect task re-checks
///    <c>State != Disconnected</c> before reopening, so it stays dead.
///  - Therefore the transport disconnect is safe (and necessary) to call
///    unconditionally; the <c>IsConnected</c> gate in Vyral's service was
///    the bug. The fix also sets a disconnect-requested flag that drops
///    transport callbacks and suppresses a racing <c>Connected=true</c>
///    publish until the next <c>ConnectAsync</c> clears it.
///
/// Pre-fix, the first two tests failed with a transport call count of 0
/// (see the PR test results for the recorded failing run).
/// </summary>
public class Issue527KickDisconnectDuringReconnectTests
{
    private sealed class FakeKickClient527 : IKickClient
    {
        public bool IsConnected { get; set; }
        public string? SocketId => null;
        public ImmutableHashSet<int> ListeningToChannels => ImmutableHashSet<int>.Empty;
        public ImmutableHashSet<int> ListeningToChatRooms => ImmutableHashSet<int>.Empty;

        public int DisconnectCallCount { get; private set; }
        public int ConnectCallCount { get; private set; }

        /// <summary>Runs inside ConnectAsync — stages a user disconnect landing mid-connect.</summary>
        public Func<Task>? ConnectHook { get; set; }

        public event EventHandler<ClientConnectedArgs> OnConnected { add { } remove { } }
        public event EventHandler OnDisconnected { add { } remove { } }
        public event EventHandler<ChatMessageEventArgs> OnMessage { add { } remove { } }
        public event EventHandler<MessageDeletedEventArgs> OnMessageDeleted { add { } remove { } }
        public event EventHandler<SubscriptionEventArgs> OnSubscription { add { } remove { } }
        public event EventHandler<GiftedSubscriptionsEventArgs> OnGiftedSubscription { add { } remove { } }
        public event EventHandler<UserBannedEventArgs> OnUserBanned { add { } remove { } }
        public event EventHandler<UserUnbannedEventArgs> OnUserUnbanned { add { } remove { } }
        public event EventHandler<FollowersUpdatedEventArgs> OnFollowersUpdated { add { } remove { } }
        public event EventHandler<StreamStateChangedArgs> OnStreamStatusChanged { add { } remove { } }
        public event EventHandler<GiftsLeaderboardUpdatedArgs> OnGiftsLeaderboardUpdated { add { } remove { } }
        public event EventHandler<StreamHostEventArgs> OnStreamHost { add { } remove { } }
        public event EventHandler<PinnedMessageCreatedEventArgs> OnPinnedMessageCreated { add { } remove { } }
        public event EventHandler<PinnedMessageDeletedEventArgs> OnPinnedMessageDeleted { add { } remove { } }
        public event EventHandler<RewardRedeemedEventArgs> OnRewardRedeemed { add { } remove { } }
        public event EventHandler<KicksGiftedEventArgs> OnKicksGifted { add { } remove { } }
        public event EventHandler<UnknownEventArgs> OnUnknownEvent { add { } remove { } }

        public Task ListenToChannelAsync(int channelId) => Task.CompletedTask;
        public Task StopListeningToChannelAsync(int channelId) => Task.CompletedTask;
        public Task ListenToChatRoomAsync(int chatroomId) => Task.CompletedTask;
        public Task StopListeningToChatRoomAsync(int chatroomId) => Task.CompletedTask;

        public async Task ConnectAsync()
        {
            ConnectCallCount++;
            if (ConnectHook != null)
            {
                await ConnectHook();
            }

            IsConnected = true;
        }

        public Task DisconnectAsync()
        {
            DisconnectCallCount++;
            IsConnected = false;
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingBus527 : IEventBus
    {
        private readonly object _gate = new();
        private readonly List<IEvent> _published = new();

        public IEvent[] PublishedSnapshot()
        {
            lock (_gate)
            {
                return _published.ToArray();
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _published.Clear();
            }
        }

        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            lock (_gate)
            {
                _published.Add(@event);
            }

            return Task.CompletedTask;
        }

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
            => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }

        public int SubscriptionCount => 0;
    }

    private sealed class CountingStore527 : IChatMessageStore
    {
        private int _addCount;

        public int AddCount => Volatile.Read(ref _addCount);

        public Task<bool> AddAsync(string platform, string channel, IEvent evt)
        {
            Interlocked.Increment(ref _addCount);
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<IEvent>> GetRecentAsync(string platform, string channel, int limit = 200)
            => Task.FromResult<IReadOnlyList<IEvent>>(Array.Empty<IEvent>());

        public Task DeleteAsync(string platform, string channel) => Task.CompletedTask;
    }

    private static FakeKickClient527 SwapInFakeClient(KickLibChatService service, bool isConnected)
    {
        var fake = new FakeKickClient527 { IsConnected = isConnected };
        var field = typeof(KickLibChatService).GetField(
                        "_kickClient", BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? throw new InvalidOperationException(
                        "_kickClient field moved — update the #527 tests");
        field.SetValue(service, fake);
        return fake;
    }

    private static KickLibChatService NewService(
        CapturingBus527 bus,
        VyralBot.Data.IDataService? dataService = null,
        IChatMessageStore? store = null)
        => new(NullLogger<KickLibChatService>.Instance,
               dataService ?? new Wave2TestDataService(),
               bus,
               store);

    private static IntegrationWave8DataService DataWithKickPlatform()
    {
        var data = new IntegrationWave8DataService();
        data.PlatformRowsAtRest[Guid.NewGuid()] = new Platform
        {
            Name = "Kick",
            ChannelId = "111",
            ChatroomId = "222"
        };
        return data;
    }

    private static void DeliverChatMessage(KickLibChatService service, string content = "hello")
    {
        var onChatMessage = typeof(KickLibChatService).GetMethod(
                                "OnChatMessage", BindingFlags.NonPublic | BindingFlags.Instance)
                            ?? throw new InvalidOperationException(
                                "OnChatMessage moved — update the #527 tests");
        onChatMessage.Invoke(service, new object?[]
        {
            null,
            new ChatMessageEventArgs
            {
                Data = new ChatMessageEvent
                {
                    Id = "kick-527",
                    Content = content,
                    CreatedAt = DateTime.UtcNow,
                    Sender = new MessageSender { Id = 42, Username = "alice" }
                }
            }
        });
    }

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

    // ------------------------------------------------------------------
    // The bug: disconnect during the WaitingToReconnect window.
    // IsConnected == false, yet the transport disconnect must still run.
    // ------------------------------------------------------------------

    [Fact]
    public async Task DisconnectAsync_WhenReconnectPending_NotConnected_CallsTransportDisconnect()
    {
        var bus = new CapturingBus527();
        using var service = NewService(bus);
        var fake = SwapInFakeClient(service, isConnected: false);

        await service.DisconnectAsync();

        Assert.Equal(1, fake.DisconnectCallCount);
    }

    [Fact]
    public void Dispose_WhenReconnectPending_NotConnected_CallsTransportDisconnect()
    {
        var bus = new CapturingBus527();
        var service = NewService(bus);
        var fake = SwapInFakeClient(service, isConnected: false);

        service.Dispose();

        Assert.Equal(1, fake.DisconnectCallCount);
    }

    [Fact]
    public async Task DisconnectAsync_WhenConnected_CallsTransportDisconnect()
    {
        var bus = new CapturingBus527();
        using var service = NewService(bus);
        var fake = SwapInFakeClient(service, isConnected: true);

        await service.DisconnectAsync();

        Assert.Equal(1, fake.DisconnectCallCount);
    }

    // ------------------------------------------------------------------
    // After an explicit disconnect during a drop, no further chat is
    // processed — and a later reconnect re-arms processing.
    // ------------------------------------------------------------------

    [Fact]
    public async Task ChatMessage_AfterExplicitDisconnect_IsNotPublishedOrStored()
    {
        var bus = new CapturingBus527();
        var store = new CountingStore527();
        using var service = NewService(bus, store: store);
        var fake = SwapInFakeClient(service, isConnected: false);

        // Control: before disconnect, a delivered message IS processed.
        DeliverChatMessage(service);
        await WaitUntilAsync(() => store.AddCount == 1 && bus.PublishedSnapshot().Length == 2, timeoutMs: 10000);
        Assert.Equal(2, bus.PublishedSnapshot().Length);
        Assert.Equal(1, store.AddCount);

        bus.Clear();
        await service.DisconnectAsync();
        Assert.Equal(1, fake.DisconnectCallCount);
        bus.Clear();

        // A resurrecting socket delivering chat after the disconnect must
        // publish nothing and store nothing.
        DeliverChatMessage(service);
        Assert.Empty(bus.PublishedSnapshot());

        await Task.Delay(250); // settle: give any (buggy) store write its chance
        Assert.Equal(1, store.AddCount);
        Assert.Empty(bus.PublishedSnapshot());
    }

    [Fact]
    public async Task ReconnectAfterDisconnect_ResumesChatProcessing_AndPublishesConnectedTrue()
    {
        var bus = new CapturingBus527();
        using var service = NewService(bus, DataWithKickPlatform());
        var fake = SwapInFakeClient(service, isConnected: false);

        await service.DisconnectAsync();
        bus.Clear();

        DeliverChatMessage(service);
        Assert.Empty(bus.PublishedSnapshot()); // suppressed while disconnected

        await service.ConnectAsync("someuser", "token", "somechannel", 0);

        Assert.Equal(1, fake.ConnectCallCount);
        var connectedPublishes = bus.PublishedSnapshot()
            .OfType<PlatformConnectionChangedEvent>()
            .Where(e => e.Connected)
            .ToArray();
        Assert.Single(connectedPublishes);

        bus.Clear();
        DeliverChatMessage(service);
        Assert.Equal(2, bus.PublishedSnapshot().Length); // processing resumed
    }

    [Fact]
    public async Task DisconnectDuringConnect_NoConnectedTruePublished()
    {
        var bus = new CapturingBus527();
        using var service = NewService(bus, DataWithKickPlatform());
        var fake = SwapInFakeClient(service, isConnected: false);

        // The user disconnects while the connect is still in flight.
        fake.ConnectHook = () => service.DisconnectAsync();

        await service.ConnectAsync("someuser", "token", "somechannel", 0);

        // Once by the mid-connect disconnect itself, once by the connect
        // path's cleanup teardown when it sees the disconnect flag.
        Assert.Equal(2, fake.DisconnectCallCount);
        Assert.False(fake.IsConnected);
        Assert.DoesNotContain(
            bus.PublishedSnapshot().OfType<PlatformConnectionChangedEvent>(),
            e => e.Connected);
        // ...and it did publish the disconnect itself.
        Assert.Contains(
            bus.PublishedSnapshot().OfType<PlatformConnectionChangedEvent>(),
            e => !e.Connected);
    }
}
