using System.Reflection;
using System.Text.Json;
using KickLib.Client.Interfaces;
using KickLib.Client.Models.Args;
using KickLib.Client.Models.Events.Channel;
using KickLib.Client.Models.Events.Chatroom;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Models;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.Chat;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Profiles;
using VyralBot.Data;
using VyralBot.Integrations.Kick;
using VyralBot.Integrations.Twitch;
using VyralBot.Integrations.YouTube;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #156: shutdown CancellationTokenSource disposal (follow-up to #115,
/// which fixed WorkflowRuntime + YouTubeChatService in PR #154 with the same
/// cancel-only shape).
///
/// TwitchService (<c>_storeShutdownCts</c>), KickLibChatService
/// (<c>_storeShutdownCts</c> + <c>_followerCountShutdownCts</c>),
/// YouTubeChatService (<c>_storeShutdownCts</c>, #226) and
/// TextToSpeechService (<c>_shutdownCts</c>) cancelled their shutdown CTS on
/// Dispose but never disposed it — an undisposed CTS retains its timer /
/// wait-handle state until GC. The contract under test:
///  - Dispose disposes the shutdown CTS exactly once on every path
///    (no-store immediate, running-consumer deferred to consumer completion,
///    faulted earlier dispose steps cannot skip it);
///  - Dispose never waits for a consumer stuck in a store/variable write
///    (mirrors the #54/#63 dispose-with-no-hang pins);
///  - no ObjectDisposedException surfaces to callers: double Dispose and
///    post-dispose calls stay harmless.
///
/// Disposal is observed by reflection: a disposed CTS throws
/// ObjectDisposedException from its Token getter; an undisposed one does not.
/// </summary>
public class ShutdownCtsDisposalTests
{
    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static bool IsDisposed(CancellationTokenSource cts)
    {
        try
        {
            _ = cts.Token;
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    private static CancellationTokenSource CaptureCts(object service, string fieldName)
    {
        var field = service.GetType().GetField(
                        fieldName, BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? throw new InvalidOperationException($"{fieldName} field moved — update the #156 tests");
        return (CancellationTokenSource)field.GetValue(service)!;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(10);
        }

        return condition();
    }

    /// <summary>Runs Dispose and fails if it does not return within 5s.</summary>
    private static async Task DisposeWithoutHangAsync(Action dispose, string serviceName)
    {
        var disposeTask = Task.Run(dispose);
        var winner = await Task.WhenAny(disposeTask, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.True(winner == disposeTask,
            $"{serviceName} Dispose hung (>5s) — shutdown-CTS disposal must not wait for a consumer (#156).");
        await disposeTask;
    }

    private sealed class NoOpBus156 : IEventBus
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

    /// <summary>IProfileService stub — presence only; the Twitch path under test never calls it.</summary>
    private sealed class StubProfileService156 : IProfileService
    {
        public string? GetCurrentProfileName() => "default";
        public Task<Profile> GetCurrentProfileAsync() => throw new NotImplementedException();
        public Task<IEnumerable<Profile>> GetProfilesAsync() => throw new NotImplementedException();
        public Task<Profile> CreateProfileAsync(string name, string? displayName = null, string? pinCode = null) => throw new NotImplementedException();
        public Task SwitchProfileAsync(string name, string? pinCode = null) => throw new NotImplementedException();
        public Task DeleteProfileAsync(string name) => throw new NotImplementedException();
        public string GetProfileDataPath(string profileName) => throw new NotImplementedException();
        public string GetProfileCredentialsPath(string profileName) => throw new NotImplementedException();
        public Task<bool> ValidatePinAsync(string profileName, string pinCode) => throw new NotImplementedException();
        public Task UpdateProfilePinAsync(string profileName, string? currentPin, string? newPin) => throw new NotImplementedException();
        public Task UpdateProfileAsync(Profile profile) => throw new NotImplementedException();
        public Task<string> ExportProfileAsync(string profileName, string destinationPath) => throw new NotImplementedException();
        public Task<Profile> ImportProfileAsync(string zipPath) => throw new NotImplementedException();
    }

    /// <summary>Store whose writes block on a gate until released.</summary>
    private sealed class GatedStore156 : IChatMessageStore
    {
        public TaskCompletionSource FirstEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> AddAsync(string platform, string channel, IEvent evt)
        {
            FirstEntered.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            return true;
        }

        public Task<IReadOnlyList<IEvent>> GetRecentAsync(string platform, string channel, int limit = 200)
            => Task.FromResult<IReadOnlyList<IEvent>>(Array.Empty<IEvent>());

        public Task DeleteAsync(string platform, string channel) => Task.CompletedTask;
    }

    /// <summary>
    /// IDataService whose variable writes block on a gate (same
    /// interface-reimplementation-over-Wave2 pattern as the #64 tests).
    /// </summary>
    private sealed class GatedVariableDataService : Wave2TestDataService, IDataService
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public new async Task UpdateVariableValueAsync(string name, string? value)
        {
            Entered.TrySetResult();
            await Release.Task.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// IKickClient proxy whose event-remove (unsubscribe) accessors throw.
    /// KickLibChatService hard-constructs its client in the constructor (no
    /// injection seam), so the #226 fault test swaps <c>_kickClient</c> for
    /// this proxy via reflection — the same field-replacement seam the
    /// Twitch faulted-reconnect test below uses, and the first step of
    /// Kick Dispose, before any consumer cancel. Not sealed: DispatchProxy
    /// generates a subclass of this type.
    /// </summary>
    public class ThrowingUnsubscribeKickProxy : DispatchProxy
    {
        private int _removeCalls;

        public int RemoveCalls => Volatile.Read(ref _removeCalls);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod != null
                && targetMethod.Name.StartsWith("remove_", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _removeCalls);
                throw new InvalidOperationException("injected unsubscribe fault (#226)");
            }

            var returnType = targetMethod?.ReturnType;
            if (returnType == null || returnType == typeof(void))
            {
                return null;
            }

            return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
        }
    }

    private static ThrowingUnsubscribeKickProxy InstallThrowingUnsubscribeClient(KickLibChatService service)
    {
        var proxy = DispatchProxy.Create<IKickClient, ThrowingUnsubscribeKickProxy>();
        var throwing = (ThrowingUnsubscribeKickProxy)(object)proxy;
        var field = typeof(KickLibChatService).GetField(
                        "_kickClient", BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? throw new InvalidOperationException("_kickClient field moved — update the #226 tests");
        field.SetValue(service, proxy);
        // Fail loudly at setup if the replacement did not take (the field is
        // readonly): a Dispose that never hit the fault would pass vacuously.
        Assert.Same(proxy, field.GetValue(service));
        return throwing;
    }

    /// <summary>Enqueues one message through the private YouTube poll handler (same JSON shape as the #63 tests).</summary>
    private static async Task ProcessYouTubeOneAsync(YouTubeChatService service, string id, string text)
    {
        var json = $$"""
            {
              "id": "{{id}}",
              "snippet": {
                "type": "textMessageEvent",
                "publishedAt": "2026-01-01T00:00:00Z",
                "textMessageDetails": { "messageText": "{{text}}" }
              },
              "authorDetails": {
                "displayName": "alice",
                "channelId": "chan1",
                "profileImageUrl": "",
                "isChatModerator": false,
                "isChatOwner": false,
                "isChatSponsor": false
              }
            }
            """;
        using var doc = JsonDocument.Parse(json);
        var item = doc.RootElement.Clone();
        var method = typeof(YouTubeChatService).GetMethod(
                         "ProcessChatMessageAsync", BindingFlags.NonPublic | BindingFlags.Instance)
                     ?? throw new InvalidOperationException("ProcessChatMessageAsync moved — update the #226 tests");
        await (Task)method.Invoke(service, new object[] { item })!;
    }

    private static TwitchService MakeTwitch(IChatMessageStore? store = null)
    {
        var oauth = new TwitchOAuthService(
            NullLogger<TwitchOAuthService>.Instance, new Wave2TestDataService(), new StubProfileService156());
        return new TwitchService(
            NullLogger<TwitchService>.Instance,
            NullLoggerFactory.Instance,
            new NoOpBus156(),
            oauth,
            chatMessageStore: store);
    }

    private static void InvokePrivate(object target, string methodName, params object?[] args)
    {
        var method = target.GetType().GetMethod(
                         methodName, BindingFlags.NonPublic | BindingFlags.Instance)
                     ?? throw new InvalidOperationException($"{methodName} moved — update the #156 tests");
        method.Invoke(target, args);
    }

    // ------------------------------------------------------------------
    // TwitchService: _storeShutdownCts
    // ------------------------------------------------------------------

    [Fact]
    public void TwitchDispose_WithoutStore_DisposesStoreShutdownCts()
    {
        var service = MakeTwitch();
        var cts = CaptureCts(service, "_storeShutdownCts");
        Assert.False(IsDisposed(cts));

        service.Dispose();

        Assert.True(IsDisposed(cts),
            "Twitch _storeShutdownCts was cancelled but NOT disposed on Dispose (#156).");

        // Double-dispose stays harmless (no ObjectDisposedException surface).
        var ex = Record.Exception(service.Dispose);
        Assert.Null(ex);
    }

    [Fact]
    public async Task TwitchDispose_WithGatedStore_DoesNotHangAndDisposesAfterConsumerEnds()
    {
        var store = new GatedStore156();
        var service = MakeTwitch(store);
        var cts = CaptureCts(service, "_storeShutdownCts");

        try
        {
            InvokePrivate(service, "OnMessageReceived", null, new TwitchMessageEventArgs
            {
                Username = "alice",
                DisplayName = "Alice",
                UserId = "42",
                Message = "seq-00",
                Channel = "somechannel"
            });
            await store.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Dispose with a store write stuck in flight: must not hang.
            await DisposeWithoutHangAsync(service.Dispose, "Twitch");

            // Once the stuck write unwinds, the consumer ends and the CTS
            // must be disposed (deferred, without waiting in Dispose).
            store.Release.TrySetResult();
            Assert.True(await WaitUntilAsync(() => IsDisposed(cts), timeoutMs: 8000),
                "Twitch _storeShutdownCts was NOT disposed after Dispose with a chat store attached (#156).");
        }
        finally
        {
            store.Release.TrySetResult();
            try { service.Dispose(); } catch { /* cleanup only */ }
        }
    }

    [Fact]
    public void TwitchDispose_WhenReconnectCtsAlreadyDisposed_DoesNotThrowAndDisposesShutdownCts()
    {
        // Fault path: a previous (partial) Dispose already disposed the
        // reconnect CTS. Re-entering Dispose must not surface
        // ObjectDisposedException from cancelling it again, and must still
        // reach the shutdown-CTS disposal.
        var service = MakeTwitch();
        var cts = CaptureCts(service, "_storeShutdownCts");

        var deadReconnectCts = new CancellationTokenSource();
        deadReconnectCts.Dispose();
        var field = typeof(TwitchService).GetField(
                        "_reconnectCts", BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? throw new InvalidOperationException("_reconnectCts field moved — update the #156 tests");
        field.SetValue(service, deadReconnectCts);

        var ex = Record.Exception(service.Dispose);

        Assert.Null(ex);
        Assert.True(IsDisposed(cts),
            "Twitch _storeShutdownCts was NOT disposed when an earlier dispose step faulted (#156).");
    }

    // ------------------------------------------------------------------
    // KickLibChatService: _storeShutdownCts + _followerCountShutdownCts
    // ------------------------------------------------------------------

    [Fact]
    public async Task KickDispose_WithoutStore_DisposesBothShutdownCts()
    {
        var service = new KickLibChatService(
            NullLogger<KickLibChatService>.Instance,
            new Wave2TestDataService(),
            new NoOpBus156());
        var storeCts = CaptureCts(service, "_storeShutdownCts");
        var followerCts = CaptureCts(service, "_followerCountShutdownCts");
        Assert.False(IsDisposed(storeCts));
        Assert.False(IsDisposed(followerCts));

        try
        {
            await DisposeWithoutHangAsync(service.Dispose, "Kick");

            Assert.True(await WaitUntilAsync(() => IsDisposed(storeCts) && IsDisposed(followerCts), timeoutMs: 8000),
                "Kick shutdown CTS(s) were cancelled but NOT disposed on Dispose (#156).");

            // Double-dispose stays harmless.
            var ex = Record.Exception(service.Dispose);
            Assert.Null(ex);
        }
        finally
        {
            try { service.Dispose(); } catch { /* cleanup only */ }
        }
    }

    [Fact]
    public async Task KickDispose_WithGatedStore_DoesNotHangAndDisposesBothAfterConsumersEnd()
    {
        var store = new GatedStore156();
        var service = new KickLibChatService(
            NullLogger<KickLibChatService>.Instance,
            new Wave2TestDataService(),
            new NoOpBus156(),
            chatMessageStore: store);
        var storeCts = CaptureCts(service, "_storeShutdownCts");
        var followerCts = CaptureCts(service, "_followerCountShutdownCts");

        try
        {
            InvokePrivate(service, "OnChatMessage", null, new ChatMessageEventArgs
            {
                Data = new ChatMessageEvent
                {
                    Id = "kick-0",
                    Content = "seq-00",
                    Sender = new MessageSender
                    {
                        Id = 42,
                        Username = "alice"
                    }
                }
            });
            await store.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await DisposeWithoutHangAsync(service.Dispose, "Kick");

            store.Release.TrySetResult();
            Assert.True(await WaitUntilAsync(() => IsDisposed(storeCts) && IsDisposed(followerCts), timeoutMs: 8000),
                "Kick shutdown CTS(s) were NOT disposed after Dispose with a gated store write (#156).");
        }
        finally
        {
            store.Release.TrySetResult();
            try { service.Dispose(); } catch { /* cleanup only */ }
        }
    }

    [Fact]
    public async Task KickDispose_WithGatedFollowerWrite_DoesNotHangAndDisposesFollowerCtsAfterConsumerEnds()
    {
        var data = new GatedVariableDataService();
        var service = new KickLibChatService(
            NullLogger<KickLibChatService>.Instance,
            data,
            new NoOpBus156());
        var storeCts = CaptureCts(service, "_storeShutdownCts");
        var followerCts = CaptureCts(service, "_followerCountShutdownCts");

        try
        {
            InvokePrivate(service, "OnFollowersUpdated", null, new FollowersUpdatedEventArgs
            {
                Data = new FollowersUpdatedEvent { FollowersCount = 123 }
            });
            await data.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await DisposeWithoutHangAsync(service.Dispose, "Kick");

            data.Release.TrySetResult();
            Assert.True(await WaitUntilAsync(() => IsDisposed(followerCts), timeoutMs: 8000),
                "Kick _followerCountShutdownCts was NOT disposed after Dispose with a gated follower write (#156).");
            Assert.True(await WaitUntilAsync(() => IsDisposed(storeCts), timeoutMs: 8000),
                "Kick _storeShutdownCts was NOT disposed after Dispose with a gated follower write (#156).");
        }
        finally
        {
            data.Release.TrySetResult();
            try { service.Dispose(); } catch { /* cleanup only */ }
        }
    }

    [Fact]
    public async Task KickDispose_WhenUnsubscribeThrows_DisposesBothShutdownCtsViaFinallyAfterConsumersEnd()
    {
        // Fault path (#226): the first unsubscribe step in Dispose throws,
        // jumping straight to the catch and skipping the consumer cancels
        // in the try body entirely. The finally must still cancel both
        // shutdown CTSs and schedule their (deferred, exactly-once)
        // disposal — otherwise both CTSs leak and the consumers keep running.
        var store = new GatedStore156();
        var service = new KickLibChatService(
            NullLogger<KickLibChatService>.Instance,
            new Wave2TestDataService(),
            new NoOpBus156(),
            chatMessageStore: store);
        var storeCts = CaptureCts(service, "_storeShutdownCts");
        var followerCts = CaptureCts(service, "_followerCountShutdownCts");

        try
        {
            InvokePrivate(service, "OnChatMessage", null, new ChatMessageEventArgs
            {
                Data = new ChatMessageEvent
                {
                    Id = "kick-226",
                    Content = "seq-00",
                    Sender = new MessageSender
                    {
                        Id = 42,
                        Username = "alice"
                    }
                }
            });
            await store.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Inject after the gated write is in flight: the proxy is only
            // touched by Dispose's unsubscribe steps.
            var throwing = InstallThrowingUnsubscribeClient(service);

            await DisposeWithoutHangAsync(service.Dispose, "Kick");

            // Anti-vacuous: the fault really fired at unsubscribe, before
            // the try-body cancels could run.
            Assert.True(throwing.RemoveCalls >= 1,
                "Injected unsubscribe fault never fired — the Kick finally path was not exercised (#226).");

            // Finally cancelled the CTSs, but disposal of the store CTS is
            // deferred until the gated consumer actually ends.
            Assert.False(IsDisposed(storeCts),
                "Kick _storeShutdownCts was disposed immediately while the gated consumer was still running (#226).");

            store.Release.TrySetResult();
            Assert.True(await WaitUntilAsync(() => IsDisposed(storeCts) && IsDisposed(followerCts), timeoutMs: 8000),
                "Kick shutdown CTS(s) were NOT disposed when the unsubscribe step threw — the Dispose finally did not run them (#226).");

            // Re-entered Dispose (the faulted first pass never set
            // _disposed) stays harmless: the finally's per-CTS cancels of
            // already-disposed sources are caught and the Interlocked
            // guards keep disposal exactly-once.
            var ex = Record.Exception(service.Dispose);
            Assert.Null(ex);
        }
        finally
        {
            store.Release.TrySetResult();
            try { service.Dispose(); } catch { /* cleanup only */ }
        }
    }

    // ------------------------------------------------------------------
    // YouTubeChatService: _storeShutdownCts (#226, the #154 fix shape)
    // ------------------------------------------------------------------

    [Fact]
    public async Task YouTubeDispose_WithGatedStore_DoesNotHangAndDisposesStoreCtsOnlyAfterConsumerEnds()
    {
        // The pre-existing #63 pin (YouTubeDispose_DoesNotHangWhileStoreWriteGated)
        // only proves Dispose returns while a write is gated. This pin proves
        // the disposal itself: _storeShutdownCts is disposed only after the
        // gated consumer ends — not immediately (ReadAllAsync would observe a
        // disposed source) and not never (the #115 cancel-only leak).
        var store = new GatedStore156();
        var service = new YouTubeChatService(
            NullLogger<YouTubeChatService>.Instance,
            new Wave2TestDataService(),
            new NoOpBus156(),
            chatMessageStore: store);
        var cts = CaptureCts(service, "_storeShutdownCts");

        try
        {
            await ProcessYouTubeOneAsync(service, "msg-226", "seq-00");
            await store.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(IsDisposed(cts));

            await DisposeWithoutHangAsync(service.Dispose, "YouTube");

            Assert.False(IsDisposed(cts),
                "YouTube _storeShutdownCts was disposed immediately while the gated consumer was still running — disposal must be deferred to consumer completion (#226).");

            store.Release.TrySetResult();
            Assert.True(await WaitUntilAsync(() => IsDisposed(cts), timeoutMs: 8000),
                "YouTube _storeShutdownCts was NOT disposed after the gated consumer ended (#226).");

            var ex = Record.Exception(service.Dispose);
            Assert.Null(ex);
        }
        finally
        {
            store.Release.TrySetResult();
            try { service.Dispose(); } catch { /* cleanup only */ }
        }
    }

    // ------------------------------------------------------------------
    // TextToSpeechService: _shutdownCts
    // ------------------------------------------------------------------

    [Fact]
    public async Task TextToSpeechDispose_DisposesShutdownCtsWithoutHanging()
    {
        var service = new TextToSpeechService(
            NullLogger<TextToSpeechService>.Instance, new Wave2TestDataService());
        var cts = CaptureCts(service, "_shutdownCts");
        Assert.False(IsDisposed(cts));

        await DisposeWithoutHangAsync(service.Dispose, "TextToSpeech");

        Assert.True(await WaitUntilAsync(() => IsDisposed(cts), timeoutMs: 8000),
            "TTS _shutdownCts was cancelled but NOT disposed on Dispose (#156).");

        // Post-dispose safety: double Dispose and late calls never surface
        // ObjectDisposedException (SpeakAsync's contract is never-throws;
        // TTS is disabled by default in the fake, so no SAPI is reached).
        var ex = Record.Exception(service.Dispose);
        Assert.Null(ex);
        await service.SpeakAsync("hello after dispose");
        service.StopSpeaking();
    }
}
