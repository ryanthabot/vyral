using System.Reflection;
using KickLib.Client.Models.Args;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.EventBus.Events;
using VyralBot.Integrations.Kick;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #529: <c>KickLibChatService.OnConnected/OnDisconnected</c> (the
/// Pusher callbacks KickLib fires on its internal auto-reconnect cycle)
/// only logged. <c>PlatformConnectionChangedEvent</c> was published solely
/// from the manual <c>ConnectInternalAsync</c>/<c>DisconnectAsync</c>
/// paths, so through a network drop/recover cycle Chat Hub, Chat and Home
/// kept showing Kick as "Connected" while chat was dead — unlike
/// DiscordService, which publishes on every gateway connect/disconnect
/// via its <c>SetConnectionState</c> helper.
///
/// These tests drive the private Pusher callbacks exactly as KickLib does
/// (after a manual connect has populated channel/bot fields) and require
/// a <c>PlatformConnectionChangedEvent</c> for Kick on each transition.
/// </summary>
public class Issue529KickPusherConnectionStateTests
{
    private const string Channel = "somechannel";
    private const string BotUsername = "kickbot";

    private sealed class CapturingBus : IEventBus
    {
        private readonly object _gate = new();
        private readonly List<PlatformConnectionChangedEvent> _connectionEvents = new();

        public PlatformConnectionChangedEvent[] Snapshot()
        {
            lock (_gate)
            {
                return _connectionEvents.ToArray();
            }
        }

        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            if (@event is PlatformConnectionChangedEvent connectionEvent)
            {
                lock (_gate)
                {
                    _connectionEvents.Add(connectionEvent);
                }
            }

            return Task.CompletedTask;
        }

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
            => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }

        public int SubscriptionCount => 0;
    }

    private static KickLibChatService CreateConnectedService(CapturingBus bus)
    {
        var service = new KickLibChatService(
            NullLogger<KickLibChatService>.Instance,
            new Wave2TestDataService(),
            bus);

        // Simulate the state a successful manual connect leaves behind
        // (ConnectInternalAsync assigns these before connecting Pusher).
        SetPrivateField(service, "_currentChannel", Channel);
        SetPrivateField(service, "_botUsername", BotUsername);
        return service;
    }

    private static void SetPrivateField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{target.GetType().Name}.{name} moved — update the #529 tests");
        field.SetValue(target, value);
    }

    private static void InvokePrivate(object target, string methodName, object?[] args)
    {
        var method = target.GetType().GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{target.GetType().Name}.{methodName} moved — update the #529 tests");
        method.Invoke(target, args);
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

    [Fact]
    public async Task PusherDrop_PublishesKickDisconnectedEvent()
    {
        var bus = new CapturingBus();
        using var service = CreateConnectedService(bus);

        // KickLib fires this when the Pusher socket drops (network outage);
        // its internal auto-reconnect has not yet recovered.
        InvokePrivate(service, "OnDisconnected", new object?[] { null, EventArgs.Empty });

        await WaitUntilAsync(() => bus.Snapshot().Length >= 1, timeoutMs: 5000);

        var events = bus.Snapshot();
        Assert.True(events.Length >= 1,
            "OnDisconnected published no PlatformConnectionChangedEvent — " +
            "Chat Hub/Chat/Home keep showing Kick 'Connected' through the outage (#529)");
        var dropped = events[0];
        Assert.Equal("Kick", dropped.Platform);
        Assert.False(dropped.Connected);
        Assert.Equal(Channel, dropped.Channel);
        Assert.Equal(BotUsername, dropped.BotUsername);
        Assert.Equal("KickLibChatService", dropped.Source);
    }

    [Fact]
    public async Task PusherDropThenRecover_PublishesDisconnectedThenConnected()
    {
        var bus = new CapturingBus();
        using var service = CreateConnectedService(bus);

        InvokePrivate(service, "OnDisconnected", new object?[] { null, EventArgs.Empty });
        await WaitUntilAsync(() => bus.Snapshot().Length >= 1, timeoutMs: 5000);

        // KickLib auto-reconnects: OnConnected fires when Pusher is back.
        InvokePrivate(service, "OnConnected", new object?[]
        {
            null,
            new ClientConnectedArgs { SocketId = "123.456" }
        });
        await WaitUntilAsync(() => bus.Snapshot().Length >= 2, timeoutMs: 5000);

        var events = bus.Snapshot();
        Assert.True(events.Length >= 2,
            $"Expected a disconnected event followed by a connected event on Pusher recover, " +
            $"but captured {events.Length} PlatformConnectionChangedEvent(s) (#529)");
        Assert.Equal("Kick", events[0].Platform);
        Assert.False(events[0].Connected);
        Assert.Equal("Kick", events[1].Platform);
        Assert.True(events[1].Connected);
        Assert.Equal(Channel, events[1].Channel);
        Assert.Equal(BotUsername, events[1].BotUsername);
        Assert.Equal("KickLibChatService", events[1].Source);
    }

    [Fact]
    public async Task IntentionalDisconnect_PublishesDisconnectedAndDoesNotFlapBackToConnected()
    {
        var bus = new CapturingBus();
        using var service = CreateConnectedService(bus);

        // Connected via Pusher, then the streamer disconnects deliberately.
        InvokePrivate(service, "OnConnected", new object?[]
        {
            null,
            new ClientConnectedArgs { SocketId = "123.456" }
        });
        await WaitUntilAsync(() => bus.Snapshot().Length >= 1, timeoutMs: 5000);

        await service.DisconnectAsync();
        await WaitUntilAsync(() => bus.Snapshot().Length >= 2, timeoutMs: 5000);

        // A racing Pusher reconnect/drop callback after the intentional
        // disconnect must not flap the UI back to Connected.
        InvokePrivate(service, "OnConnected", new object?[]
        {
            null,
            new ClientConnectedArgs { SocketId = "789.012" }
        });
        InvokePrivate(service, "OnDisconnected", new object?[] { null, EventArgs.Empty });

        // No settle delay needed (and none allowed, #228/#317): SafePublishAsync
        // is invoked directly from the callback, so PublishAsync ENTERS the bus
        // synchronously on this thread before the callback returns (#33) — any
        // erroneous flap-back publish would already be captured above.
        var events = bus.Snapshot();
        Assert.Equal(2, events.Length);
        Assert.True(events[0].Connected);
        Assert.False(events[1].Connected);
        Assert.Equal("Kick", events[1].Platform);
        Assert.Equal("KickLibChatService", events[1].Source);
    }

    [Fact]
    public async Task IntentionalDisconnectFromNeverConnected_StillPublishesDisconnected()
    {
        var bus = new CapturingBus();
        using var service = CreateConnectedService(bus);

        // The pre-#529 manual path published Connected=false unconditionally;
        // that contract is preserved for a never-connected service.
        await service.DisconnectAsync();
        await WaitUntilAsync(() => bus.Snapshot().Length >= 1, timeoutMs: 5000);

        var events = bus.Snapshot();
        Assert.Single(events);
        Assert.False(events[0].Connected);
        Assert.Equal("Kick", events[0].Platform);
    }

    [Fact]
    public async Task DuplicatePusherCallbacks_DoNotDoublePublishSameState()
    {
        var bus = new CapturingBus();
        using var service = CreateConnectedService(bus);

        InvokePrivate(service, "OnDisconnected", new object?[] { null, EventArgs.Empty });
        InvokePrivate(service, "OnDisconnected", new object?[] { null, EventArgs.Empty });
        InvokePrivate(service, "OnConnected", new object?[]
        {
            null,
            new ClientConnectedArgs { SocketId = "123.456" }
        });
        InvokePrivate(service, "OnConnected", new object?[]
        {
            null,
            new ClientConnectedArgs { SocketId = "123.456" }
        });

        // All four invokes have returned; per the synchronous-entry publish
        // contract (#33) every publish they were going to make is already in
        // the bus, so the count below is final without a fixed delay.
        await WaitUntilAsync(
            () => bus.Snapshot().Any(e => e.Connected),
            timeoutMs: 5000);

        var events = bus.Snapshot();
        Assert.Equal(2, events.Length);
        Assert.False(events[0].Connected);
        Assert.True(events[1].Connected);
    }
}
