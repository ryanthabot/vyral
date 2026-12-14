using Microsoft.Extensions.Logging;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using VyralBot.Core.Models;
using VyralBot.Core.Services.Chat;
using VyralBot.Core.Services.EventBus;
using VyralBot.Data;
using VyralBot.Data.Entities;
using VyralBot.Integrations.YouTube.Events;

namespace VyralBot.Integrations.YouTube;

/// <summary>
/// YouTube Live Chat service that polls for messages using YouTube Data API v3.
/// Handles token refresh, live broadcast discovery, and sending/receiving chat messages.
/// </summary>
public class YouTubeChatService : IYouTubeService, IDisposable
{
    private readonly ILogger<YouTubeChatService> _logger;
    private readonly IDataService _dataService;
    private readonly IEventBus _eventBus;
    private readonly IChatMessageStore? _chatMessageStore;

    /// <summary>
    /// Bounded chat-store queue (#63, mirroring #61/#54 for Twitch/Kick):
    /// storing a chat message only enqueues here (non-blocking TryWrite);
    /// one background consumer drains it serially. Under sustained overload
    /// the OLDEST pending write is dropped instead of stalling the poll
    /// loop on SQLite I/O.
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

    private sealed record ChatStoreItem(string Platform, string Channel, IEvent Event);

    /// <summary>
    /// Per-discovery-round token-refresh budget (#170): shared by the
    /// 'active' and fallback broadcast queries in one
    /// <see cref="FindActiveLiveChatIdAsync"/> round so a persistently
    /// rejected token costs at most one successful refresh per round, not
    /// one per query. Only a refresh that actually succeeded claims the
    /// budget (#243): a failed refresh (proactive or reactive) leaves the
    /// remaining paths free to make their one reactive attempt, while a
    /// successful refresh claims it even if the broadcasts still reject
    /// the new token, so the fallback query does not refresh again.
    /// </summary>
    private sealed class BroadcastDiscoveryRefreshBudget
    {
        public bool RefreshSucceeded { get; set; }
    }

    private readonly HttpClient _httpClient;

    private Platform? _platform;
    private string? _currentChannel;
    private string? _botUsername;
    private string? _accessToken;
    private string? _refreshToken;
    private string? _liveChatId;
    private string? _nextPageToken;
    private bool _disposed;
    private bool _isConnected;
    private CancellationTokenSource? _pollCts;
    private Task? _pollTask;

    // Track the last poll time to honor YouTube's pollingIntervalMillis
    private int _pollingIntervalMs = 5000; // Default 5 seconds, YouTube API will tell us the real interval

    public bool IsConnected => _isConnected;

    /// <inheritdoc />
    public bool RequiresReauth { get; private set; }

    /// <inheritdoc />
    public string? ReauthReason { get; private set; }

    /// <inheritdoc />
    public string LiveChatState { get; private set; } = "NotConnected";

    /// <summary>Publishes a live-chat state transition to the EventBus (deduped per state).</summary>
    private async Task SetLiveChatStateAsync(string state, string message)
    {
        if (string.Equals(LiveChatState, state, StringComparison.Ordinal))
        {
            return;
        }

        LiveChatState = state;
        _logger.LogInformation("📺 YouTube live chat state: {State} — {Message}", state, message);
        try
        {
            await _eventBus.PublishAsync(new Events.YouTubeLiveChatStateEvent { State = state, Message = message, Source = "YouTubeChatService" });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to publish the YouTube live chat state change");
        }
    }
    public string? Channel => _currentChannel;
    public string? BotUsername => _botUsername;

    private const string YouTubeApiBase = "https://www.googleapis.com/youtube/v3";
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";

    public YouTubeChatService(
        ILogger<YouTubeChatService> logger,
        IDataService dataService,
        IEventBus eventBus,
        IChatMessageStore? chatMessageStore = null)
    {
        _logger = logger;
        _dataService = dataService;
        _eventBus = eventBus;
        _chatMessageStore = chatMessageStore;

        // Explicit short timeout (#63): the HttpClient default is 100s, and
        // most call sites (send, token refresh, broadcast discovery) pass no
        // CancellationToken — one stalled Google response would freeze
        // polling/disconnect for ~100s. Bounding the client bounds every
        // SendAsync/PostAsync path regardless of the caller's token.
        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

        // Single chat-store consumer (#63): started only when a store is
        // present; it is the ONLY task that ever calls the store.
        if (_chatMessageStore != null)
        {
            _storeConsumerTask = Task.Run(StoreWritesLoopAsync);
        }
    }

    public async Task ConnectAsync(string username, string accessToken, string channel)
    {
        await ConnectAsync(username, accessToken, null, channel);
    }

    public async Task ConnectAsync(string username, string accessToken, string? refreshToken, string channel)
    {
        if (string.IsNullOrEmpty(accessToken))
            throw new ArgumentNullException(nameof(accessToken));

        _logger.LogInformation("🎬 Connecting to YouTube Live Chat - Channel: {Channel}, Username: {Username}",
            channel, username);
        RequiresReauth = false;
        ReauthReason = null;
        await SetLiveChatStateAsync("Connecting", "Connecting to YouTube live chat…");

        _botUsername = username;
        _currentChannel = channel;
        _accessToken = accessToken;
        _refreshToken = refreshToken;

        // Load platform settings from DB
        _platform = await _dataService.GetPlatformByNameAsync("YouTube");
        if (_platform == null)
        {
            _logger.LogError("❌ YouTube platform not found in database");
            throw new InvalidOperationException("YouTube platform not configured");
        }

        // Use refresh token from platform if not provided
        if (string.IsNullOrEmpty(_refreshToken))
            _refreshToken = _platform.RefreshToken;

        // Refresh token if expired or about to expire
        if (_platform.TokenExpiresAt.HasValue && _platform.TokenExpiresAt.Value <= DateTime.UtcNow.AddMinutes(5))
        {
            _logger.LogInformation("🔄 Access token expired or expiring soon, refreshing...");
            var refreshed = await RefreshTokenAsync();
            if (!refreshed)
            {
                _logger.LogError("❌ Failed to refresh YouTube access token");
                throw new YouTubeReauthException("Failed to refresh YouTube access token. Please re-authorize.", ReauthReason);
            }
        }

        // Try to find an active live broadcast
        _liveChatId = await FindActiveLiveChatIdAsync();

        if (string.IsNullOrEmpty(_liveChatId))
        {
            _logger.LogWarning("⚠️ No active YouTube live broadcast found. Will retry periodically.");
            // Still mark as connected — we'll poll for a live broadcast
            await SetLiveChatStateAsync("WaitingForBroadcast",
                "YouTube connected — your channel isn't live right now, so there's no live chat to read. Chat messages will appear once you go live.");
        }
        else
        {
            _logger.LogInformation("✅ Found active live chat: {LiveChatId}", _liveChatId);
            await SetLiveChatStateAsync("Listening", "YouTube live chat is active — listening to your stream's chat.");
        }

        _isConnected = true;

        // Start polling task
        _pollCts = new CancellationTokenSource();
        _pollTask = Task.Run(() => PollLoopAsync(_pollCts.Token));

        // Publish connection event
        await _eventBus.PublishAsync(new PlatformConnectionChangedEvent
        {
            Source = "YouTubeChatService",
            Platform = "YouTube",
            Connected = true,
            Channel = _currentChannel,
            BotUsername = _botUsername
        });

        _logger.LogInformation("✅ YouTube Live Chat service connected for channel: {Channel}", _currentChannel);
    }

    public async Task DisconnectAsync()
    {
        _logger.LogInformation("🔌 Disconnecting from YouTube Live Chat...");

        _isConnected = false;
        _liveChatId = null;
        _nextPageToken = null;

        // Cancel polling
        _pollCts?.Cancel();
        if (_pollTask != null)
        {
            try
            {
                await _pollTask;
            }
            catch (OperationCanceledException)
            {
                // Expected
            }
        }
        _pollCts?.Dispose();
        _pollCts = null;
        _pollTask = null;

        // Reset the live-chat state so the UI no longer reports "Listening"/"WaitingForBroadcast"
        await SetLiveChatStateAsync("NotConnected", "Disconnected from YouTube live chat.");

        // Publish disconnection event
        await _eventBus.PublishAsync(new PlatformConnectionChangedEvent
        {
            Source = "YouTubeChatService",
            Platform = "YouTube",
            Connected = false,
            Channel = _currentChannel,
            BotUsername = _botUsername
        });

        _logger.LogInformation("✅ Disconnected from YouTube Live Chat");
    }

    public async Task SendMessageAsync(string message)
    {
        if (!_isConnected)
            throw new InvalidOperationException("Not connected to YouTube");

        // If we don't have a liveChatId, try to find one before giving up
        if (string.IsNullOrEmpty(_liveChatId))
        {
            _logger.LogInformation("🔍 No liveChatId cached, attempting to find active broadcast...");
            _liveChatId = await FindActiveLiveChatIdAsync();
        }

        if (string.IsNullOrEmpty(_liveChatId))
            throw new InvalidOperationException("No active live chat found. You must be streaming live on YouTube to send messages.");

        // Ensure token is fresh
        await EnsureTokenFreshAsync();

        var payload = new
        {
            snippet = new
            {
                liveChatId = _liveChatId,
                type = "textMessageEvent",
                textMessageDetails = new
                {
                    messageText = message
                }
            }
        };

        var json = JsonSerializer.Serialize(payload);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{YouTubeApiBase}/liveChat/messages?part=snippet");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        request.Content = content;

        var response = await _httpClient.SendAsync(request);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync();
            _logger.LogError("❌ Failed to send YouTube chat message: {Status} - {Error}",
                response.StatusCode, errorBody);

            // Check for auth errors
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
                response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                // Try refresh and retry once — the request must be REBUILT because a
                // sent HttpRequestMessage (with its consumed content) cannot be resent.
                if (await RefreshTokenAsync())
                {
                    using var retryRequest = new HttpRequestMessage(HttpMethod.Post, $"{YouTubeApiBase}/liveChat/messages?part=snippet");
                    retryRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
                    retryRequest.Content = new StringContent(json, Encoding.UTF8, "application/json");
                    response = await _httpClient.SendAsync(retryRequest);
                    if (response.IsSuccessStatusCode)
                    {
                        _logger.LogInformation("✅ YouTube chat message sent after token refresh: {Message}", message);
                        return;
                    }
                }
            }

            throw new InvalidOperationException($"Failed to send YouTube chat message: {response.StatusCode} - {errorBody}");
        }

        _logger.LogInformation("✅ YouTube chat message sent: {Message}", message);
    }

    #region Stream Info Update

    /// <inheritdoc />
    public async Task<YouTubeActionResponse> UpdateStreamInfoAsync(string? title, string? description)
    {
        if (!_isConnected)
        {
            return new YouTubeActionResponse(false, "YouTube is not connected — connect YouTube in Platforms first.");
        }

        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(description))
        {
            return new YouTubeActionResponse(false, "Nothing to update — enter a title or description first.");
        }

        try
        {
            await EnsureTokenFreshAsync();

            var broadcastId = await FindActiveBroadcastIdAsync();
            if (string.IsNullOrEmpty(broadcastId))
            {
                return new YouTubeActionResponse(false,
                    "No active YouTube broadcast found — you're not live right now, so there's nothing to update. Go live and try again.");
            }

            // Fetch the full broadcast resource (snippet + status), modify only the
            // provided snippet fields, then PUT the whole resource back — YouTube
            // requires the status part to be included unchanged.
            var getUrl = $"{YouTubeApiBase}/liveBroadcasts?part=snippet,status&id={broadcastId}";
            var (getStatusCode, getBody, getSuccess) = await SendYouTubeApiAsync(HttpMethod.Get, getUrl, jsonBody: null);
            if (!getSuccess)
            {
                _logger.LogWarning("⚠️ Failed to load the YouTube broadcast resource (status={Status}): {Body}",
                    getStatusCode, getBody);
                return new YouTubeActionResponse(false,
                    $"Could not load the YouTube broadcast ({(int)getStatusCode}). Try again in a moment.");
            }

            JsonNode? broadcastNode;
            try
            {
                broadcastNode = JsonNode.Parse(getBody)?["items"]?[0];
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to parse the YouTube broadcast resource");
                broadcastNode = null;
            }

            if (broadcastNode?["snippet"] == null)
            {
                return new YouTubeActionResponse(false,
                    "The YouTube broadcast payload was missing its snippet — try again in a moment.");
            }

            if (!string.IsNullOrWhiteSpace(title))
            {
                broadcastNode["snippet"]!["title"] = title.Trim();
            }

            if (!string.IsNullOrWhiteSpace(description))
            {
                broadcastNode["snippet"]!["description"] = description.Trim();
            }

            var putUrl = $"{YouTubeApiBase}/liveBroadcasts?part=snippet,status";
            var (putStatusCode, putBody, putSuccess) = await SendYouTubeApiAsync(
                HttpMethod.Put, putUrl, broadcastNode.ToJsonString());

            if (!putSuccess)
            {
                _logger.LogWarning("⚠️ YouTube broadcast update failed (status={Status}): {Body}",
                    putStatusCode, putBody);

                if (putStatusCode == System.Net.HttpStatusCode.Forbidden)
                {
                    return new YouTubeActionResponse(false,
                        "YouTube rejected the update (403). Re-run the YouTube setup in Platforms to grant the updated permissions.");
                }

                return new YouTubeActionResponse(false, $"YouTube rejected the update ({(int)putStatusCode}).");
            }

            _logger.LogInformation("✅ Updated YouTube broadcast info for {BroadcastId}", broadcastId);

            var changedTitle = !string.IsNullOrWhiteSpace(title);
            var changedDescription = !string.IsNullOrWhiteSpace(description);
            var message = changedTitle && changedDescription
                ? "YouTube stream updated — title and description saved."
                : changedTitle
                    ? $"YouTube stream updated — title set to \"{title!.Trim()}\"."
                    : "YouTube stream updated — description saved.";
            return new YouTubeActionResponse(true, message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "❌ Error updating YouTube stream info");
            return new YouTubeActionResponse(false, $"Updating the YouTube stream failed: {ex.Message}");
        }
    }

    /// <summary>
    /// GET liveBroadcasts (active, mine) → the active broadcast id, or null when none.
    /// </summary>
    private async Task<string?> FindActiveBroadcastIdAsync()
    {
        var url = $"{YouTubeApiBase}/liveBroadcasts?part=id&broadcastStatus=active&mine=true";
        var (statusCode, body, success) = await SendYouTubeApiAsync(HttpMethod.Get, url, jsonBody: null);
        if (!success)
        {
            _logger.LogWarning("⚠️ Failed to look up the active YouTube broadcast (status={Status}): {Body}",
                statusCode, body);
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("items", out var items) && items.GetArrayLength() > 0 &&
                items[0].TryGetProperty("id", out var id))
            {
                var broadcastId = id.GetString();
                if (!string.IsNullOrEmpty(broadcastId))
                {
                    _logger.LogInformation("🔴 Found active YouTube broadcast {BroadcastId}", broadcastId);
                    return broadcastId;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse the YouTube liveBroadcasts lookup response");
        }

        return null;
    }

    /// <summary>
    /// Sends an authenticated YouTube Data API request, refreshing the token and
    /// retrying once on 401 (the request is rebuilt because a sent
    /// HttpRequestMessage cannot be resent). 403 is NOT retried — it usually
    /// means a missing scope, and a refresh would wrongly flag RequiresReauth.
    /// </summary>
    private async Task<(System.Net.HttpStatusCode StatusCode, string Body, bool Success)> SendYouTubeApiAsync(
        HttpMethod method, string url, string? jsonBody)
    {
        async Task<(System.Net.HttpStatusCode StatusCode, string Body)> SendOnceAsync()
        {
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
            if (jsonBody != null)
            {
                request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            }

            using var response = await _httpClient.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, body);
        }

        var (statusCode, body) = await SendOnceAsync();

        if (statusCode == System.Net.HttpStatusCode.Unauthorized && await RefreshTokenAsync())
        {
            (statusCode, body) = await SendOnceAsync();
        }

        var success = (int)statusCode >= 200 && (int)statusCode < 300;
        return (statusCode, body, success);
    }

    #endregion

    #region Message Moderation

    /// <inheritdoc />
    public async Task<bool> DeleteMessageAsync(string messageId)
    {
        if (!_isConnected)
        {
            _logger.LogDebug("YouTube message delete skipped — not connected");
            return false;
        }

        if (string.IsNullOrWhiteSpace(messageId))
        {
            _logger.LogDebug("YouTube message delete requested without a message id — nothing to delete");
            return false;
        }

        try
        {
            await EnsureTokenFreshAsync();

            // DELETE /liveChat/messages only needs the (globally unique)
            // message id — no liveChatId required, so deletes work even while
            // waiting for the next broadcast. youtube.force-ssl (the wizard's
            // scope) covers it; the token's channel must own the chat.
            var url = $"{YouTubeApiBase}/liveChat/messages?id={Uri.EscapeDataString(messageId)}";
            var (statusCode, body, success) = await SendYouTubeApiAsync(HttpMethod.Delete, url, jsonBody: null);

            if (!success)
            {
                _logger.LogWarning("⚠️ YouTube message delete failed (status={Status}, message={MessageId}): {Body}",
                    (int)statusCode, messageId, body);
                return false;
            }

            _logger.LogInformation("🗑️ Deleted YouTube live chat message {MessageId}", messageId);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "❌ Exception deleting YouTube live chat message {MessageId}", messageId);
            return false;
        }
    }

    #endregion

    #region Polling

    private async Task PollLoopAsync(CancellationToken ct)
    {
        _logger.LogInformation("📡 YouTube chat poll loop started");

        // If no live chat yet, poll for broadcast every 30s
        var broadcastCheckInterval = TimeSpan.FromSeconds(30);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                // If we don't have a liveChatId, try to find one
                if (string.IsNullOrEmpty(_liveChatId))
                {
                    _liveChatId = await FindActiveLiveChatIdAsync(ct);
                    if (!string.IsNullOrEmpty(_liveChatId))
                    {
                        _logger.LogInformation("🔴 Found active live broadcast! LiveChatId: {LiveChatId}", _liveChatId);
                        _nextPageToken = null; // Reset page token for new chat
                        await SetLiveChatStateAsync("Listening", "You're live on YouTube — live chat is active.");
                    }
                    else
                    {
                        await Task.Delay(broadcastCheckInterval, ct);
                        continue;
                    }
                }

                // Poll for messages
                await PollMessagesAsync(ct);

                // Respect YouTube's polling interval
                await Task.Delay(_pollingIntervalMs, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden ||
                                                    ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // Stream may have ended - clear liveChatId and go back to checking
                _logger.LogWarning("⚠️ Live chat no longer available (stream may have ended). Waiting for next broadcast...");
                _liveChatId = null;
                _nextPageToken = null;
                await SetLiveChatStateAsync("WaitingForBroadcast", "The YouTube stream ended — waiting for you to go live again.");
                await Task.Delay(broadcastCheckInterval, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "❌ Error in YouTube chat poll loop");
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
        }

        _logger.LogInformation("📡 YouTube chat poll loop stopped");
    }

    private async Task PollMessagesAsync(CancellationToken ct)
    {
        await EnsureTokenFreshAsync();

        var url = $"{YouTubeApiBase}/liveChat/messages?liveChatId={_liveChatId}&part=snippet,authorDetails";
        if (!string.IsNullOrEmpty(_nextPageToken))
            url += $"&pageToken={_nextPageToken}";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);

        var response = await _httpClient.SendAsync(request, ct);

        if (!response.IsSuccessStatusCode)
        {
            // 401/403 → refresh token and retry once within this poll iteration.
            // The request must be REBUILT because a sent HttpRequestMessage cannot be resent.
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
                response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                _logger.LogWarning("🔄 YouTube API returned {Status}, refreshing token...", response.StatusCode);
                if (await RefreshTokenAsync())
                {
                    // Retry once after refresh with a fresh request message
                    using var retryRequest = new HttpRequestMessage(HttpMethod.Get, url);
                    retryRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
                    response = await _httpClient.SendAsync(retryRequest, ct);
                }
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(ct);

                // 404 → stream ended
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    throw new HttpRequestException($"Live chat not found", null, System.Net.HttpStatusCode.NotFound);
                }

                _logger.LogError("❌ YouTube chat poll failed: {Status} - {Error}", response.StatusCode, errorBody);
                return;
            }
        }

        var json = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        // Update page token for next poll
        if (root.TryGetProperty("nextPageToken", out var nextToken))
            _nextPageToken = nextToken.GetString();

        // Process messages BEFORE adopting the new polling interval (#460):
        // a malformed interval must never be able to drop this poll's batch.
        if (root.TryGetProperty("items", out var items))
        {
            foreach (var item in items.EnumerateArray())
            {
                try
                {
                    await ProcessChatMessageAsync(item);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error processing YouTube chat message");
                }
            }
        }

        // Adopt YouTube's recommended interval for the NEXT poll only, after the
        // batch above has been handled (#460). ResolvePollingIntervalMs never
        // throws: a missing/malformed value keeps the previous interval.
        var previousIntervalMs = _pollingIntervalMs;
        _pollingIntervalMs = ResolvePollingIntervalMs(root, _pollingIntervalMs);
        if (_pollingIntervalMs != previousIntervalMs)
        {
            _logger.LogDebug("YouTube polling interval: {Interval}ms", _pollingIntervalMs);
        }
    }

    /// <summary>Floor for the adopted poll interval (ms): stops a 0/tiny API value hot-looping quota (#460).</summary>
    internal const int MinPollingIntervalMs = 1000;

    /// <summary>Ceiling for the adopted poll interval (ms): stops a bogus huge API value stalling chat.</summary>
    internal const int MaxPollingIntervalMs = 60000;

    /// <summary>
    /// Resolves the next poll interval from a <c>liveChat/messages</c> response (#460).
    /// Returns <paramref name="currentIntervalMs"/> unchanged when
    /// <c>pollingIntervalMillis</c> is absent or not a plain Int32 (string, float,
    /// bool, null, out-of-range). The ValueKind guard matters:
    /// <see cref="JsonElement.TryGetInt32"/> itself throws for non-Number kinds,
    /// so it is only called once the element is known to be a JSON number —
    /// unlike the previous bare <c>GetInt32()</c> which dropped the whole batch.
    /// Valid values are clamped to [<see cref="MinPollingIntervalMs"/>,
    /// <see cref="MaxPollingIntervalMs"/>] so 0 cannot hot-loop and a negative
    /// cannot make <c>Task.Delay</c> throw in the poll loop.
    /// </summary>
    internal static int ResolvePollingIntervalMs(JsonElement root, int currentIntervalMs)
    {
        if (!root.TryGetProperty("pollingIntervalMillis", out var intervalProp) ||
            intervalProp.ValueKind != JsonValueKind.Number)
        {
            return currentIntervalMs;
        }

        if (!intervalProp.TryGetInt32(out var requestedMs))
        {
            return currentIntervalMs;
        }

        return Math.Clamp(requestedMs, MinPollingIntervalMs, MaxPollingIntervalMs);
    }

    private async Task ProcessChatMessageAsync(JsonElement item)
    {
        await Task.CompletedTask;

        if (!item.TryGetProperty("snippet", out var snippet))
            return;
        if (!item.TryGetProperty("authorDetails", out var author))
            return;

        var messageType = snippet.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;
        if (string.IsNullOrEmpty(messageType))
            return;

        var displayName = author.TryGetProperty("displayName", out var dnProp) ? dnProp.GetString() ?? "" : "";
        var channelId = author.TryGetProperty("channelId", out var cidProp) ? cidProp.GetString() ?? "" : "";
        var profileImage = author.TryGetProperty("profileImageUrl", out var piProp) ? piProp.GetString() : null;
        var isModerator = author.TryGetProperty("isChatModerator", out var modProp) && modProp.GetBoolean();
        var isOwner = author.TryGetProperty("isChatOwner", out var ownerProp) && ownerProp.GetBoolean();
        var isMember = author.TryGetProperty("isChatSponsor", out var memberProp) && memberProp.GetBoolean();
        var messageId = item.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
        var publishedAt = snippet.TryGetProperty("publishedAt", out var pubProp)
            ? DateTime.TryParse(pubProp.GetString(), out var dt) ? dt : (DateTime?)null
            : null;

        // Text messages keep their raw text; special events (superchats, super
        // stickers, new members, member milestones) are mapped to a synthetic
        // display message so they are no longer silently dropped.
        var messageText = messageType == "textMessageEvent"
            ? (snippet.TryGetProperty("textMessageDetails", out var textDetails) &&
               textDetails.TryGetProperty("messageText", out var msgProp)
                ? msgProp.GetString() ?? ""
                : "")
            : BuildSpecialEventMessage(messageType, displayName, snippet);

        // Membership events (new member / member milestone) also publish a
        // structured event so the UI gets the member level without having to
        // parse it out of the synthetic chat text. Published before the
        // empty-message gate below so it fires exactly once per event.
        if (messageType is "newSponsorEvent" or "memberMilestoneChatEvent")
        {
            await PublishMembershipEventAsync(messageType, channelId, displayName, snippet);
        }

        // Super Chats / Super Stickers (YouTube's cheer equivalent) likewise
        // publish a structured event with the raw amount, currency and comment
        // so alerts, statistics and currency pipelines don't have to parse the
        // display string. Same fire-before-the-gate pattern as membership.
        if (messageType is "superChatEvent" or "superStickerEvent")
        {
            await PublishSuperChatEventAsync(messageType, channelId, displayName, snippet, publishedAt);
        }

        if (string.IsNullOrEmpty(messageText))
            return;

        var chatEvent = new YouTubeChatMessageEvent
        {
            Source = "YouTube",
            Channel = _currentChannel ?? "Unknown",
            Username = displayName,
            UserId = channelId,
            Message = messageText,
            DisplayName = displayName,
            ProfileImageUrl = profileImage,
            IsModerator = isModerator,
            IsOwner = isOwner,
            IsMember = isMember,
            MessageId = messageId,
            PublishedAt = publishedAt,
            LiveChatId = _liveChatId
        };

        // Publish inline, in arrival order (typed before generic): this handler
        // is already async and PublishAsync is a non-blocking channel write
        // (DropOldest, synchronous in the normal path), so awaiting it does not
        // block the poll thread on handlers — Task.Run only lost the order (#33).
        try
        {
            await _eventBus.PublishAsync(chatEvent).ConfigureAwait(false);
            _logger.LogDebug("✅ Published YouTubeChatMessageEvent from {Username}", displayName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "❌ Failed to publish YouTubeChatMessageEvent for {Username}", displayName);
        }

        // Also publish the platform-agnostic chat message event so unified
        // pipelines (commands, currency, giveaways, polls, watchtime) run for
        // YouTube messages too (KI-1: this event was previously never published).
        var genericEvent = new ChatMessageReceivedEvent
        {
            Source = "YouTube",
            Platform = "YouTube",
            Channel = _currentChannel ?? "Unknown",
            Username = displayName,
            UserId = channelId,
            Message = messageText,
            IsModerator = isModerator,
            IsSubscriber = isMember,
            IsVip = false,
            IsBroadcaster = isOwner ||
                (!string.IsNullOrEmpty(_currentChannel) &&
                 string.Equals(displayName, _currentChannel, StringComparison.OrdinalIgnoreCase)),
            MessageId = string.IsNullOrEmpty(messageId) ? null : $"youtube:{messageId}"
        };

        try
        {
            await _eventBus.PublishAsync(genericEvent).ConfigureAwait(false);
            _logger.LogDebug("✅ Published ChatMessageReceivedEvent from YouTube user {Username}", displayName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "❌ Failed to publish ChatMessageReceivedEvent for {Username}", displayName);
        }

        // Store in database (enqueue only, #63): a non-blocking TryWrite to
        // the bounded DropOldest store queue. The single consumer performs
        // the SQLite I/O off the poll path, so a slow/locked DB cannot hold
        // up the rest of this poll batch, the next message's publishes, or
        // the next poll. YoutubeChatEnabled gating is preserved.
        if (_platform?.YoutubeChatEnabled ?? true)
        {
            SafeStoreAsync(chatEvent);
        }

        _logger.LogDebug("💬 YouTube chat: {Username}: {Message}", displayName, messageText);
    }

    /// <summary>
    /// Enqueues a chat event for persistence without blocking the poll loop
    /// (#63, mirroring #54/#61). This is a non-blocking TryWrite to the
    /// bounded DropOldest store queue: it never spawns a task per message
    /// and never blocks; under sustained overload the oldest PENDING write
    /// is dropped instead of queueing unboundedly. The single background
    /// consumer (<see cref="StoreWritesLoopAsync"/>) performs the real
    /// SQLite I/O serially in arrival order and logs failures exactly as
    /// the old inline write did (LogWarning), so a faulted write is never
    /// lost silently and never faults the consumer or the caller.
    /// </summary>
    private void SafeStoreAsync(YouTubeChatMessageEvent chatEvent)
    {
        if (_chatMessageStore == null || _disposed)
        {
            return;
        }

        // TryWrite returns false only once the queue is completed (Dispose);
        // with DropOldest it otherwise always succeeds without blocking.
        _storeQueue.Writer.TryWrite(new ChatStoreItem("YouTube", _currentChannel ?? "Unknown", chatEvent));
    }

    /// <summary>
    /// Single-consumer store loop (#63): drains <see cref="_storeQueue"/>
    /// serially, awaiting each store write in arrival order. A faulting
    /// write is caught and logged (same LogWarning template as the old
    /// inline write) and the loop continues with the next item.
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
                    _logger.LogWarning(storeEx, "Failed to store YouTube chat message from {Username}", (item.Event as YouTubeChatMessageEvent)?.Username ?? "unknown");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown (Dispose cancels the token) - fall through.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "YouTube chat-store consumer loop terminated unexpectedly");
        }
    }

    /// <summary>
    /// Publishes a structured <see cref="YouTubeMembershipEvent"/> for a new-member
    /// ("newSponsorEvent") or member-milestone ("memberMilestoneChatEvent") live chat
    /// event. Awaited inline by the (already async) poll handler with the same
    /// try/catch logging the chat message publishes use, so a publish failure never
    /// breaks the poll loop and enqueue order matches arrival order (#33).
    /// </summary>
    private async Task PublishMembershipEventAsync(string messageType, string channelId, string displayName, JsonElement snippet)
    {
        // newSponsorEvent → newSponsorDetails.memberLevelName;
        // memberMilestoneChatEvent → memberMilestoneChatDetails.memberLevelName.
        var level = messageType == "memberMilestoneChatEvent"
            ? (snippet.TryGetProperty("memberMilestoneChatDetails", out var milestoneDetails) &&
               milestoneDetails.TryGetProperty("memberLevelName", out var milestoneLevel)
                ? milestoneLevel.GetString() ?? ""
                : "")
            : (snippet.TryGetProperty("newSponsorDetails", out var sponsorDetails) &&
               sponsorDetails.TryGetProperty("memberLevelName", out var sponsorLevel)
                ? sponsorLevel.GetString() ?? ""
                : "");

        var membershipEvent = new YouTubeMembershipEvent
        {
            Source = "YouTube",
            Username = displayName,
            UserId = channelId,
            Level = level,
            IsMilestone = messageType == "memberMilestoneChatEvent"
        };

        try
        {
            await _eventBus.PublishAsync(membershipEvent).ConfigureAwait(false);
            _logger.LogDebug("✅ Published YouTubeMembershipEvent for {Username} (milestone: {IsMilestone}, level: {Level})",
                displayName, membershipEvent.IsMilestone, membershipEvent.Level);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "❌ Failed to publish YouTubeMembershipEvent for {Username}", displayName);
        }
    }

    /// <summary>
    /// Publishes a structured <see cref="YouTubeSuperChatEvent"/> for a Super Chat
    /// ("superChatEvent") or Super Sticker ("superStickerEvent") live chat event —
    /// YouTube's cheer equivalent. Awaited inline by the (already async) poll
    /// handler with the same try/catch logging the chat message publishes use, so a
    /// publish failure never breaks the poll loop and enqueue order matches
    /// arrival order (#33).
    /// </summary>
    private async Task PublishSuperChatEventAsync(string messageType, string channelId, string displayName, JsonElement snippet, DateTime? publishedAt)
    {
        // superChatEvent → superChatDetails; superStickerEvent → superStickerDetails.
        var details = messageType == "superChatEvent"
            ? snippet.TryGetProperty("superChatDetails", out var superChatDetails) ? superChatDetails : default
            : snippet.TryGetProperty("superStickerDetails", out var superStickerDetails) ? superStickerDetails : default;
        if (details.ValueKind == JsonValueKind.Undefined)
            return;

        // Google serializes 64-bit ints as JSON numbers, but protobuf-JSON
        // conventions allow strings — accept both so the amount never reads 0.
        var amountMicros = 0L;
        if (details.TryGetProperty("amountMicros", out var microsProp))
        {
            if (microsProp.ValueKind == JsonValueKind.Number)
            {
                amountMicros = microsProp.GetInt64();
            }
            else if (microsProp.ValueKind == JsonValueKind.String &&
                     long.TryParse(microsProp.GetString(), out var parsedMicros))
            {
                amountMicros = parsedMicros;
            }
        }
        var amountDisplayString = details.TryGetProperty("amountDisplayString", out var amountProp)
            ? amountProp.GetString() ?? ""
            : "";
        var currency = details.TryGetProperty("currency", out var currencyProp)
            ? currencyProp.GetString() ?? ""
            : "";
        // Only Super Chats carry a user comment; Super Stickers have sticker art.
        var comment = messageType == "superChatEvent" &&
                      details.TryGetProperty("userComment", out var commentProp)
            ? commentProp.GetString()
            : null;
        var stickerText = messageType == "superStickerEvent" &&
                          details.TryGetProperty("superStickerMetadata", out var metadata) &&
                          metadata.TryGetProperty("stickerDisplayText", out var stickerProp)
            ? stickerProp.GetString()
            : null;

        var superChatEvent = new YouTubeSuperChatEvent
        {
            Source = "YouTube",
            Username = displayName,
            UserId = channelId,
            AmountMicros = amountMicros,
            AmountDisplayString = amountDisplayString,
            Currency = currency,
            Message = comment,
            IsSuperSticker = messageType == "superStickerEvent",
            StickerDisplayText = stickerText,
            CheeredAt = publishedAt
        };

        try
        {
            await _eventBus.PublishAsync(superChatEvent).ConfigureAwait(false);
            _logger.LogDebug("✅ Published YouTubeSuperChatEvent for {Username} ({Amount} {Currency}, sticker: {IsSticker})",
                displayName, superChatEvent.AmountDisplayString, superChatEvent.Currency, superChatEvent.IsSuperSticker);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "❌ Failed to publish YouTubeSuperChatEvent for {Username}", displayName);
        }
    }

    /// <summary>
    /// Builds a synthetic chat message for YouTube special events (superchat,
    /// super sticker, new member, member milestone) from the event snippet.
    /// Returns an empty string when the payload can't be mapped.
    /// </summary>
    private static string BuildSpecialEventMessage(string messageType, string displayName, JsonElement snippet)
    {
        try
        {
            switch (messageType)
            {
                case "superChatEvent":
                case "superStickerEvent":
                    var details = messageType == "superChatEvent"
                        ? snippet.TryGetProperty("superChatDetails", out var superChatDetails) ? superChatDetails : default
                        : snippet.TryGetProperty("superStickerDetails", out var superStickerDetails) ? superStickerDetails : default;
                    if (details.ValueKind == JsonValueKind.Undefined)
                        return string.Empty;

                    var amount = details.TryGetProperty("amountDisplayString", out var amountProp)
                        ? amountProp.GetString() : null;
                    var comment = details.TryGetProperty("userComment", out var commentProp)
                        ? commentProp.GetString() : null;
                    var kind = messageType == "superChatEvent" ? "super chatted" : "sent a Super Sticker";

                    // 💎 prefix + "!"/" - " separators mirror how the Twitch cheer
                    // handler renders bits messages (ChatViewModel.OnTwitchCheerAsync),
                    // so unified chat shows cheers and Super Chats identically.
                    return string.IsNullOrEmpty(comment)
                        ? $"💎 {displayName} {kind} {amount ?? "a gift"}!"
                        : $"💎 {displayName} {kind} {amount ?? "a gift"}! - {comment}";

                case "newSponsorEvent":
                    return $"🌟 {displayName} became a member!";

                case "memberMilestoneChatEvent":
                    var milestoneDetails = snippet.TryGetProperty("memberMilestoneChatDetails", out var mmd)
                        ? mmd : default;
                    var level = milestoneDetails.ValueKind != JsonValueKind.Undefined &&
                                milestoneDetails.TryGetProperty("memberLevelName", out var levelProp)
                        ? levelProp.GetString() : null;
                    var milestoneComment = milestoneDetails.ValueKind != JsonValueKind.Undefined &&
                                           milestoneDetails.TryGetProperty("memberComment", out var mcProp)
                        ? mcProp.GetString() : null;
                    var milestoneText = string.IsNullOrEmpty(level)
                        ? $"🌟 {displayName} reached a membership milestone!"
                        : $"🌟 {displayName} reached a membership milestone ({level})!";
                    return string.IsNullOrEmpty(milestoneComment) ? milestoneText : $"{milestoneText}: {milestoneComment}";

                default:
                    return string.Empty;
            }
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    #endregion

    #region Live Broadcast Discovery

    private async Task<string?> FindActiveLiveChatIdAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // One refresh budget for the whole round (#170): the proactive
            // expiry refresh (if any) and both broadcast queries share it, so
            // a persistently rejected token costs at most one successful
            // refresh per round instead of one per query. The budget is
            // claimed only when the proactive refresh actually succeeded
            // (#243); a failed proactive refresh leaves the reactive
            // refresh+retry on 401/403 available.
            var refreshBudget = new BroadcastDiscoveryRefreshBudget();
            if (await EnsureTokenFreshAsync(cancellationToken))
                refreshBudget.RefreshSucceeded = true;

            // First try active broadcasts
            var chatId = await QueryBroadcastsForChatIdAsync("active", cancellationToken, refreshBudget);
            if (!string.IsNullOrEmpty(chatId))
                return chatId;

            // Fall back to all broadcasts (upcoming, testing, etc. also have liveChatIds)
            _logger.LogInformation("🔍 No active broadcast found, checking all broadcasts...");
            chatId = await QueryBroadcastsForChatIdAsync(null, cancellationToken, refreshBudget);
            if (!string.IsNullOrEmpty(chatId))
                return chatId;

            _logger.LogDebug("No YouTube live broadcasts with liveChatId found");
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("YouTube broadcast discovery cancelled");
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error finding active YouTube live broadcast");
            return null;
        }
    }

    /// <summary>
    /// Queries YouTube liveBroadcasts API for a liveChatId.
    /// On 401/403 the token is refreshed and the query retried exactly once
    /// (#95): a persistently rejected token fails cleanly instead of the
    /// unbounded refresh-retry recursion this method used to perform.
    /// When <paramref name="refreshBudget"/> is supplied (#170) that single
    /// successful refresh is shared across both queries of a discovery
    /// round: the fallback query still runs with the possibly-refreshed
    /// token but does not refresh again after a success. A failed refresh
    /// does not claim the budget (#243), so the fallback query may still
    /// make its own reactive attempt on a transient failure.
    /// </summary>
    /// <param name="broadcastStatus">Status filter (active, upcoming, completed) or null for all broadcasts.</param>
    /// <param name="refreshBudget">Shared per-round refresh budget, or null for a standalone query (own single-refresh bound).</param>
    private async Task<string?> QueryBroadcastsForChatIdAsync(string? broadcastStatus, CancellationToken cancellationToken = default, BroadcastDiscoveryRefreshBudget? refreshBudget = null)
    {
        try
        {
            // Bounded retry (#95): initial attempt + at most one retry after
            // a successful token refresh, mirroring SendMessageAsync and
            // SendYouTubeApiAsync.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var url = broadcastStatus != null
                    ? $"{YouTubeApiBase}/liveBroadcasts?part=snippet&broadcastStatus={broadcastStatus}&mine=true"
                    : $"{YouTubeApiBase}/liveBroadcasts?part=snippet&mine=true";

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);

                using var response = await _httpClient.SendAsync(request, cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                    _logger.LogWarning("⚠️ Failed to check live broadcasts (status={Status}): {HttpStatus} - {Error}",
                        broadcastStatus ?? "all", response.StatusCode, errorBody);

                    var authRejected = response.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
                                       response.StatusCode == System.Net.HttpStatusCode.Forbidden;
                    if (authRejected && attempt == 0 &&
                        (refreshBudget == null || !refreshBudget.RefreshSucceeded))
                    {
                        // Claim the shared per-round budget only when the
                        // refresh actually succeeded (#243): a successful
                        // refresh means the fallback query in this round
                        // must not spend a second refresh on a persistently
                        // rejected token (#170), while a failed refresh
                        // leaves the fallback its own reactive attempt.
                        if (await RefreshTokenAsync(cancellationToken))
                        {
                            if (refreshBudget != null)
                                refreshBudget.RefreshSucceeded = true;

                            continue; // single retry with the refreshed token
                        }
                    }

                    if (authRejected)
                    {
                        _logger.LogWarning(
                            "⚠️ YouTube still rejects the token after one refresh (status={Status}): {HttpStatus}; giving up broadcast discovery for now (#95/#170).",
                            broadcastStatus ?? "all", response.StatusCode);
                    }

                    return null;
                }

                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (root.TryGetProperty("items", out var items))
                {
                    foreach (var item in items.EnumerateArray())
                    {
                        if (item.TryGetProperty("snippet", out var snippet) &&
                            snippet.TryGetProperty("liveChatId", out var chatIdProp))
                        {
                            var chatId = chatIdProp.GetString();
                            if (!string.IsNullOrEmpty(chatId))
                            {
                                _logger.LogInformation("🔴 Found broadcast (status={Status}) with liveChatId: {ChatId}",
                                    broadcastStatus ?? "all", chatId);
                                return chatId;
                            }
                        }
                    }
                }

                return null;
            }

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("YouTube broadcast query cancelled (status={Status})", broadcastStatus ?? "all");
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error querying broadcasts (status={Status})", broadcastStatus ?? "all");
            return null;
        }
    }

    #endregion

    #region Token Refresh

    /// <returns>
    /// True only when a refresh was attempted (token expiring soon) and
    /// actually succeeded (#243). False when no refresh was needed or the
    /// refresh failed — a failed proactive refresh must not claim the
    /// discovery round's refresh budget and block the reactive retry.
    /// </returns>
    private async Task<bool> EnsureTokenFreshAsync(CancellationToken cancellationToken = default)
    {
        if (_platform?.TokenExpiresAt.HasValue == true &&
            _platform.TokenExpiresAt.Value <= DateTime.UtcNow.AddMinutes(5))
        {
            _logger.LogInformation("🔄 YouTube access token expiring soon, refreshing...");
            return await RefreshTokenAsync(cancellationToken);
        }

        return false;
    }

    private async Task<bool> RefreshTokenAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrEmpty(_refreshToken) || _platform == null)
            {
                _logger.LogWarning("⚠️ Missing refresh token or platform for YouTube token refresh");
                return false;
            }

            var clientId = _platform.ClientId;
            var clientSecret = _platform.ClientSecret;

            if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret))
            {
                _logger.LogWarning("⚠️ Missing client ID or secret for YouTube token refresh");
                return false;
            }

            var formContent = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
                ["refresh_token"] = _refreshToken,
                ["grant_type"] = "refresh_token"
            });

            var response = await _httpClient.PostAsync(TokenEndpoint, formContent, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("❌ YouTube token refresh failed: {Status} - {Body}",
                    response.StatusCode, responseBody);
                RequiresReauth = true;
                ReauthReason = responseBody.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase)
                    ? "invalid_grant"
                    : response.StatusCode.ToString();
                await SetLiveChatStateAsync("ReauthRequired",
                    "YouTube needs re-authorization — run Home → Connections → YouTube to sign in again.");
                return false;
            }

            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;

            if (root.TryGetProperty("access_token", out var tokenProp))
            {
                _accessToken = tokenProp.GetString();
                RequiresReauth = false;
                ReauthReason = null;

                // Update platform in database
                _platform.AccessToken = _accessToken;

                if (root.TryGetProperty("expires_in", out var expProp))
                {
                    var expiresIn = expProp.GetInt32();
                    _platform.TokenExpiresAt = DateTime.UtcNow.AddSeconds(expiresIn);
                }

                // Google may issue a new refresh token (rare but possible)
                if (root.TryGetProperty("refresh_token", out var newRefreshProp))
                {
                    var newRefresh = newRefreshProp.GetString();
                    if (!string.IsNullOrEmpty(newRefresh))
                    {
                        _refreshToken = newRefresh;
                        _platform.RefreshToken = newRefresh;
                    }
                }

                _platform.UpdatedAt = DateTime.UtcNow;
                await _dataService.SavePlatformAsync(_platform);

                _logger.LogInformation("✅ YouTube access token refreshed successfully. Expires: {ExpiresAt}",
                    _platform.TokenExpiresAt);
                return true;
            }

            _logger.LogError("❌ YouTube token refresh response missing access_token");
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("YouTube token refresh cancelled");
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "❌ Exception during YouTube token refresh");
            return false;
        }
    }

    #endregion

    public void Dispose()
    {
        if (_disposed) return;

        _isConnected = false;
        _pollCts?.Cancel();

        try
        {
            _pollTask?.Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Ignore
        }

        _pollCts?.Dispose();

        // Stop the chat-store consumer (#63): complete the queue and cancel
        // the loop WITHOUT waiting for it (no shutdown hang, even if a
        // store write is stuck); the discarded consumer task observes the
        // cancellation and ends on its own. Any still-queued writes are
        // dropped.
        try
        {
            _storeQueue.Writer.TryComplete();
            _storeShutdownCts.Cancel();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error stopping YouTube chat-store consumer");
        }

        // Dispose the shutdown CTS (#115): cancel-only leaked it. Disposing
        // while ReadAllAsync is still registered on its token could surface
        // ObjectDisposedException in the consumer loop, so when a consumer
        // is running, dispose on its completion instead — still without
        // waiting for it (a stuck store write must not hang shutdown; its
        // CTS is then freed the moment the write unwinds). With no consumer
        // task (no store attached) dispose right away. This sits outside
        // the try/catch above so a failed TryComplete/Cancel cannot skip it.
        if (_storeConsumerTask is null || _storeConsumerTask.IsCompleted)
        {
            _storeShutdownCts.Dispose();
        }
        else
        {
            _ = _storeConsumerTask.ContinueWith(
                _ => _storeShutdownCts.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        _httpClient.Dispose();
        _disposed = true;

        _logger.LogInformation("🧹 YouTubeChatService disposed");
    }
}
