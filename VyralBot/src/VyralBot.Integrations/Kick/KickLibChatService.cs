using KickLib;
using KickLib.Client;
using KickLib.Client.Interfaces;
using KickLib.Client.Models.Args;
using Microsoft.Extensions.Logging;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Channels;
using VyralBot.Core.Models;
using VyralBot.Core.Services;
using VyralBot.Core.Services.Chat;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.EventBus.Events;
using VyralBot.Data;
using VyralBot.Data.Entities;
using VyralBot.Integrations.Kick.Events;

namespace VyralBot.Integrations.Kick;

/// <summary>
/// KickLib-based chat service that replaces the WebView2-based KickService.
/// Uses official KickLib IKickClient for real-time chat via Pusher WebSocket.
/// Eliminates 40-60MB WebView2 overhead.
/// </summary>
public class KickLibChatService : IKickService, IDisposable
{
    private readonly ILogger<KickLibChatService> _logger;
    private readonly IDataService _dataService;
    private readonly IEventBus _eventBus;
    private readonly IChatMessageStore? _chatMessageStore;

    /// <summary>
    /// Bounded chat-store queue (#54): SafeStoreAsync only enqueues here
    /// (non-blocking TryWrite); one background consumer drains it serially.
    /// Under sustained overload the OLDEST pending write is dropped instead
    /// of queueing unbounded thread-pool work.
    /// </summary>
    private const int ChatStoreQueueCapacity = 1024;

    // Fully qualified: this class has a string `Channel` property.
    private readonly System.Threading.Channels.Channel<ChatStoreItem> _storeQueue =
        System.Threading.Channels.Channel.CreateBounded<ChatStoreItem>(new BoundedChannelOptions(ChatStoreQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleWriter = false,
            SingleReader = true
        });

    private readonly CancellationTokenSource _storeShutdownCts = new();
    private readonly Task? _storeConsumerTask;

    // Exactly-once guard for disposing _storeShutdownCts (#156): 0 = not yet
    // scheduled, 1 = scheduled/performed. Interlocked so a re-entered or
    // concurrent Dispose cannot schedule the disposal twice.
    private int _storeShutdownCtsDisposalScheduled;

    private sealed record ChatStoreItem(string Platform, string Channel, IEvent Event);

    /// <summary>
    /// Bounded follower-count queue (#64): <c>OnFollowersUpdated</c> only
    /// enqueues here (non-blocking TryWrite); one background consumer drains
    /// it serially. The count is a gauge — only the newest value matters —
    /// so capacity is 1 with DropOldest: the single pending slot always
    /// holds the latest count and intermediate values arriving mid-write
    /// are coalesced away instead of queueing unbounded thread-pool work.
    /// The globally last count can never be dropped (nothing arrives after
    /// it), and the single consumer awaits each write before starting the
    /// next, so applied writes never regress.
    /// </summary>
    private const int FollowerCountQueueCapacity = 1;

    private readonly System.Threading.Channels.Channel<int> _followerCountQueue =
        System.Threading.Channels.Channel.CreateBounded<int>(new BoundedChannelOptions(FollowerCountQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleWriter = false,
            SingleReader = true
        });

    private readonly CancellationTokenSource _followerCountShutdownCts = new();
    private readonly Task? _followerCountConsumerTask;

    // Exactly-once guard for disposing _followerCountShutdownCts (#156), same
    // contract as _storeShutdownCtsDisposalScheduled above.
    private int _followerCountShutdownCtsDisposalScheduled;

    private readonly IKickClient _kickClient;
    private readonly IKickApi _kickApi;

    private Platform? _platform;
    private int _chatroomId;
    private int _channelId;

    // Chatroom this service is currently listening to (0 = none) (#530).
    // KickLib's Pusher client re-subscribes every channel still in its
    // dictionary on every Connected transition, and only
    // StopListeningToChatRoomAsync removes a channel — so a reconnect to a
    // different chatroom must unsubscribe the previous one first, or the
    // old room's messages keep arriving and are processed under the new
    // channel. Tracked separately from _chatroomId (which is overwritten
    // with the new id before Listen runs) and cleared only when the
    // unsubscribe succeeds, so a failed unsubscribe at Disconnect is
    // retried on the next connect/disconnect instead of being forgotten.
    private int _subscribedChatroomId;
    private string? _currentChannel;
    private string? _botUsername;
    private bool _disposed;

    // Published connection-state tracking (#529, mirroring
    // DiscordService.SetConnectionState): -1 = never published (so the
    // first manual disconnect still publishes Connected=false, as it
    // always has), 0 = disconnected published, 1 = connected published.
    // _intentionalDisconnect makes a deliberate DisconnectAsync terminal
    // until the next manual connect, so a racing Pusher reconnect cannot
    // flap the UI back to Connected.
    private readonly object _connectionStateLock = new();
    private int _publishedConnectionState = -1;
    private bool _intentionalDisconnect;

    // Set by an explicit DisconnectAsync/Dispose, cleared by Connect (#527).
    // While set, transport callbacks are dropped instead of publishing or
    // storing: if Pusher's auto-reconnect resurrects the socket after the
    // user disconnected Kick during a drop (WaitingToReconnect), chat must
    // not keep processing. The transport disconnect itself is the primary
    // stop (see DisconnectAsync); this flag is the guarantee even if a
    // reconnect raced it.
    private volatile bool _disconnectRequested;

    public bool IsConnected => _kickClient.IsConnected;
    public string? Channel => _currentChannel;
    public string? BotUsername => _botUsername;

    public KickLibChatService(
        ILogger<KickLibChatService> logger,
        IDataService dataService,
        IEventBus eventBus,
        IChatMessageStore? chatMessageStore = null)
    {
        _logger = logger;
        _dataService = dataService;
        _eventBus = eventBus;
        _chatMessageStore = chatMessageStore;

        // Single chat-store consumer (#54): started only when a store is
        // present; it is the ONLY task that ever calls the store.
        if (_chatMessageStore != null)
        {
            _storeConsumerTask = Task.Run(StoreWritesLoopAsync);
        }

        // Single follower-count consumer (#64): it is the ONLY task that
        // ever writes kick-followercount, so SQLite UPDATEs run serially
        // and the latest count always wins.
        _followerCountConsumerTask = Task.Run(FollowerCountWritesLoopAsync);

        // Create KickLib client (no authentication needed for reading chat)
        _kickClient = new KickClient(_logger);

        // Create KickLib API (for sending messages)
        _kickApi = KickApi.Create(loggerFactory: LoggerFactory.Create(builder =>
        {
            builder.AddConsole();
            builder.SetMinimumLevel(LogLevel.Information);
        }));

        // Subscribe to client events
        _kickClient.OnMessage += OnChatMessage;
        _kickClient.OnSubscription += OnSubscription;
        _kickClient.OnGiftedSubscription += OnGiftedSubscription;
        _kickClient.OnUserBanned += OnUserBanned;
        _kickClient.OnUserUnbanned += OnUserUnbanned;
        _kickClient.OnMessageDeleted += OnMessageDeleted;
        _kickClient.OnStreamStatusChanged += OnStreamStatusChanged;
        _kickClient.OnStreamHost += OnStreamHost;
        _kickClient.OnFollowersUpdated += OnFollowersUpdated;
        _kickClient.OnRewardRedeemed += OnRewardRedeemed;
        _kickClient.OnKicksGifted += OnKicksGifted;
        _kickClient.OnConnected += OnConnected;
        _kickClient.OnDisconnected += OnDisconnected;
    }

    /// <summary>
    /// Connect using username and credentials from database.
    /// This matches the existing IKickService signature for compatibility.
    /// </summary>
    public async Task ConnectAsync(string username, string accessToken, string channelName, int broadcasterUserId)
    {
        await ConnectInternalAsync(username, accessToken, channelName);
    }

    /// <summary>
    /// Connect with optional refresh token.
    /// This matches the existing IKickService signature for compatibility.
    /// </summary>
    public async Task ConnectAsync(string username, string accessToken, string? refreshToken, string channelName, int broadcasterUserId)
    {
        await ConnectInternalAsync(username, accessToken, channelName);
    }

    private async Task ConnectInternalAsync(string username, string accessToken, string channelName)
    {
        try
        {
            // A fresh connect re-arms callback processing (#527): clear any
            // suppression left by a previous explicit disconnect.
            _disconnectRequested = false;

            _logger.LogInformation("🚀 Connecting to Kick using KickLib - Username: {Username}, Channel: {Channel}",
                username, channelName);

            _botUsername = username;
            _currentChannel = channelName;

            // A manual connect re-arms the Pusher callbacks (#529): clear any
            // intentional-disconnect suppression BEFORE connecting so the
            // OnConnected fired during ConnectAsync publishes normally.
            lock (_connectionStateLock)
            {
                _intentionalDisconnect = false;
            }

            // Get platform from database to access credentials and channel IDs
            _platform = await _dataService.GetPlatformByNameAsync("Kick");
            if (_platform == null)
            {
                _logger.LogError("❌ Kick platform not found in database");
                throw new InvalidOperationException("Kick platform not configured");
            }

            _logger.LogInformation("📂 Loaded Platform from DB - ID: {Id}, ChannelId: {ChannelId}, ChatroomId: {ChatroomId}",
                _platform.Id, _platform.ChannelId ?? "null", _platform.ChatroomId ?? "null");

            // Load channel ID and chatroom ID from database
            if (string.IsNullOrEmpty(_platform.ChannelId) || string.IsNullOrEmpty(_platform.ChatroomId))
            {
                _logger.LogError("❌ Channel ID or Chatroom ID not found in database. Please reconfigure Kick platform.");
                throw new InvalidOperationException("Kick channel IDs not configured. Please run the setup wizard again.");
            }

            _channelId = int.Parse(_platform.ChannelId);
            _chatroomId = int.Parse(_platform.ChatroomId);

            _logger.LogInformation("🔌 Using channel ID: {ChannelId}, chatroom ID: {ChatroomId}",
                _channelId, _chatroomId);

            // Switching chatrooms (channel/profile change) must unsubscribe
            // the previous room first (#530): KickLib re-subscribes every
            // channel left in its dictionary on Connected, so without this
            // the old room stays subscribed alongside the new one. A
            // same-room reconnect skips the unsubscribe (no churn).
            if (_subscribedChatroomId != 0 && _subscribedChatroomId != _chatroomId)
            {
                _logger.LogInformation("🔌 Unsubscribing from previous chatroom ID: {PreviousChatroomId} before switching to {ChatroomId}",
                    _subscribedChatroomId, _chatroomId);
                await StopListeningToChatRoomSafeAsync(_subscribedChatroomId);
            }

            // Listen to chatroom events (messages only - other events handled via webhooks)
            _logger.LogInformation("🔌 Subscribing to chatroom events (chat messages)...");
            _logger.LogInformation("📡 Starting to listen to chatroom ID: {ChatroomId}", _chatroomId);
            await _kickClient.ListenToChatRoomAsync(_chatroomId);
            _subscribedChatroomId = _chatroomId;
            _logger.LogInformation("✅ Now listening to chatroom ID: {ChatroomId}", _chatroomId);

            // NOTE: Channel events (follows, subs, stream status, etc.) are now handled via official Kick webhooks
            // in WebhookCoordinatorService to avoid duplicate events. Only chat messages use Pusher.

            // Connect to Pusher WebSocket
            _logger.LogInformation("🔌 Connecting to Pusher WebSocket...");
            await _kickClient.ConnectAsync();

            // #527: a disconnect that landed while connecting wins — tear the
            // just-established transport connection back down instead of
            // leaving a silently-open socket whose callbacks we now drop.
            if (_disconnectRequested)
            {
                await _kickClient.DisconnectAsync();
                return;
            }

            _logger.LogInformation("✅ Pusher WebSocket connected! IsConnected: {IsConnected}", _kickClient.IsConnected);
            _logger.LogInformation("✅ Successfully connected to Kick chat (KickLib) - Chatroom: {ChatroomId}", _chatroomId);
            _logger.LogInformation("⏳ Waiting for messages on chatroom {ChatroomId}...", _chatroomId);

            // Publish platform connection event (deduped against OnConnected,
            // which may already have published it during ConnectAsync — #529)
            // — unless the user disconnected while this connect was in
            // flight (#527): a Connected=true must never follow an explicit
            // disconnect (the cleanup above handles a disconnect that landed
            // during ConnectAsync; this covers one landing after it).
            if (!_disconnectRequested)
            {
                SetConnectionState(connected: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "❌ Failed to connect to Kick chat using KickLib");
            throw;
        }
    }

    /// <summary>
    /// Unsubscribes a chatroom without throwing (#530): a failed unsubscribe
    /// is logged and the tracked id is not cleared, but it must never block
    /// leaving or joining a room.
    /// </summary>
    private async Task StopListeningToChatRoomSafeAsync(int chatroomId)
    {
        try
        {
            await _kickClient.StopListeningToChatRoomAsync(chatroomId);
            _subscribedChatroomId = 0;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "⚠️ Failed to unsubscribe from Kick chatroom ID: {ChatroomId}", chatroomId);
        }
    }

    public async Task DisconnectAsync()
    {
        try
        {
            // Intentional disconnect is terminal until the next manual
            // connect (#529): suppress any racing Pusher reconnect callback
            // so the UI cannot flap back to Connected afterwards.
            lock (_connectionStateLock)
            {
                _intentionalDisconnect = true;
            }

            // #527: never gate the transport disconnect on IsConnected.
            // KickLib's IsConnected is Pusher State==Connected only, so it is
            // false while Pusher sits in WaitingToReconnect/Connecting after
            // a drop — exactly when its auto-reconnect loop is still armed.
            // Gating on it skipped the disconnect, the socket resurrected,
            // and chat kept processing after the user disconnected Kick.
            // The transport call is safe unconditionally: PusherClient 2.2.1
            // no-ops only when there is no connection or State==Disconnected;
            // from WaitingToReconnect/Connecting it tears the connection down
            // (real KickLib 1.8.0/KickClient passes straight through), which
            // unsubscribes auto-reconnect, disposes the socket and sets
            // State=Disconnected — a state the pending reconnect task
            // rechecks before reopening, so it stays dead. The flag drops
            // any callback that still races through (#527).
            _disconnectRequested = true;

            // Unsubscribe while still connected (#530): disconnecting the
            // socket alone leaves the room in KickLib's dictionary, so the
            // next Connect would silently re-subscribe it. Runs after the
            // #527 flag (so any callback racing the unsubscribe is dropped)
            // but before the transport disconnect below.
            if (_subscribedChatroomId != 0)
            {
                await StopListeningToChatRoomSafeAsync(_subscribedChatroomId);
            }

            _logger.LogInformation("🔌 Disconnecting from Kick chat...");
            await _kickClient.DisconnectAsync();
            _logger.LogInformation("✅ Disconnected from Kick chat");

            // Publish platform disconnection event, last and deduped against
            // the OnDisconnected the client disconnect may have fired (#529).
            SetConnectionState(connected: false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "❌ Failed to disconnect from Kick chat");
            throw;
        }
    }

    public async Task SendMessageAsync(string message)
    {
        try
        {
            if (_platform?.AccessToken == null)
            {
                _logger.LogError("❌ No access token available for sending message");
                throw new InvalidOperationException("No access token available");
            }

            // Check if token is expired and refresh if needed
            if (_platform.TokenExpiresAt.HasValue && _platform.TokenExpiresAt.Value <= DateTime.UtcNow.AddMinutes(5))
            {
                _logger.LogInformation("🔄 Access token expired, refreshing...");
                var refreshed = await RefreshTokenAsync();
                if (!refreshed)
                {
                    _logger.LogError("❌ Failed to refresh token");
                    throw new InvalidOperationException("Failed to refresh token");
                }
            }

            // Send message as user (not bot) using KickLib API
            // This requires the broadcaster USER ID (not channel ID)
            if (_platform.UserId == null)
            {
                _logger.LogError("❌ User ID not available in database");
                throw new InvalidOperationException("User ID not found - please reconnect to Kick");
            }

            var broadcasterUserId = int.Parse(_platform.UserId);
            var result = await _kickApi.Chat.SendMessageAsUserAsync(broadcasterUserId, message, _platform.AccessToken);

            if (!result.IsSuccess)
            {
                var error = result.Errors.FirstOrDefault()?.Message ?? "Unknown error";
                _logger.LogError("❌ Failed to send message: {Error}", error);
                throw new InvalidOperationException($"Failed to send message: {error}");
            }

            _logger.LogInformation("✅ Message sent successfully as user: {Message}", message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "❌ Exception sending message");
            throw;
        }
    }

    #region Moderation (Kick public API v1 via KickLib)

    // Enforcement path for the auto-moderator's KickModerationAdapter.
    // KickLib wraps Kick's documented moderation endpoints:
    //   POST   /v1/moderation/bans           (ban + timeout, scope moderation:ban)
    //   DELETE /v1/channels/chat/messages/{id} (scope moderation:chat_message:manage)
    // All three methods are best-effort: they return false and log instead of
    // throwing, matching the IModerationPlatformAdapter contract.

    /// <summary>Kick caps ban/timeout reasons at 100 characters.</summary>
    private const int MaxModerationReasonLength = 100;

    /// <summary>Kick timeouts are minute-granular: 1 minute to 7 days (10080 minutes).</summary>
    private const int MaxTimeoutMinutes = 10080;

    public async Task<bool> TimeoutUserAsync(string userId, TimeSpan duration, string reason)
    {
        try
        {
            if (!TryGetModerationContext(userId, out var broadcasterUserId, out var userIdToBan) ||
                !await EnsureFreshAccessTokenAsync())
            {
                return false;
            }

            // Kick takes whole minutes (1-10080); round sub-minute durations
            // up so a short auto-mod timeout still lands as one minute.
            var minutes = Math.Clamp((int)Math.Ceiling(duration.TotalMinutes), 1, MaxTimeoutMinutes);

            var result = await _kickApi.Moderation.TimeoutUserAsync(
                broadcasterUserId, userIdToBan, minutes, TruncateReason(reason), _platform!.AccessToken!);

            if (!result.IsSuccess)
            {
                var error = result.Errors.FirstOrDefault()?.Message ?? "Unknown error";
                _logger.LogWarning("⚠️ Kick timeout of user {UserId} for {Minutes}m failed: {Error}", userIdToBan, minutes, error);
                return false;
            }

            _logger.LogInformation("⏱️ Timed out Kick user {UserId} for {Minutes} minute(s): {Reason}",
                userIdToBan, minutes, TruncateReason(reason));
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "❌ Exception timing out Kick user {UserId}", userId);
            return false;
        }
    }

    public async Task<bool> BanUserAsync(string userId, string reason)
    {
        try
        {
            if (!TryGetModerationContext(userId, out var broadcasterUserId, out var userIdToBan) ||
                !await EnsureFreshAccessTokenAsync())
            {
                return false;
            }

            var result = await _kickApi.Moderation.BanUserAsync(
                broadcasterUserId, userIdToBan, TruncateReason(reason), _platform!.AccessToken!);

            if (!result.IsSuccess)
            {
                var error = result.Errors.FirstOrDefault()?.Message ?? "Unknown error";
                _logger.LogWarning("⚠️ Kick ban of user {UserId} failed: {Error}", userIdToBan, error);
                return false;
            }

            _logger.LogInformation("🔨 Banned Kick user {UserId}: {Reason}", userIdToBan, TruncateReason(reason));
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "❌ Exception banning Kick user {UserId}", userId);
            return false;
        }
    }

    public async Task<bool> DeleteMessageAsync(string messageId)
    {
        try
        {
            if (_platform?.AccessToken == null)
            {
                _logger.LogWarning("⚠️ No Kick access token available for message delete");
                return false;
            }

            if (string.IsNullOrWhiteSpace(messageId))
            {
                _logger.LogDebug("Kick message delete requested without a message id — nothing to delete");
                return false;
            }

            if (!await EnsureFreshAccessTokenAsync())
            {
                return false;
            }

            var result = await _kickApi.Chat.DeleteMessageAsync(messageId, _platform!.AccessToken!);

            if (!result.IsSuccess)
            {
                var error = result.Errors.FirstOrDefault()?.Message ?? "Unknown error";
                // A 403 here usually means the stored token predates the
                // moderation:chat_message:manage scope — re-run Kick setup.
                _logger.LogWarning("⚠️ Kick message delete failed (message {MessageId}): {Error} — if this is a permission error, re-run the Kick setup to grant message moderation",
                    messageId, error);
                return false;
            }

            _logger.LogInformation("🗑️ Deleted Kick chat message {MessageId}", messageId);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "❌ Exception deleting Kick message {MessageId}", messageId);
            return false;
        }
    }

    /// <summary>
    /// Validates the moderation call context: token + broadcaster user id must
    /// exist and both the broadcaster's and the target's Kick user ids must
    /// parse (Kick's moderation API is id-based).
    /// </summary>
    private bool TryGetModerationContext(string userId, out int broadcasterUserId, out int userIdToBan)
    {
        broadcasterUserId = 0;
        userIdToBan = 0;

        if (_platform?.AccessToken == null || _platform.UserId == null)
        {
            _logger.LogWarning("⚠️ Kick token or broadcaster user id missing — cannot moderate");
            return false;
        }

        if (!int.TryParse(_platform.UserId, out broadcasterUserId) ||
            !int.TryParse(userId, out userIdToBan))
        {
            _logger.LogWarning("⚠️ Kick moderation needs numeric user ids (broadcaster='{BroadcasterId}', target='{UserId}')",
                _platform.UserId, userId);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Shared token-freshness guard for moderation calls: refreshes the Kick
    /// access token when it is expired or expiring within 5 minutes (the same
    /// threshold SendMessageAsync uses). Moderation calls read the token AFTER
    /// this check so a refresh is always honored.
    /// </summary>
    private async Task<bool> EnsureFreshAccessTokenAsync()
    {
        if (_platform?.AccessToken == null)
        {
            return false;
        }

        if (_platform.TokenExpiresAt.HasValue && _platform.TokenExpiresAt.Value <= DateTime.UtcNow.AddMinutes(5))
        {
            if (!await RefreshTokenAsync())
            {
                _logger.LogWarning("⚠️ Kick token refresh failed — cannot moderate");
                return false;
            }
        }

        return _platform.AccessToken != null;
    }

    private static string TruncateReason(string reason)
        => string.IsNullOrEmpty(reason) ? "auto-mod" :
           reason.Length <= MaxModerationReasonLength ? reason : reason[..MaxModerationReasonLength];

    #endregion

    private async Task<bool> RefreshTokenAsync()
    {
        try
        {
            if (_platform?.RefreshToken == null || _platform.ClientId == null || _platform.ClientSecret == null)
            {
                _logger.LogWarning("⚠️ Missing credentials for token refresh");
                return false;
            }

            var oauthGenerator = new KickLib.Auth.KickOAuthGenerator();
            var result = await oauthGenerator.RefreshAccessTokenAsync(
                _platform.RefreshToken,
                _platform.ClientId,
                _platform.ClientSecret);

            if (!result.IsSuccess)
            {
                var error = result.Errors.FirstOrDefault()?.Message ?? "Unknown error";
                _logger.LogError("❌ Token refresh failed: {Error}", error);
                return false;
            }

            var tokenData = result.Value;

            // Update platform with new tokens
            _platform.AccessToken = tokenData.AccessToken;
            _platform.RefreshToken = tokenData.RefreshToken;
            _platform.TokenExpiresAt = DateTime.UtcNow.AddSeconds(tokenData.ExpiresIn);
            _platform.UpdatedAt = DateTime.UtcNow;

            await _dataService.SavePlatformAsync(_platform);

            _logger.LogInformation("✅ Access token refreshed successfully");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "❌ Exception during token refresh");
            return false;
        }
    }

    #region Safe publish / store helpers

    /// <summary>
    /// Publishes an event to the EventBus without blocking the Pusher callback
    /// thread on handler execution, swallowing and logging failures (a publish
    /// must never break the websocket handlers). Call sites invoke it directly
    /// from the sync callbacks (no Task.Run): PublishAsync is a non-blocking
    /// channel write that completes synchronously in the normal path, so the
    /// enqueue happens on the callback thread, in callback order, before this
    /// helper's first await that could suspend (#33).
    /// </summary>
    private async Task SafePublishAsync<TEvent>(TEvent evt, string name) where TEvent : IEvent
    {
        try
        {
            await _eventBus.PublishAsync(evt).ConfigureAwait(false);
            _logger.LogDebug("✅ Published {Event} to EventBus", name);
        }
        catch (Exception pubEx)
        {
            _logger.LogError(pubEx, "❌ Failed to publish {Event} to EventBus", name);
        }
    }

    /// <summary>
    /// Enqueues a chat event for persistence without blocking the Pusher
    /// callback thread (#54). This is a non-blocking TryWrite to the bounded
    /// DropOldest store queue: it never spawns a task per message and never
    /// blocks; under sustained overload the oldest PENDING write is dropped
    /// instead of queueing unboundedly. The single background consumer
    /// (<see cref="StoreWritesLoopAsync"/>) performs the real SQLite I/O
    /// serially in arrival order — no per-message Task.Run racing the other
    /// writes (the pre-#54 behaviour) — and logs failures exactly as the old
    /// per-message task did, so a faulted write is never lost silently and
    /// never faults the consumer or the caller.
    /// </summary>
    private void SafeStoreAsync(string platform, IEvent evt)
    {
        if (_chatMessageStore == null || _disposed)
        {
            return;
        }

        // TryWrite returns false only once the queue is completed (Dispose);
        // with DropOldest it otherwise always succeeds without blocking.
        _storeQueue.Writer.TryWrite(new ChatStoreItem(platform, _currentChannel ?? "Unknown", evt));
    }

    /// <summary>
    /// Single-consumer store loop (#54): drains <see cref="_storeQueue"/>
    /// serially, awaiting each store write in arrival order. A faulting
    /// write is caught and logged (same message as the old per-message
    /// Task.Run) and the loop continues with the next item.
    /// </summary>
    private async Task StoreWritesLoopAsync()
    {
        var store = _chatMessageStore!;

        try
        {
            await foreach (var item in _storeQueue.Reader.ReadAllAsync(_storeShutdownCts.Token).ConfigureAwait(false))
            {
                try
                {
                    await store.AddAsync(item.Platform, item.Channel, item.Event).ConfigureAwait(false);
                }
                catch (Exception storeEx)
                {
                    _logger.LogError(storeEx, "❌ Failed to store {Event} in the message store", item.Event.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown (Dispose cancels the token) - fall through.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "❌ Kick chat-store consumer loop terminated unexpectedly");
        }
    }

    /// <summary>
    /// Enqueues a follower count for persistence without blocking the Pusher
    /// callback thread (#64). Non-blocking TryWrite to the capacity-1
    /// DropOldest queue: it never spawns a task per event and never blocks;
    /// a count still pending when a newer one arrives is coalesced away
    /// (the count is a gauge — only the newest matters). The single
    /// background consumer (<see cref="FollowerCountWritesLoopAsync"/>)
    /// performs the real SQLite UPDATE serially.
    /// </summary>
    private void EnqueueFollowerCountWrite(int followersCount)
    {
        if (_disposed)
        {
            return;
        }

        // TryWrite returns false only once the queue is completed (Dispose);
        // with DropOldest it otherwise always succeeds without blocking.
        _followerCountQueue.Writer.TryWrite(followersCount);
    }

    /// <summary>
    /// Single-consumer follower-count loop (#64): drains
    /// <see cref="_followerCountQueue"/> serially, awaiting each UPDATE
    /// before taking the next count, so at most one write is ever in flight
    /// and an older count can never land after a newer one. A faulting
    /// write is caught and logged (same message as the old per-event
    /// Task.Run) and the loop continues with the next count.
    /// </summary>
    private async Task FollowerCountWritesLoopAsync()
    {
        try
        {
            await foreach (var followersCount in _followerCountQueue.Reader.ReadAllAsync(_followerCountShutdownCts.Token).ConfigureAwait(false))
            {
                try
                {
                    await _dataService.UpdateVariableValueAsync("kick-followercount", followersCount.ToString()).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to update kick-followercount variable");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown (Dispose cancels the token) - fall through.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "❌ Kick follower-count consumer loop terminated unexpectedly");
        }
    }

    #endregion

    #region Event Handlers - Convert KickLib events to VyralBot events

    private void OnChatMessage(object? sender, ChatMessageEventArgs e)
    {
        // #527: dropped after an explicit disconnect, even if a racing
        // Pusher auto-reconnect resurrects the socket underneath us.
        if (_disconnectRequested)
        {
            return;
        }

        var msg = e.Data;

        var chatEvent = new KickChatMessageEvent
        {
            Source = "Kick",
            Channel = _currentChannel ?? "Unknown",
            Username = msg.Sender.Username,
            UserId = msg.Sender.Id.ToString(),
            Message = msg.Content,
            DisplayName = msg.Sender.Username,
            Color = msg.Sender.Identity?.Color,
            Badges = msg.Sender.Identity?.Badges?.ToDictionary(b => b.Type.ToString(), b => b.Text) ?? new Dictionary<string, string>(),
            IsSubscriber = msg.Sender.Identity?.Badges?.Any(b => b.Type.ToString().ToLower() == "subscriber") ?? false,
            IsModerator = msg.Sender.Identity?.Badges?.Any(b => b.Type.ToString().ToLower() == "moderator") ?? false,
            IsOwner = msg.Sender.Identity?.Badges?.Any(b => b.Type.ToString().ToLower() == "broadcaster") ?? false,
            CreatedAt = msg.CreatedAt,
            // Raw Pusher message id: the auto-mod delete path needs it to call
            // DELETE /v1/channels/chat/messages/{id}.
            MessageId = string.IsNullOrEmpty(msg.Id) ? null : msg.Id
        };

        // Publish to EventBus (triggers ChatViewModel, etc.).
        // SafePublishAsync is invoked directly: its channel write enqueues
        // synchronously in callback order without blocking this thread on handlers.
        _ = SafePublishAsync(chatEvent, nameof(KickChatMessageEvent));

        // Also publish the platform-agnostic chat message event so unified
        // pipelines (commands, currency, giveaways, polls, watchtime) run for
        // Kick messages too (KI-1: this event was previously never published).
        var genericEvent = new ChatMessageReceivedEvent
        {
            Source = "Kick",
            Platform = "Kick",
            Channel = _currentChannel ?? "Unknown",
            Username = msg.Sender.Username,
            UserId = msg.Sender.Id.ToString(),
            Message = msg.Content,
            IsModerator = chatEvent.IsModerator,
            IsSubscriber = chatEvent.IsSubscriber,
            IsVip = msg.Sender.Identity?.Badges?.Any(b => b.Type.ToString().ToLower() == "vip") ?? false,
            IsBroadcaster = chatEvent.IsOwner,
            MessageId = string.IsNullOrEmpty(msg.Id) ? null : $"kick:{msg.Id}"
        };

        _ = SafePublishAsync(genericEvent, nameof(ChatMessageReceivedEvent));

        // Store in database (always store for history, regardless of KickChatEnabled)
        SafeStoreAsync("Kick", chatEvent);
    }

    private void OnSubscription(object? sender, SubscriptionEventArgs e)
    {
        // #527: drop (before claiming the cross-transport dedup slot, so a
        // webhook delivery of the same event is not suppressed by us).
        if (_disconnectRequested)
        {
            return;
        }

        var sub = e.Data;

        // Cross-transport dedup (see KickEventRouting): when a channel.subscription.*
        // webhook subscription also exists in the Kick dev portal, the webhook processor
        // publishes the same sub (KickSubscribeEvent + chat line). The second transport
        // to see the event skips it to avoid duplicate alerts and double currency.
        var subDedupKey = $"sub:{sub.Username?.Trim().ToLowerInvariant()}";
        if (!KickEventRouting.TryBeginEvent(subDedupKey))
        {
            _logger.LogInformation("🔔 Subscription event for {Username} already delivered via webhook - skipping duplicate", sub.Username);
            return;
        }

        // Publish dedicated Subscribe event
        var subscribeEvent = new KickSubscribeEvent
        {
            Source = "Kick",
            Username = sub.Username,
            UserId = "0", // KickLib's SubscriptionEvent doesn't provide user ID
            MonthsSubscribed = sub.Months
        };
        _ = SafePublishAsync(subscribeEvent, nameof(KickSubscribeEvent));

        // Also create chat message for display
        var chatEvent = new KickChatMessageEvent
        {
            Source = "Kick",
            Channel = _currentChannel ?? "Unknown",
            Username = "Vyral.Bot",
            UserId = "0",
            DisplayName = "Vyral.Bot",
            Message = $"🎉 {sub.Username} just subscribed! (Month {sub.Months})"
        };

        _ = SafePublishAsync(chatEvent, nameof(KickChatMessageEvent));

        if (_platform?.KickChatEnabled ?? true)
        {
            SafeStoreAsync("Kick", chatEvent);
        }

        _logger.LogInformation("🎉 Subscription: {Username} (Month {Months})", sub.Username, sub.Months);
    }

    private void OnGiftedSubscription(object? sender, GiftedSubscriptionsEventArgs e)
    {
        // #527: drop (before claiming the cross-transport dedup slot).
        if (_disconnectRequested)
        {
            return;
        }

        var gift = e.Data;

        // Cross-transport dedup: WebhooksController.ProcessSubscriptionGiftAsync publishes
        // the same KickGiftSubEvent when a channel.subscription.gifts sub also exists.
        var giftDedupKey = $"giftsub:{gift.GifterUsername?.Trim().ToLowerInvariant()}";
        if (!KickEventRouting.TryBeginEvent(giftDedupKey))
        {
            _logger.LogInformation("🎁 Gift sub event from {Gifter} already delivered via webhook - skipping duplicate", gift.GifterUsername);
            return;
        }

        // Publish dedicated GiftSub event
        var giftSubEvent = new KickGiftSubEvent
        {
            Source = "Kick",
            GifterUsername = gift.GifterUsername,
            GifterUserId = "0", // KickLib doesn't provide gifter ID
            Count = gift.GiftedTo.Count,
            RecipientUsernames = gift.GiftedTo.ToList()
        };
        _ = SafePublishAsync(giftSubEvent, nameof(KickGiftSubEvent));

        // Also create chat message for display
        var chatEvent = new KickChatMessageEvent
        {
            Source = "Kick",
            Channel = _currentChannel ?? "Unknown",
            Username = "Vyral.Bot",
            UserId = "0",
            DisplayName = "Vyral.Bot",
            Message = $"🎁 {gift.GifterUsername} gifted {gift.GiftedTo.Count} subscriptions to the community!"
        };

        _ = SafePublishAsync(chatEvent, nameof(KickChatMessageEvent));

        if (_platform?.KickChatEnabled ?? true)
        {
            SafeStoreAsync("Kick", chatEvent);
        }

        _logger.LogInformation("🎁 Gifted subs: {Gifter} gifted {Count} subs", gift.GifterUsername, gift.GiftedTo.Count);
    }

    private void OnUserBanned(object? sender, UserBannedEventArgs e)
    {
        var ban = e.Data;
        _logger.LogInformation("🔨 User banned: {Username} by {Moderator} (Permanent: {Permanent})",
            ban.User.Username, ban.BannedBy.Username, ban.Permanent);
    }

    private void OnUserUnbanned(object? sender, UserUnbannedEventArgs e)
    {
        var unban = e.Data;
        _logger.LogInformation("✅ User unbanned: {Username} by {Moderator}",
            unban.User.Username, unban.User.Username);
    }

    private void OnMessageDeleted(object? sender, MessageDeletedEventArgs e)
    {
        _logger.LogInformation("🗑️ Message deleted: {MessageId}", e.Data.Message.Id);
    }

    private void OnStreamStatusChanged(object? sender, StreamStateChangedArgs e)
    {
        if (_disconnectRequested)
        {
            return;
        }

        var status = e.IsLive ? "🔴 ONLINE" : "⚫ OFFLINE";
        _logger.LogInformation("📡 Stream status changed: {Status}", status);

        // Publish the dedicated stream-status event so the Kick dashboard badge,
        // ChatViewModel handlers and workflows react to live/offline transitions.
        var statusEvent = new KickStreamStatusEvent
        {
            Source = "Kick",
            IsLive = e.IsLive,
            Title = e.Data?.SessionTitle ?? string.Empty
        };
        _ = SafePublishAsync(statusEvent, nameof(KickStreamStatusEvent));

        if (e.IsLive && e.Data != null)
        {
            var chatEvent = new KickChatMessageEvent
            {
                Source = "Kick",
                Channel = _currentChannel ?? "Unknown",
                Username = "Vyral.Bot",
                UserId = "0",
                DisplayName = "Vyral.Bot",
                Message = $"🔴 Stream is now LIVE! - {e.Data.SessionTitle}"
            };

            _ = SafePublishAsync(chatEvent, nameof(KickChatMessageEvent));
            SafeStoreAsync("Kick", chatEvent);
        }
    }

    private void OnStreamHost(object? sender, StreamHostEventArgs e)
    {
        if (_disconnectRequested)
        {
            return;
        }

        var host = e.Data;
        _logger.LogInformation("🎯 Stream hosted by: {Username}", host.HostUsername);

        // Publish the dedicated host event so the dashboard feed, ChatViewModel
        // "Hosts" alert and workflows see it (KickLib doesn't provide a host user id).
        var hostEvent = new KickHostEvent
        {
            Source = "Kick",
            HostUsername = host.HostUsername,
            HostUserId = "0", // KickLib limitation - user id not provided
            ViewerCount = host.NumberViewers
        };
        _ = SafePublishAsync(hostEvent, nameof(KickHostEvent));

        var chatEvent = new KickChatMessageEvent
        {
            Source = "Kick",
            Channel = _currentChannel ?? "Unknown",
            Username = "Vyral.Bot",
            UserId = "0",
            DisplayName = "Vyral.Bot",
            Message = $"🎯 Hosted by {host.HostUsername} with {host.NumberViewers} viewers!"
        };

        _ = SafePublishAsync(chatEvent, nameof(KickChatMessageEvent));
        SafeStoreAsync("Kick", chatEvent);
    }

    private void OnFollowersUpdated(object? sender, FollowersUpdatedEventArgs e)
    {
        if (_disconnectRequested)
        {
            return;
        }

        // Update variable in database via the serial latest-wins consumer
        // (#64): enqueue only — never a Task.Run per event racing the row.
        EnqueueFollowerCountWrite(e.Data.FollowersCount);

        // Publish dedicated Follow event from Pusher ONLY when webhooks aren't covering
        // follows — Pusher reports only the follower count, not the username, so this
        // event would otherwise render as "Unknown" in alerts. When the webhook
        // subscription for channel.followed is live, it delivers the real username.
        if (KickEventRouting.WebhookFollowsActive)
        {
            _logger.LogInformation("👥 Follower count updated to {Count} (follow event delivered via webhooks)", e.Data.FollowersCount);
            return;
        }

        var followEvent = new KickFollowEvent
        {
            Source = "Kick",
            Username = "Unknown", // KickLib limitation - username not provided
            UserId = "0",
            FollowerCount = e.Data.FollowersCount
        };
        _ = SafePublishAsync(followEvent, nameof(KickFollowEvent));

        _logger.LogInformation("👥 New follower! Total followers: {Count}", e.Data.FollowersCount);
    }

    private void OnRewardRedeemed(object? sender, RewardRedeemedEventArgs e)
    {
        if (_disconnectRequested)
        {
            return;
        }

        var reward = e.Data;

        // Publish dedicated RewardRedeemed event
        var rewardEvent = new KickRewardRedeemedEvent
        {
            Source = "Kick",
            Username = reward.Username,
            UserId = reward.UserId.ToString(),
            RewardName = reward.RewardTitle,
            Cost = 0, // KickLib doesn't provide cost
            UserInput = reward.UserInput
        };
        _ = SafePublishAsync(rewardEvent, nameof(KickRewardRedeemedEvent));

        _logger.LogInformation("🏆 Reward redeemed: {Reward} by {Username}", reward.RewardTitle, reward.Username);
    }

    private void OnKicksGifted(object? sender, KicksGiftedEventArgs e)
    {
        if (_disconnectRequested)
        {
            return;
        }

        var gift = e.Data;

        // Publish dedicated KicksGifted event
        var kicksEvent = new KickKicksGiftedEvent
        {
            Source = "Kick",
            SenderUsername = gift.Sender.Username,
            SenderUserId = gift.Sender.Id.ToString(),
            Amount = gift.Gift.Amount,
            Message = gift.Message
        };
        _ = SafePublishAsync(kicksEvent, nameof(KickKicksGiftedEvent));

        _logger.LogInformation("💰 Kicks gifted: {Amount} by {Username}", gift.Gift.Amount, gift.Sender.Username);
    }

    /// <summary>
    /// Publishes a Kick <see cref="PlatformConnectionChangedEvent"/> on a real
    /// state transition only (mirrors DiscordService.SetConnectionState,
    /// #529). All four sites route through here — the manual
    /// connect/disconnect paths and the Pusher OnConnected/OnDisconnected
    /// auto-reconnect callbacks — so a drop/recover cycle updates Chat Hub,
    /// Chat and Home instead of leaving the stale "Connected" UI up, and a
    /// callback racing a manual path cannot double-publish the same state.
    /// </summary>
    private void SetConnectionState(bool connected)
    {
        lock (_connectionStateLock)
        {
            var state = connected ? 1 : 0;
            if (_publishedConnectionState == state)
            {
                return;
            }

            _publishedConnectionState = state;
        }

        PublishConnectionChanged(connected);
    }

    private void PublishConnectionChanged(bool connected)
    {
        var connectionEvent = new PlatformConnectionChangedEvent
        {
            Source = "KickLibChatService",
            Platform = "Kick",
            Connected = connected,
            Channel = _currentChannel,
            BotUsername = _botUsername
        };

        // Invoked directly (no Task.Run): PublishAsync is a non-blocking
        // channel write that completes synchronously in the normal path, so
        // the enqueue happens here, on the callback thread, before the
        // helper's first await (#33).
        _ = SafePublishAsync(connectionEvent, nameof(PlatformConnectionChangedEvent));
    }

    private void OnConnected(object? sender, ClientConnectedArgs e)
    {
        _logger.LogInformation("✅ KickLib client connected to Pusher (Socket ID: {SocketId})", e.SocketId);

        // Pusher auto-reconnect recovered (#529): tell subscribers — unless
        // the streamer intentionally disconnected, in which case a racing
        // reconnect must not flap the UI back to Connected.
        bool intentional;
        lock (_connectionStateLock)
        {
            intentional = _intentionalDisconnect;
        }

        if (intentional)
        {
            _logger.LogInformation("🔌 Ignoring Pusher reconnect after intentional Kick disconnect");
            return;
        }

        SetConnectionState(connected: true);
    }

    private void OnDisconnected(object? sender, EventArgs e)
    {
        _logger.LogWarning("⚠️ KickLib client disconnected from Pusher");

        // Pusher dropped (auto-reconnect pending): surface it immediately
        // (#529) instead of leaving Chat Hub/Chat/Home on a stale Connected.
        SetConnectionState(connected: false);
    }

    #endregion

    /// <summary>
    /// Disposes a shutdown CTS exactly once (#156, mirroring the #115
    /// YouTube fix): immediately when no consumer is running, otherwise on
    /// consumer completion — without waiting for it, so a stuck store or
    /// variable write cannot hang shutdown and the consumer's
    /// <c>ReadAllAsync</c> never observes a disposed token source (which
    /// could surface ObjectDisposedException in the loop). The Interlocked
    /// guard (one per CTS) keeps re-entered/concurrent Dispose calls from
    /// scheduling the disposal twice; <see cref="CancellationTokenSource.Dispose"/>
    /// is idempotent as a backstop.
    /// </summary>
    private void DisposeShutdownCtsWhenConsumerEnds(
        CancellationTokenSource shutdownCts, Task? consumerTask, ref int disposalScheduled)
    {
        if (Interlocked.Exchange(ref disposalScheduled, 1) != 0)
        {
            return;
        }

        if (consumerTask is null || consumerTask.IsCompleted)
        {
            shutdownCts.Dispose();
        }
        else
        {
            _ = consumerTask.ContinueWith(
                _ => shutdownCts.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;

        try
        {
            // Unsubscribe from events
            _kickClient.OnMessage -= OnChatMessage;
            _kickClient.OnSubscription -= OnSubscription;
            _kickClient.OnGiftedSubscription -= OnGiftedSubscription;
            _kickClient.OnUserBanned -= OnUserBanned;
            _kickClient.OnUserUnbanned -= OnUserUnbanned;
            _kickClient.OnMessageDeleted -= OnMessageDeleted;
            _kickClient.OnStreamStatusChanged -= OnStreamStatusChanged;
            _kickClient.OnStreamHost -= OnStreamHost;
            _kickClient.OnFollowersUpdated -= OnFollowersUpdated;
            _kickClient.OnRewardRedeemed -= OnRewardRedeemed;
            _kickClient.OnKicksGifted -= OnKicksGifted;
            _kickClient.OnConnected -= OnConnected;
            _kickClient.OnDisconnected -= OnDisconnected;

            // Disconnect unconditionally (#527, as in DisconnectAsync):
            // IsConnected is false during a Pusher auto-reconnect wait even
            // though the loop is armed, so gating here let a disposed
            // service's socket resurrect. The transport no-ops when there is
            // nothing to tear down. Both disconnect flags are set (as in
            // DisconnectAsync) so a callback already in flight cannot publish
            // Connected=true (#529) or process chat (#527) after disposal.
            _disconnectRequested = true;
            lock (_connectionStateLock)
            {
                _intentionalDisconnect = true;
            }

            _kickClient.DisconnectAsync().GetAwaiter().GetResult();

            // Stop the chat-store consumer (#54): complete the queue and
            // cancel the loop WITHOUT waiting for it (no shutdown hang); the
            // background consumer observes the cancellation and ends on its
            // own. Any still-queued writes are dropped.
            try
            {
                _storeQueue.Writer.TryComplete();
                _storeShutdownCts.Cancel();
            }
            catch (Exception storeEx)
            {
                _logger.LogWarning(storeEx, "Error stopping Kick chat-store consumer");
            }

            // Stop the follower-count consumer (#64) the same way: complete
            // the queue and cancel the loop WITHOUT waiting for it (no
            // shutdown hang); any still-pending count is dropped.
            try
            {
                _followerCountQueue.Writer.TryComplete();
                _followerCountShutdownCts.Cancel();
            }
            catch (Exception followerCountEx)
            {
                _logger.LogWarning(followerCountEx, "Error stopping Kick follower-count consumer");
            }

            _disposed = true;
            _logger.LogInformation("🧹 KickLibChatService disposed");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "❌ Error disposing KickLibChatService");
        }
        finally
        {
            // Guarantee the shutdown CTSs are cancelled and disposed on
            // every exit (#156): a fault in the unsubscribe/disconnect
            // steps above jumps straight to the catch and would otherwise
            // skip the consumer cancels entirely (leaking both CTSs and
            // leaving the consumers running). On the success path the
            // cancels above already ran and these are harmless no-ops
            // until disposal is scheduled below. Cancelling an
            // already-disposed CTS (consumer ended after an earlier
            // faulted Dispose) throws ObjectDisposedException — caught
            // here so it never surfaces to callers; disposal scheduling
            // itself is exactly-once via the helper's Interlocked guards.
            try
            {
                _storeShutdownCts.Cancel();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error cancelling Kick chat-store shutdown CTS during dispose");
            }

            try
            {
                _followerCountShutdownCts.Cancel();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error cancelling Kick follower-count shutdown CTS during dispose");
            }

            DisposeShutdownCtsWhenConsumerEnds(
                _storeShutdownCts, _storeConsumerTask, ref _storeShutdownCtsDisposalScheduled);
            DisposeShutdownCtsWhenConsumerEnds(
                _followerCountShutdownCts, _followerCountConsumerTask, ref _followerCountShutdownCtsDisposalScheduled);
        }
    }
}
