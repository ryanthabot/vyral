using System.Reflection;
using KickLib.Client.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Models;
using VyralBot.Core.Services.EventBus;
using VyralBot.Data;
using VyralBot.Data.Entities;
using VyralBot.Integrations.Kick;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #530: KickLibChatService never unsubscribed the previous chatroom.
/// KickLib's Pusher client re-subscribes every channel still in its
/// dictionary on every Connected transition, and only
/// StopListeningToChatRoomAsync removes a channel — so reconnecting with a
/// different chatroom id (channel/profile change) left the old room
/// subscribed and its messages were processed under the new channel.
///
/// KickLibChatService hard-constructs its client in the constructor (no
/// injection seam), so these tests swap <c>_kickClient</c> for a recording
/// DispatchProxy via reflection — the same seam ShutdownCtsDisposalTests
/// uses. The platform row (channel/chatroom ids) is mutable so a second
/// ConnectAsync can land on a different chatroom.
/// </summary>
public class Issue530KickChatroomUnsubscribeTests
{
    private sealed class NoOpBus530 : IEventBus
    {
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
            => Task.CompletedTask;

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
            => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }
        public int SubscriptionCount => 0;
    }

    /// <summary>IDataService whose Kick platform row can be switched between connects.</summary>
    private sealed class MutablePlatformDataService : Wave2TestDataService, IDataService
    {
        public Platform Current { get; set; } = new()
        {
            Name = "Kick",
            ChannelId = "9001",
            ChatroomId = "111",
            Username = "botA",
            UserId = "1"
        };

        public new Task<Platform?> GetPlatformByNameAsync(string name)
            => Task.FromResult<Platform?>(Current);
    }

    /// <summary>
    /// Recording IKickClient proxy: captures every Listen/StopListening call
    /// (in order), tracks IsConnected across Connect/Disconnect, and no-ops
    /// event add/remove.
    /// </summary>
    public class RecordingKickClientProxy : DispatchProxy
    {
        private readonly object _lock = new();
        private readonly List<(string Method, object? Arg)> _calls = new();
        private bool _isConnected;

        public List<int> ListenArgs
        {
            get { lock (_lock) return _calls.Where(c => c.Method == "ListenToChatRoomAsync").Select(c => (int)c.Arg!).ToList(); }
        }

        public List<int> StopListeningArgs
        {
            get { lock (_lock) return _calls.Where(c => c.Method == "StopListeningToChatRoomAsync").Select(c => (int)c.Arg!).ToList(); }
        }

        public int IndexOf(string method, int arg)
        {
            lock (_lock)
            {
                for (var i = 0; i < _calls.Count; i++)
                {
                    if (_calls[i].Method == method && _calls[i].Arg is int value && value == arg)
                    {
                        return i;
                    }
                }

                return -1;
            }
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod?.Name ?? string.Empty;
            lock (_lock)
            {
                _calls.Add((name, args?.FirstOrDefault()));
                if (name == "ConnectAsync") _isConnected = true;
                if (name == "DisconnectAsync") _isConnected = false;
            }

            if (name == "get_IsConnected")
            {
                lock (_lock) return _isConnected;
            }

            var returnType = targetMethod?.ReturnType;
            if (returnType == typeof(Task))
            {
                return Task.CompletedTask;
            }

            if (returnType != null && returnType.IsGenericType
                && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var resultType = returnType.GetGenericArguments()[0];
                var fromResult = typeof(Task).GetMethod(nameof(Task.FromResult))!
                    .MakeGenericMethod(resultType);
                var defaultValue = resultType.IsValueType ? Activator.CreateInstance(resultType) : null;
                return fromResult.Invoke(null, new object?[] { defaultValue });
            }

            if (returnType == null || returnType == typeof(void))
            {
                return null;
            }

            return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
        }
    }

    private static (KickLibChatService Service, MutablePlatformDataService Data, RecordingKickClientProxy Proxy)
        MakeService(int chatroomId = 111)
    {
        var data = new MutablePlatformDataService();
        data.Current.ChatroomId = chatroomId.ToString();
        var service = new KickLibChatService(
            NullLogger<KickLibChatService>.Instance,
            data,
            new NoOpBus530());

        var proxyInterface = DispatchProxy.Create<IKickClient, RecordingKickClientProxy>();
        var proxy = (RecordingKickClientProxy)(object)proxyInterface;
        var field = typeof(KickLibChatService).GetField(
                        "_kickClient", BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? throw new InvalidOperationException("_kickClient field moved — update the #530 tests");
        field.SetValue(service, proxyInterface);
        // Fail loudly at setup if the replacement did not take (the field is
        // readonly): a connect that never hit the proxy would pass vacuously.
        Assert.Same(proxyInterface, field.GetValue(service));
        return (service, data, proxy);
    }

    [Fact]
    public async Task Reconnect_ToDifferentChatroom_UnsubscribesPreviousBeforeListeningToNew()
    {
        var (service, data, proxy) = MakeService(chatroomId: 111);
        try
        {
            await service.ConnectAsync("botA", "token", "chanA", broadcasterUserId: 1);
            Assert.Equal(new[] { 111 }, proxy.ListenArgs);

            // Channel/profile change: the platform row now points at a
            // different chatroom, and ConnectAsync runs again on the same
            // (singleton) service and client.
            data.Current = new Platform
            {
                Name = "Kick",
                ChannelId = "9002",
                ChatroomId = "222",
                Username = "botB",
                UserId = "2"
            };
            await service.ConnectAsync("botB", "token", "chanB", broadcasterUserId: 2);

            Assert.Equal(new[] { 111, 222 }, proxy.ListenArgs);
            Assert.Contains(111, proxy.StopListeningArgs);

            var stopIndex = proxy.IndexOf("StopListeningToChatRoomAsync", 111);
            var listenNewIndex = proxy.IndexOf("ListenToChatRoomAsync", 222);
            Assert.True(stopIndex >= 0 && listenNewIndex >= 0 && stopIndex < listenNewIndex,
                $"Previous chatroom 111 must be unsubscribed before listening to 222 (#530). StopListening(111) index={stopIndex}, Listen(222) index={listenNewIndex}.");
        }
        finally
        {
            try { service.Dispose(); } catch { /* cleanup only */ }
        }
    }

    [Fact]
    public async Task Reconnect_ToSameChatroom_DoesNotUnsubscribe()
    {
        // Same-room reconnect behaviour is unchanged (#530 AC3): no
        // unsubscribe/resubscribe churn when the chatroom id did not change.
        var (service, _, proxy) = MakeService(chatroomId: 111);
        try
        {
            await service.ConnectAsync("botA", "token", "chanA", broadcasterUserId: 1);
            await service.ConnectAsync("botA", "token", "chanA", broadcasterUserId: 1);

            Assert.Equal(new[] { 111, 111 }, proxy.ListenArgs);
            Assert.Empty(proxy.StopListeningArgs);
        }
        finally
        {
            try { service.Dispose(); } catch { /* cleanup only */ }
        }
    }

    [Fact]
    public async Task Disconnect_UnsubscribesCurrentChatroom()
    {
        var (service, _, proxy) = MakeService(chatroomId: 111);
        try
        {
            await service.ConnectAsync("botA", "token", "chanA", broadcasterUserId: 1);
            Assert.Equal(new[] { 111 }, proxy.ListenArgs);

            await service.DisconnectAsync();

            Assert.Contains(111, proxy.StopListeningArgs);
        }
        finally
        {
            try { service.Dispose(); } catch { /* cleanup only */ }
        }
    }
}
