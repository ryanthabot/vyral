using Microsoft.Extensions.Logging;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using VyralBot.Core.Models;
using VyralBot.Core.Services.Chat;
using VyralBot.Core.Services.Commands;
using VyralBot.Core.Services.EventBus;
using VyralBot.Data;
using VyralBot.Data.Entities;
using VyralBot.Integrations.Twitch.Events;

namespace VyralBot.Integrations.Twitch;

/// <summary>
/// Twitch IRC client service using lightweight IRC implementation.
/// </summary>
public class TwitchService : ITwitchService, ITwitchChatModeApplier, IDisposable
{
    private readonly ILogger<TwitchService> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IEventBus _eventBus;
    private readonly TwitchOAuthService _oAuthService;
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

    private readonly IDataService? _dataService;
    private readonly ITwitchEventSubService? _eventSubService;
    private LightweightTwitchIrc? _client;
    private string? _channel;
    private string? _botUsername;
    private string? _accessToken;
    private string? _refreshToken;
    private bool _disposed;
    private bool _intentionalDisconnect;
    private CancellationTokenSource? _reconnectCts;

    // Single-flight guard (#107): 0 = no reconnect/refresh loop active,
    // 1 = one loop (ReconnectAsync or RefreshAndReconnectAsync) is running.
    // Acquired via Interlocked.CompareExchange in TryBeginReconnectLoop and
    // cleared in EndReconnectLoop (the loop wrapper's finally) so repeated
    // disconnect/auth-failure signals cannot stack concurrent loops that
    // dispose and replace each other's _client.
    private int _reconnectLoopRunning;
    private Platform? _platform;

    public bool IsConnected => _client?.IsConnected ?? false;
    public string? Channel => _channel;
    public string? BotUsername => _botUsername;

    public TwitchService(
        ILogger<TwitchService> logger,
        ILoggerFactory loggerFactory,
        IEventBus eventBus,
        TwitchOAuthService oAuthService,
        IChatMessageStore? chatMessageStore = null,
        IDataService? dataService = null,
        ITwitchEventSubService? eventSubService = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        _eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
        _oAuthService = oAuthService ?? throw new ArgumentNullException(nameof(oAuthService));
        _chatMessageStore = chatMessageStore;
        _dataService = dataService;
        _eventSubService = eventSubService;

        // Single chat-store consumer (#54): started only when a store is
        // present; it is the ONLY task that ever calls the store.
        if (_chatMessageStore != null)
        {
            _storeConsumerTask = Task.Run(StoreWritesLoopAsync);
        }
    }

    /// <summary>
    /// Connects to Twitch IRC chat.
    /// </summary>
    public async Task ConnectAsync(string username, string accessToken, string channel)
    {
        await ConnectAsync(username, accessToken, null, channel);
    }

    /// <summary>
    /// Connects to Twitch IRC chat with optional refresh token.
    /// </summary>
    public async Task ConnectAsync(string username, string accessToken, string? refreshToken, string channel)
    {
        if (string.IsNullOrEmpty(username)) throw new ArgumentNullException(nameof(username));
        if (string.IsNullOrEmpty(accessToken)) throw new ArgumentNullException(nameof(accessToken));
        if (string.IsNullOrEmpty(channel)) throw new ArgumentNullException(nameof(channel));

        // Early-return when already connected to the same channel so repeated
        // ConnectAsync calls can't spawn duplicate IRC clients (duplicated messages).
        var normalizedChannel = channel.TrimStart('#').ToLowerInvariant();
        if (IsConnected && !string.IsNullOrEmpty(_channel) &&
            string.Equals(_channel.TrimStart('#').ToLowerInvariant(), normalizedChannel, StringComparison.Ordinal))
        {
            _logger.LogWarning("Already connected to Twitch IRC #{Channel} - skipping duplicate connect", channel);
            return;
        }

        _logger.LogInformation("Connecting to Twitch as {Username} in #{Channel}", username, channel);

        // Load platform settings for filter checks
        if (_dataService != null)
        {
            try
            {
                _platform = await _dataService.GetPlatformByNameAsync("Twitch");
                _logger.LogInformation("Loaded Twitch platform settings: TwitchChatEnabled={Enabled}", _platform?.TwitchChatEnabled);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load Twitch platform settings");
            }
        }

        // Store credentials for reconnection
        _botUsername = username;
        _accessToken = accessToken;
        _refreshToken = refreshToken;
        _channel = channel;
        _intentionalDisconnect = false;

        // Tear down any previous IRC client before creating a new one so we never
        // leak a connected socket (the old client's events kept firing duplicated
        // messages alongside the new one).
        if (_client != null)
        {
            _logger.LogInformation("Disconnecting previous Twitch IRC client before reconnecting");
            _intentionalDisconnect = true; // prevent the old client's OnDisconnected from triggering auto-reconnect
            _client.Connected -= OnConnected;
            _client.MessageReceived -= OnMessageReceived;
            _client.Disconnected -= OnDisconnected;
            _client.AuthenticationFailed -= OnAuthenticationFailed;
            try
            {
                _client.Disconnect();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error disconnecting previous Twitch IRC client");
            }
            _client.Dispose();
            _client = null;
            _intentionalDisconnect = false;
        }

        // Create lightweight IRC client
        var ircLogger = _loggerFactory.CreateLogger<LightweightTwitchIrc>();
        _client = new LightweightTwitchIrc(ircLogger);

        // Wire up events
        _client.Connected += OnConnected;
        _client.MessageReceived += OnMessageReceived;
        _client.Disconnected += OnDisconnected;
        _client.AuthenticationFailed += OnAuthenticationFailed;

        // Connect (non-blocking)
        await _client.ConnectAsync(username, accessToken, channel);

        _logger.LogInformation("Successfully connected to Twitch IRC #{Channel}", channel);

        // Connect EventSub WebSocket if available
        if (_eventSubService != null && _dataService != null)
        {
            try
            {
                var twitchPlatform = await _dataService.GetPlatformByNameAsync("Twitch");
                if (twitchPlatform != null && !string.IsNullOrEmpty(twitchPlatform.UserId) && !string.IsNullOrEmpty(twitchPlatform.ClientId))
                {
                    _logger.LogInformation("Connecting Twitch EventSub for user {UserId}", twitchPlatform.UserId);
                    await _eventSubService.ConnectAsync(twitchPlatform.ClientId, accessToken, twitchPlatform.UserId);
                    _logger.LogInformation("Twitch EventSub connected successfully");
                }
                else
                {
                    _logger.LogWarning("Cannot connect EventSub - missing UserId or ClientId in Platform settings");
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to connect Twitch EventSub - events will not be available");
            }
        }
    }

    /// <summary>
    /// Disconnects from Twitch chat.
    /// </summary>
    public async Task DisconnectAsync()
    {
        _intentionalDisconnect = true;
        CancelReconnectLoop();

        if (_eventSubService != null)
        {
            try
            {
                await _eventSubService.DisconnectAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error disconnecting EventSub");
            }
        }

        if (_client != null)
        {
            _logger.LogInformation("Disconnecting from Twitch");
            _client.Disconnect();
        }
    }

    /// <summary>
    /// Sends a chat message. Throws <see cref="InvalidOperationException"/>
    /// when not connected or when the IRC send fails (#458): the entry check
    /// alone cannot cover a socket that dies between it and the send, so the
    /// failure from <see cref="LightweightTwitchIrc.SendMessageAsync"/>
    /// propagates to the caller instead of being swallowed.
    /// </summary>
    public async Task SendMessageAsync(string message)
    {
        if (!IsConnected)
        {
            throw new InvalidOperationException("Not connected to Twitch");
        }

        if (string.IsNullOrEmpty(_channel))
        {
            throw new InvalidOperationException("No channel connected");
        }

        _logger.LogDebug("Sending message to #{Channel}: {Message}", _channel, message);
        await _client!.SendMessageAsync(message);
    }

    #region Stream Management (Helix API)

    private const string HelixApiBase = "https://api.twitch.tv/helix";

    /// <summary>
    /// Single shared HTTP client (app rule: no per-call HttpClient instances —
    /// they exhaust sockets). Auth headers go on each request message because
    /// DefaultRequestHeaders on a shared instance would stack values across calls.
    /// </summary>
    private static readonly HttpClient s_httpClient = new();

    /// <summary>Raw Helix API response; Success is true for 2xx status codes.</summary>
    private sealed record HelixResponse(bool Success, System.Net.HttpStatusCode StatusCode, string Body);

    /// <summary>
    /// Sends an authenticated Helix request with Bearer + Client-Id headers.
    /// On 401 the stored access token is refreshed once (when a refresh token
    /// exists) and the request is retried. Never throws for HTTP failures —
    /// callers inspect <see cref="HelixResponse"/>.
    /// </summary>
    private async Task<HelixResponse> SendHelixAsync(HttpMethod method, string pathWithQuery, string? jsonBody, bool allowTokenRefresh = true)
    {
        if (string.IsNullOrEmpty(_accessToken))
        {
            return new HelixResponse(false, System.Net.HttpStatusCode.Unauthorized, "Not connected to Twitch");
        }

        var platform = await GetTwitchPlatformAsync();
        var clientId = !string.IsNullOrEmpty(platform?.ClientId) ? platform.ClientId : _oAuthService.ClientId;
        if (string.IsNullOrEmpty(clientId))
        {
            _logger.LogWarning("Twitch Helix call skipped - no Client-Id configured");
            return new HelixResponse(false, System.Net.HttpStatusCode.BadRequest,
                "Twitch client credentials are missing - re-complete the Twitch setup in Platforms.");
        }

        try
        {
            using var request = new HttpRequestMessage(method, $"{HelixApiBase}/{pathWithQuery.TrimStart('/')}");
            request.Headers.Add("Authorization", $"Bearer {_accessToken}");
            request.Headers.Add("Client-Id", clientId);
            if (jsonBody != null)
            {
                request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            }

            using var response = await s_httpClient.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            if (response.IsSuccessStatusCode)
            {
                return new HelixResponse(true, response.StatusCode, body);
            }

            // 401 → the stored access token likely expired; refresh once and retry.
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized && allowTokenRefresh && await TryRefreshAccessTokenAsync())
            {
                return await SendHelixAsync(method, pathWithQuery, jsonBody, allowTokenRefresh: false);
            }

            _logger.LogWarning("Twitch Helix {Method} {Path} failed: {Status} - {Body}",
                method.Method, pathWithQuery, response.StatusCode, body);
            return new HelixResponse(false, response.StatusCode, body);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Twitch Helix {Method} {Path} threw", method.Method, pathWithQuery);
            return new HelixResponse(false, System.Net.HttpStatusCode.InternalServerError, ex.Message);
        }
    }

    /// <summary>
    /// Refreshes the stored Twitch access token (used on Helix 401 responses).
    /// Returns true when new tokens are available for a retry.
    /// </summary>
    private async Task<bool> TryRefreshAccessTokenAsync()
    {
        if (string.IsNullOrEmpty(_refreshToken))
        {
            _logger.LogWarning("Cannot refresh Twitch token - no refresh token available");
            return false;
        }

        try
        {
            try
            {
                await _oAuthService.LoadCredentialsAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load Twitch client credentials before refresh; proceeding anyway");
            }

            var result = await _oAuthService.RefreshAccessTokenAsync(_refreshToken);
            if (!result.HasValue)
            {
                _logger.LogError("Failed to refresh Twitch access token");
                return false;
            }

            _accessToken = result.Value.AccessToken;
            _refreshToken = result.Value.RefreshToken;

            try
            {
                if (!string.IsNullOrEmpty(_botUsername))
                {
                    await _oAuthService.SaveTokensAsync(_botUsername, _accessToken, _refreshToken);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to persist refreshed Twitch tokens");
            }

            _logger.LogInformation("Refreshed Twitch access token for Helix API calls");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error refreshing Twitch access token");
            return false;
        }
    }

    /// <summary>Loads the Twitch Platform row (UserId / ClientId live here).</summary>
    private async Task<Platform?> GetTwitchPlatformAsync()
    {
        if (_dataService == null)
        {
            return null;
        }

        try
        {
            return await _dataService.GetPlatformByNameAsync("Twitch");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load the Twitch platform row");
            return null;
        }
    }

    /// <summary>
    /// Resolves the broadcaster user id used for Helix stream-management calls:
    /// the Platform row's UserId when present, otherwise the token's own user
    /// via GET /helix/users.
    /// </summary>
    private async Task<string?> ResolveBroadcasterIdAsync()
    {
        var platform = await GetTwitchPlatformAsync();
        if (!string.IsNullOrEmpty(platform?.UserId))
        {
            return platform.UserId;
        }

        var response = await SendHelixAsync(HttpMethod.Get, "users", null);
        if (!response.Success)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(response.Body);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.GetArrayLength() > 0 &&
                data[0].TryGetProperty("id", out var id))
            {
                return id.GetString();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse the Twitch user lookup response");
        }

        return null;
    }

    /// <summary>Resolves a category name to its game id via GET /helix/search/categories.</summary>
    private async Task<string?> ResolveCategoryIdAsync(string categoryName)
    {
        var response = await SendHelixAsync(HttpMethod.Get,
            $"search/categories?query={Uri.EscapeDataString(categoryName)}&first=1", null);
        if (!response.Success)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(response.Body);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.GetArrayLength() > 0 &&
                data[0].TryGetProperty("id", out var id))
            {
                return id.GetString();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse the Twitch category search response");
        }

        return null;
    }

    /// <summary>Resolves a login name to its Twitch user id via GET /helix/users?login=….</summary>
    private async Task<string?> ResolveUserIdByLoginAsync(string login)
    {
        var lookup = await SendHelixAsync(HttpMethod.Get,
            $"users?login={Uri.EscapeDataString(login.Trim().TrimStart('@'))}", null);
        if (!lookup.Success)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(lookup.Body);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.GetArrayLength() > 0 &&
                data[0].TryGetProperty("id", out var id))
            {
                return id.GetString();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse the Twitch user lookup response");
        }

        return null;
    }

    /// <summary>Extracts Twitch's human-readable error message from a Helix error body.</summary>
    private static string? TryExtractTwitchErrorMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
            {
                var text = message.GetString();
                return string.IsNullOrWhiteSpace(text) ? null : text;
            }
        }
        catch
        {
            // Not JSON (e.g. empty body on 204) - fall through.
        }

        return null;
    }

    /// <summary>Maps a failed Helix response to a user-presentable message.</summary>
    private static string MapHelixFailure(HelixResponse response)
    {
        return response.StatusCode switch
        {
            System.Net.HttpStatusCode.Unauthorized =>
                "Twitch rejected this action (401). Re-complete the Twitch setup in Platforms to grant the new moderation permissions.",
            System.Net.HttpStatusCode.Forbidden =>
                "Twitch rejected this action (403). Re-complete the Twitch setup in Platforms to grant the new moderation permissions.",
            _ => TryExtractTwitchErrorMessage(response.Body) is { } detail
                ? $"Twitch rejected this action: {detail}"
                : $"Twitch rejected this action ({(int)response.StatusCode})."
        };
    }

    /// <inheritdoc />
    public async Task<TwitchActionResponse> EditChannelInfoAsync(string? title, string? category)
    {
        var hasTitle = !string.IsNullOrWhiteSpace(title);
        var hasCategory = !string.IsNullOrWhiteSpace(category);
        if (!hasTitle && !hasCategory)
        {
            return new TwitchActionResponse(false, "Nothing to update - enter a title or category first.");
        }

        var broadcasterId = await ResolveBroadcasterIdAsync();
        if (string.IsNullOrEmpty(broadcasterId))
        {
            return new TwitchActionResponse(false,
                "Could not resolve the Twitch broadcaster id - re-complete the Twitch setup in Platforms.");
        }

        var body = new Dictionary<string, object>();
        if (hasTitle)
        {
            body["title"] = title!.Trim();
        }

        if (hasCategory)
        {
            var gameId = await ResolveCategoryIdAsync(category!.Trim());
            if (string.IsNullOrEmpty(gameId))
            {
                return new TwitchActionResponse(false, $"Category \"{category.Trim()}\" was not found on Twitch.");
            }

            body["game_id"] = gameId;
        }

        var response = await SendHelixAsync(HttpMethod.Patch,
            $"channels?broadcaster_id={broadcasterId}", JsonSerializer.Serialize(body));
        if (!response.Success)
        {
            return new TwitchActionResponse(false, MapHelixFailure(response));
        }

        _logger.LogInformation("Updated Twitch channel info (title set: {TitleSet}, category set: {CategorySet})",
            hasTitle, hasCategory);
        return new TwitchActionResponse(true,
            hasTitle && hasCategory
                ? $"Channel updated - title \"{title!.Trim()}\", category \"{category!.Trim()}\"."
                : hasTitle
                    ? $"Channel title updated to \"{title!.Trim()}\"."
                    : $"Channel category updated to \"{category!.Trim()}\".");
    }

    /// <inheritdoc />
    public async Task<TwitchActionResponse> CreateStreamMarkerAsync(string? description)
    {
        var broadcasterId = await ResolveBroadcasterIdAsync();
        if (string.IsNullOrEmpty(broadcasterId))
        {
            return new TwitchActionResponse(false,
                "Could not resolve the Twitch broadcaster id - re-complete the Twitch setup in Platforms.");
        }

        var payload = new Dictionary<string, object> { ["user_id"] = broadcasterId };
        if (!string.IsNullOrWhiteSpace(description))
        {
            payload["description"] = description.Trim();
        }

        var response = await SendHelixAsync(HttpMethod.Post, "streams/markers", JsonSerializer.Serialize(payload));
        if (!response.Success)
        {
            var detail = TryExtractTwitchErrorMessage(response.Body) ?? string.Empty;
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound ||
                detail.Contains("no active", StringComparison.OrdinalIgnoreCase) ||
                detail.Contains("not live", StringComparison.OrdinalIgnoreCase))
            {
                return new TwitchActionResponse(false, "Cannot create a marker - the channel is not currently live.");
            }

            return new TwitchActionResponse(false, MapHelixFailure(response));
        }

        return string.IsNullOrWhiteSpace(description)
            ? new TwitchActionResponse(true, "Stream marker created.")
            : new TwitchActionResponse(true, $"Stream marker \"{description.Trim()}\" created.");
    }

    /// <inheritdoc />
    public async Task<TwitchActionResponse> CreateClipAsync()
    {
        var broadcasterId = await ResolveBroadcasterIdAsync();
        if (string.IsNullOrEmpty(broadcasterId))
        {
            return new TwitchActionResponse(false,
                "Could not resolve the Twitch broadcaster id - re-complete the Twitch setup in Platforms.");
        }

        var response = await SendHelixAsync(HttpMethod.Post,
            $"clips?broadcaster_id={broadcasterId}&has_delayed=false", null);
        if (!response.Success)
        {
            return new TwitchActionResponse(false, MapHelixFailure(response));
        }

        try
        {
            using var doc = JsonDocument.Parse(response.Body);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.GetArrayLength() > 0)
            {
                var clip = data[0];
                var url = clip.TryGetProperty("edit_url", out var editUrl) ? editUrl.GetString() : null;
                if (string.IsNullOrEmpty(url) && clip.TryGetProperty("url", out var urlProp))
                {
                    url = urlProp.GetString();
                }

                if (!string.IsNullOrEmpty(url))
                {
                    return new TwitchActionResponse(true, $"Clip created: {url}");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse the Twitch clip creation response");
        }

        return new TwitchActionResponse(true, "Clip created.");
    }

    /// <inheritdoc />
    public async Task<TwitchActionResponse> RaidChannelAsync(string targetChannel)
    {
        if (string.IsNullOrWhiteSpace(targetChannel))
        {
            return new TwitchActionResponse(false, "Enter a channel name to raid.");
        }

        var target = targetChannel.Trim().TrimStart('#');

        var broadcasterId = await ResolveBroadcasterIdAsync();
        if (string.IsNullOrEmpty(broadcasterId))
        {
            return new TwitchActionResponse(false,
                "Could not resolve the Twitch broadcaster id - re-complete the Twitch setup in Platforms.");
        }

        var lookup = await SendHelixAsync(HttpMethod.Get, $"users?login={Uri.EscapeDataString(target)}", null);
        string? targetId = null;
        if (lookup.Success)
        {
            try
            {
                using var doc = JsonDocument.Parse(lookup.Body);
                if (doc.RootElement.TryGetProperty("data", out var data) && data.GetArrayLength() > 0 &&
                    data[0].TryGetProperty("id", out var id))
                {
                    targetId = id.GetString();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to parse the Twitch raid target lookup response");
            }
        }

        if (string.IsNullOrEmpty(targetId))
        {
            return new TwitchActionResponse(false, $"Twitch channel \"{target}\" was not found.");
        }

        var raid = await SendHelixAsync(HttpMethod.Post,
            $"raids?from_broadcaster_id={broadcasterId}&to_broadcaster_id={targetId}", null);
        if (!raid.Success)
        {
            return new TwitchActionResponse(false, MapHelixFailure(raid));
        }

        _logger.LogInformation("Started Twitch raid to {Target}", target);
        return new TwitchActionResponse(true, $"Raid started - heading over to {target}!");
    }

    /// <inheritdoc />
    public async Task<TwitchActionResponse> StopRaidAsync()
    {
        var broadcasterId = await ResolveBroadcasterIdAsync();
        if (string.IsNullOrEmpty(broadcasterId))
        {
            return new TwitchActionResponse(false,
                "Could not resolve the Twitch broadcaster id - re-complete the Twitch setup in Platforms.");
        }

        var response = await SendHelixAsync(HttpMethod.Delete, $"raids?from_broadcaster_id={broadcasterId}", null);
        if (!response.Success)
        {
            return new TwitchActionResponse(false, MapHelixFailure(response));
        }

        return new TwitchActionResponse(true, "Outgoing raid cancelled.");
    }

    /// <inheritdoc />
    public async Task<TwitchActionResponse> ClearChatAsync()
    {
        var broadcasterId = await ResolveBroadcasterIdAsync();
        if (string.IsNullOrEmpty(broadcasterId))
        {
            return new TwitchActionResponse(false,
                "Could not resolve the Twitch broadcaster id - re-complete the Twitch setup in Platforms.");
        }

        var response = await SendHelixAsync(HttpMethod.Delete,
            $"moderation/chat?broadcaster_id={broadcasterId}&moderator_id={broadcasterId}", null);
        if (!response.Success)
        {
            return new TwitchActionResponse(false, MapHelixFailure(response));
        }

        return new TwitchActionResponse(true, "Twitch chat cleared.");
    }

    /// <summary>
    /// Shared POST /helix/moderation/bans path for ban + timeout (timeout =
    /// same endpoint with a duration in seconds). Best-effort: returns false
    /// with an info log on any failure so auto-mod callers can degrade.
    /// </summary>
    private async Task<bool> BanOrTimeoutUserAsync(string username, string? reason, int? durationSeconds)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            _logger.LogInformation("Twitch ban/timeout skipped - no username provided");
            return false;
        }

        try
        {
            var broadcasterId = await ResolveBroadcasterIdAsync();
            if (string.IsNullOrEmpty(broadcasterId))
            {
                _logger.LogInformation("Twitch ban/timeout for {Username} skipped - could not resolve the broadcaster id",
                    username);
                return false;
            }

            var target = username.Trim().TrimStart('@');
            var targetId = await ResolveUserIdByLoginAsync(target);
            if (string.IsNullOrEmpty(targetId))
            {
                _logger.LogInformation("Twitch ban/timeout skipped - could not resolve user id for {Username}", target);
                return false;
            }

            var payload = new Dictionary<string, object>
            {
                ["user_id"] = targetId,
                ["reason"] = string.IsNullOrWhiteSpace(reason) ? string.Empty : reason.Trim()
            };
            if (durationSeconds.HasValue)
            {
                payload["duration"] = durationSeconds.Value;
            }

            var response = await SendHelixAsync(HttpMethod.Post,
                $"moderation/bans?broadcaster_id={broadcasterId}&moderator_id={broadcasterId}",
                JsonSerializer.Serialize(payload));
            if (!response.Success)
            {
                _logger.LogInformation("Twitch {Action} for {Username} not applied: {Failure}",
                    durationSeconds is null ? "ban" : "timeout", target, MapHelixFailure(response));
                return false;
            }

            _logger.LogInformation("Twitch {Action} applied to {Username}",
                durationSeconds is null ? "ban" : $"timeout ({durationSeconds}s)", target);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Twitch ban/timeout for {Username} failed", username);
            return false;
        }
    }

    /// <inheritdoc />
    public Task<bool> TimeoutUserAsync(string username, TimeSpan duration, string reason)
    {
        // Helix timeouts accept 1 second to 14 days; clamp before the shared call.
        var seconds = Math.Clamp((int)Math.Round(duration.TotalSeconds), 1, 1209600);
        return BanOrTimeoutUserAsync(username, reason, seconds);
    }

    /// <inheritdoc />
    public Task<bool> BanUserAsync(string username, string reason)
        => BanOrTimeoutUserAsync(username, reason, null);

    /// <inheritdoc />
    public async Task<bool> DeleteMessageAsync(string messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            _logger.LogInformation("Twitch message delete skipped - no message id provided");
            return false;
        }

        try
        {
            var broadcasterId = await ResolveBroadcasterIdAsync();
            if (string.IsNullOrEmpty(broadcasterId))
            {
                _logger.LogInformation("Twitch message delete skipped - could not resolve the broadcaster id");
                return false;
            }

            var response = await SendHelixAsync(HttpMethod.Delete,
                $"moderation/chat?broadcaster_id={broadcasterId}&moderator_id={broadcasterId}" +
                $"&message_id={Uri.EscapeDataString(messageId.Trim())}", null);
            if (!response.Success)
            {
                _logger.LogInformation("Twitch message delete not applied: {Failure}", MapHelixFailure(response));
                return false;
            }

            _logger.LogInformation("Deleted a Twitch chat message by id");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Twitch message delete failed");
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<TwitchActionResponse> SetChatModeAsync(bool? emoteOnly, bool? followerOnly)
    {
        if (emoteOnly is null && followerOnly is null)
        {
            return new TwitchActionResponse(false, "Nothing to change - pick a chat mode to toggle.");
        }

        var broadcasterId = await ResolveBroadcasterIdAsync();
        if (string.IsNullOrEmpty(broadcasterId))
        {
            return new TwitchActionResponse(false,
                "Could not resolve the Twitch broadcaster id - re-complete the Twitch setup in Platforms.");
        }

        var body = new Dictionary<string, object>();
        if (emoteOnly.HasValue)
        {
            body["emote_mode"] = emoteOnly.Value;
        }

        if (followerOnly.HasValue)
        {
            body["follower_mode"] = followerOnly.Value;
        }

        var response = await SendHelixAsync(HttpMethod.Put,
            $"chat/settings?broadcaster_id={broadcasterId}&moderator_id={broadcasterId}",
            JsonSerializer.Serialize(body));
        if (!response.Success)
        {
            return new TwitchActionResponse(false, MapHelixFailure(response));
        }

        var parts = new List<string>();
        if (emoteOnly.HasValue)
        {
            parts.Add($"emote-only {(emoteOnly.Value ? "on" : "off")}");
        }

        if (followerOnly.HasValue)
        {
            parts.Add($"follower-only {(followerOnly.Value ? "on" : "off")}");
        }

        return new TwitchActionResponse(true, $"Twitch chat updated - {string.Join(", ", parts)}.");
    }

    /// <inheritdoc />
    public async Task<TwitchActionResponse> SetShieldModeAsync(bool enabled)
    {
        var broadcasterId = await ResolveBroadcasterIdAsync();
        if (string.IsNullOrEmpty(broadcasterId))
        {
            return new TwitchActionResponse(false,
                "Could not resolve the Twitch broadcaster id - re-complete the Twitch setup in Platforms.");
        }

        var response = await SendHelixAsync(HttpMethod.Put,
            $"moderation/shield_mode?broadcaster_id={broadcasterId}&moderator_id={broadcasterId}",
            JsonSerializer.Serialize(new { is_enabled = enabled }));
        if (!response.Success)
        {
            return new TwitchActionResponse(false, MapHelixFailure(response));
        }

        return enabled
            ? new TwitchActionResponse(true, "Shield Mode enabled - suspect users are monitored and timed out.")
            : new TwitchActionResponse(true, "Shield Mode disabled.");
    }

    /// <inheritdoc />
    public async Task<TwitchChatModeState?> GetChatModeStateAsync()
    {
        try
        {
            var broadcasterId = await ResolveBroadcasterIdAsync();
            if (string.IsNullOrEmpty(broadcasterId))
            {
                return null;
            }

            var settings = await SendHelixAsync(HttpMethod.Get,
                $"chat/settings?broadcaster_id={broadcasterId}&moderator_id={broadcasterId}", null);
            var shield = await SendHelixAsync(HttpMethod.Get,
                $"moderation/shield_mode?broadcaster_id={broadcasterId}&moderator_id={broadcasterId}", null);
            if (!settings.Success || !shield.Success)
            {
                return null;
            }

            using var settingsDoc = JsonDocument.Parse(settings.Body);
            using var shieldDoc = JsonDocument.Parse(shield.Body);

            if (!settingsDoc.RootElement.TryGetProperty("data", out var settingsData) || settingsData.GetArrayLength() == 0 ||
                !shieldDoc.RootElement.TryGetProperty("data", out var shieldData) || shieldData.GetArrayLength() == 0)
            {
                return null;
            }

            var settings0 = settingsData[0];
            var shield0 = shieldData[0];
            return new TwitchChatModeState(
                settings0.TryGetProperty("emote_mode", out var emote) && emote.GetBoolean(),
                settings0.TryGetProperty("follower_mode", out var follower) && follower.GetBoolean(),
                shield0.TryGetProperty("is_enabled", out var shieldEnabled) && shieldEnabled.GetBoolean());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to read the Twitch chat mode state");
            return null;
        }
    }

    // ── ITwitchChatModeApplier (Core seam for the !emoteonly/!subonly/
    // !followers/!slow command family) ──────────────────────────────────
    // Same PUT /helix/chat/settings as SetChatModeAsync above, one mode at a
    // time, bool-returning for engine callers (never throws; info-level logs).
    // This is the member that adds subscriber-only + slow + follower-age
    // coverage the two-flag UI quick action cannot express.

    /// <inheritdoc />
    public async Task<bool> ApplyChatModeAsync(TwitchChatMode mode, bool enabled, int? duration = null)
    {
        try
        {
            var body = new Dictionary<string, object>();
            switch (mode)
            {
                case TwitchChatMode.EmoteOnly:
                    body["emote_mode"] = enabled;
                    break;
                case TwitchChatMode.SubscriberOnly:
                    body["subscriber_mode"] = enabled;
                    break;
                case TwitchChatMode.FollowerOnly:
                    body["follower_mode"] = enabled;
                    // follower_mode_duration only applies while enabling; a
                    // null/0 duration means "any follower" and is omitted.
                    if (enabled && duration.HasValue && duration.Value > 0)
                    {
                        body["follower_mode_duration"] = Math.Min(duration.Value, 129600);
                    }
                    break;
                case TwitchChatMode.Slow:
                    body["slow_mode"] = enabled;
                    if (enabled)
                    {
                        // Helix bounds: 3–120 seconds; the default matches the
                        // Twitch chat-directory slow mode.
                        body["slow_mode_wait_time"] = Math.Clamp(duration ?? 30, 3, 120);
                    }
                    break;
                default:
                    _logger.LogInformation("Twitch chat mode {Mode} change skipped - unknown mode", mode);
                    return false;
            }

            var broadcasterId = await ResolveBroadcasterIdAsync();
            if (string.IsNullOrEmpty(broadcasterId))
            {
                _logger.LogInformation("Twitch chat mode {Mode} change skipped - could not resolve the broadcaster id", mode);
                return false;
            }

            var response = await SendHelixAsync(HttpMethod.Put,
                $"chat/settings?broadcaster_id={broadcasterId}&moderator_id={broadcasterId}",
                JsonSerializer.Serialize(body));
            if (!response.Success)
            {
                _logger.LogInformation("Twitch chat mode {Mode} change failed: {Failure}",
                    mode, MapHelixFailure(response));
                return false;
            }

            _logger.LogInformation("Twitch chat mode {Mode} set to {State}", mode, enabled ? "on" : "off");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Twitch chat mode {Mode} change failed", mode);
            return false;
        }
    }

    /// <summary>Commercial lengths Twitch accepts, in ascending order.</summary>
    private static readonly int[] s_commercialLengths = { 30, 60, 90, 120, 150, 180 };

    /// <summary>
    /// Parses a Helix ISO-8601 UTC timestamp (started_at / followed_at)
    /// without throwing; false when missing or unparseable.
    /// </summary>
    private static bool TryParseTwitchTimestamp(string? text, out DateTimeOffset value)
    {
        value = default;
        return !string.IsNullOrEmpty(text) &&
               DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                   System.Globalization.DateTimeStyles.RoundtripKind, out value);
    }

    /// <summary>
    /// Parses a Helix data array of { id, name } objects (games / categories)
    /// into id-name pairs, skipping entries without both fields.
    /// </summary>
    private static List<(string Id, string Name)> ParseGameList(string body)
    {
        var games = new List<(string Id, string Name)>();
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("data", out var data))
        {
            foreach (var item in data.EnumerateArray())
            {
                var id = item.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                var name = item.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
                if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name))
                {
                    games.Add((id!, name!));
                }
            }
        }

        return games;
    }

    /// <inheritdoc />
    public async Task<string?> CreateClipUrlAsync()
    {
        try
        {
            var broadcasterId = await ResolveBroadcasterIdAsync();
            if (string.IsNullOrEmpty(broadcasterId))
            {
                _logger.LogInformation("Twitch clip creation skipped - could not resolve the broadcaster id");
                return null;
            }

            var response = await SendHelixAsync(HttpMethod.Post, $"clips?broadcaster_id={broadcasterId}", null);
            if (!response.Success)
            {
                _logger.LogInformation("Twitch clip creation failed: {Failure}", MapHelixFailure(response));
                return null;
            }

            using var doc = JsonDocument.Parse(response.Body);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.GetArrayLength() > 0)
            {
                // Clips finalize asynchronously on Twitch's side — hand back
                // the URL immediately rather than waiting for processing.
                var clip = data[0];
                if (clip.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } clipId)
                {
                    var url = $"https://clips.twitch.tv/{clipId}";
                    _logger.LogInformation("Twitch clip created: {ClipUrl}", url);
                    return url;
                }

                if (clip.TryGetProperty("edit_url", out var editUrl) && editUrl.GetString() is { Length: > 0 } fallback)
                {
                    _logger.LogInformation("Twitch clip created: {ClipUrl}", fallback);
                    return fallback;
                }
            }

            _logger.LogInformation("Twitch clip creation response contained no clip payload");
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Twitch clip creation failed");
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<bool> StartRaidAsync(string targetLogin)
    {
        if (string.IsNullOrWhiteSpace(targetLogin))
        {
            _logger.LogInformation("Twitch raid skipped - no target login provided");
            return false;
        }

        try
        {
            var target = targetLogin.Trim().TrimStart('@', '#');

            var broadcasterId = await ResolveBroadcasterIdAsync();
            if (string.IsNullOrEmpty(broadcasterId))
            {
                _logger.LogInformation("Twitch raid to {Target} skipped - could not resolve the broadcaster id", target);
                return false;
            }

            var targetId = await ResolveUserIdByLoginAsync(target);
            if (string.IsNullOrEmpty(targetId))
            {
                _logger.LogInformation("Twitch raid skipped - could not resolve user id for {Target}", target);
                return false;
            }

            var response = await SendHelixAsync(HttpMethod.Post,
                $"raids?from_broadcaster_id={broadcasterId}&to_broadcaster_id={targetId}", null);
            if (!response.Success)
            {
                _logger.LogInformation("Twitch raid to {Target} not started: {Failure}",
                    target, MapHelixFailure(response));
                return false;
            }

            _logger.LogInformation("Started Twitch raid to {Target}", target);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Twitch raid to {TargetLogin} failed", targetLogin);
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<bool> CancelRaidAsync()
    {
        try
        {
            var broadcasterId = await ResolveBroadcasterIdAsync();
            if (string.IsNullOrEmpty(broadcasterId))
            {
                _logger.LogInformation("Twitch raid cancel skipped - could not resolve the broadcaster id");
                return false;
            }

            var response = await SendHelixAsync(HttpMethod.Delete,
                $"raids?from_broadcaster_id={broadcasterId}", null);
            if (!response.Success)
            {
                _logger.LogInformation("Twitch raid cancel not applied: {Failure}", MapHelixFailure(response));
                return false;
            }

            _logger.LogInformation("Cancelled the outgoing Twitch raid");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Twitch raid cancel failed");
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<bool> UpdateChannelInfoAsync(string? title, string? gameId)
    {
        var hasTitle = !string.IsNullOrWhiteSpace(title);
        var hasGame = !string.IsNullOrWhiteSpace(gameId);
        if (!hasTitle && !hasGame)
        {
            _logger.LogInformation("Twitch channel update skipped - neither title nor game id provided");
            return false;
        }

        try
        {
            var broadcasterId = await ResolveBroadcasterIdAsync();
            if (string.IsNullOrEmpty(broadcasterId))
            {
                _logger.LogInformation("Twitch channel update skipped - could not resolve the broadcaster id");
                return false;
            }

            var body = new Dictionary<string, object>();
            if (hasTitle)
            {
                body["title"] = title!.Trim();
            }

            if (hasGame)
            {
                body["game_id"] = gameId!.Trim();
            }

            var response = await SendHelixAsync(HttpMethod.Patch,
                $"channels?broadcaster_id={broadcasterId}", JsonSerializer.Serialize(body));
            if (!response.Success)
            {
                _logger.LogInformation("Twitch channel update not applied: {Failure}", MapHelixFailure(response));
                return false;
            }

            _logger.LogInformation("Updated Twitch channel info (title set: {TitleSet}, game id set: {GameSet})",
                hasTitle, hasGame);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Twitch channel update failed");
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<(string Title, string GameName)?> GetChannelInfoAsync()
    {
        try
        {
            var broadcasterId = await ResolveBroadcasterIdAsync();
            if (string.IsNullOrEmpty(broadcasterId))
            {
                return null;
            }

            var response = await SendHelixAsync(HttpMethod.Get, $"channels?broadcaster_id={broadcasterId}", null);
            if (!response.Success)
            {
                _logger.LogInformation("Twitch channel info read failed: {Failure}", MapHelixFailure(response));
                return null;
            }

            using var doc = JsonDocument.Parse(response.Body);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.GetArrayLength() > 0)
            {
                var channel = data[0];
                var channelTitle = channel.TryGetProperty("title", out var titleProp) ? titleProp.GetString() ?? string.Empty : string.Empty;
                var gameName = channel.TryGetProperty("game_name", out var gameProp) ? gameProp.GetString() ?? string.Empty : string.Empty;
                return (channelTitle, gameName);
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Twitch channel info read failed");
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<string?> GetTopGamesAsync(string? query = null, int limit = 20)
    {
        try
        {
            limit = Math.Clamp(limit, 1, 100);
            List<(string Id, string Name)> games;

            if (string.IsNullOrWhiteSpace(query))
            {
                var top = await SendHelixAsync(HttpMethod.Get, $"games?first={limit}", null);
                if (!top.Success)
                {
                    _logger.LogInformation("Twitch top games read failed: {Failure}", MapHelixFailure(top));
                    return null;
                }

                games = ParseGameList(top.Body);
            }
            else
            {
                // Exact-name lookup first — GET /games?name= only returns exact
                // matches (Helix limitation: no fuzzy search on this endpoint).
                var searchTerm = query.Trim();
                var exact = await SendHelixAsync(HttpMethod.Get,
                    $"games?name={Uri.EscapeDataString(searchTerm)}", null);
                if (!exact.Success)
                {
                    _logger.LogInformation("Twitch game lookup failed: {Failure}", MapHelixFailure(exact));
                    return null;
                }

                games = ParseGameList(exact.Body);
                if (games.Count == 0)
                {
                    // Fall back to category search for partial/misspelled names.
                    var search = await SendHelixAsync(HttpMethod.Get,
                        $"search/categories?query={Uri.EscapeDataString(searchTerm)}&first={limit}", null);
                    if (!search.Success)
                    {
                        _logger.LogInformation("Twitch category search failed: {Failure}", MapHelixFailure(search));
                        return null;
                    }

                    games = ParseGameList(search.Body);
                }
            }

            if (games.Count == 0)
            {
                return null;
            }

            return string.Join(";", games.Take(limit).Select(g => $"{g.Id}:{g.Name}"));
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Twitch game lookup failed");
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<bool> StartCommercialAsync(int seconds)
    {
        try
        {
            // Clamp to the nearest length Twitch accepts (30/60/90/120/150/180).
            var clamped = s_commercialLengths.MinBy(v => Math.Abs(v - seconds));

            var broadcasterId = await ResolveBroadcasterIdAsync();
            if (string.IsNullOrEmpty(broadcasterId))
            {
                _logger.LogInformation("Twitch commercial skipped - could not resolve the broadcaster id");
                return false;
            }

            var response = await SendHelixAsync(HttpMethod.Post, "channels/commercial",
                JsonSerializer.Serialize(new { broadcaster_id = broadcasterId, length = clamped }));
            if (!response.Success)
            {
                _logger.LogInformation("Twitch commercial ({Length}s) not started: {Failure}",
                    clamped, MapHelixFailure(response));
                return false;
            }

            _logger.LogInformation("Started a {Length}s Twitch commercial (requested {Requested}s)", clamped, seconds);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Twitch commercial start failed");
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<TimeSpan?> GetStreamUptimeAsync()
    {
        try
        {
            var broadcasterId = await ResolveBroadcasterIdAsync();
            if (string.IsNullOrEmpty(broadcasterId))
            {
                return null;
            }

            var response = await SendHelixAsync(HttpMethod.Get, $"streams?user_id={broadcasterId}", null);
            if (!response.Success)
            {
                _logger.LogInformation("Twitch stream lookup failed: {Failure}", MapHelixFailure(response));
                return null;
            }

            using var doc = JsonDocument.Parse(response.Body);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.GetArrayLength() == 0)
            {
                // Empty data array = channel is offline (not an error).
                return null;
            }

            var startedAt = data[0].TryGetProperty("started_at", out var started) ? started.GetString() : null;
            if (!TryParseTwitchTimestamp(startedAt, out var start))
            {
                _logger.LogInformation("Twitch stream uptime unavailable - no parseable started_at");
                return null;
            }

            var uptime = DateTimeOffset.UtcNow - start;
            return uptime < TimeSpan.Zero ? TimeSpan.Zero : uptime;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Twitch stream uptime lookup failed");
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<TimeSpan?> GetFollowAgeAsync(string login)
    {
        if (string.IsNullOrWhiteSpace(login))
        {
            _logger.LogInformation("Twitch follow age lookup skipped - no login provided");
            return null;
        }

        try
        {
            var target = login.Trim().TrimStart('@');

            var broadcasterId = await ResolveBroadcasterIdAsync();
            if (string.IsNullOrEmpty(broadcasterId))
            {
                _logger.LogInformation("Twitch follow age lookup skipped - could not resolve the broadcaster id");
                return null;
            }

            var userId = await ResolveUserIdByLoginAsync(target);
            if (string.IsNullOrEmpty(userId))
            {
                _logger.LogInformation("Twitch follow age lookup skipped - could not resolve user id for {Login}", target);
                return null;
            }

            var response = await SendHelixAsync(HttpMethod.Get,
                $"channels/followers?broadcaster_id={broadcasterId}&user_id={userId}", null);
            if (!response.Success)
            {
                _logger.LogInformation("Twitch follow age lookup for {Login} failed: {Failure}",
                    target, MapHelixFailure(response));
                return null;
            }

            using var doc = JsonDocument.Parse(response.Body);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.GetArrayLength() == 0)
            {
                // Empty data array = the user doesn't follow the channel.
                _logger.LogInformation("Twitch follow age for {Login} unavailable - not a follower", target);
                return null;
            }

            var followedAt = data[0].TryGetProperty("followed_at", out var followed) ? followed.GetString() : null;
            if (!TryParseTwitchTimestamp(followedAt, out var since))
            {
                _logger.LogInformation("Twitch follow age for {Login} unavailable - no parseable followed_at", target);
                return null;
            }

            var age = DateTimeOffset.UtcNow - since;
            return age < TimeSpan.Zero ? TimeSpan.Zero : age;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Twitch follow age lookup for {Login} failed", login);
            return null;
        }
    }

#endregion

    /// <summary>
    /// Claims the single reconnect/refresh slot (#107). Returns the new loop's
    /// <see cref="CancellationTokenSource"/> together with its
    /// <see cref="CancellationToken"/> — the source is installed as
    /// <see cref="_reconnectCts"/>, cancelling AND disposing any previous
    /// source so disconnects cannot leak undisposed sources — or <c>null</c>
    /// when a loop is already running (or the service is disposed, or an
    /// intentional disconnect landed after the claim — #235), in which
    /// case the caller must not spawn another loop. The slot is held for the
    /// loop's whole life and released by <see cref="EndReconnectLoop"/> from
    /// the loop wrapper's <c>finally</c>.
    /// </summary>
    private (CancellationTokenSource Cts, CancellationToken Token)? TryBeginReconnectLoop()
    {
        if (_disposed)
        {
            return null;
        }

        if (Interlocked.CompareExchange(ref _reconnectLoopRunning, 1, 0) != 0)
        {
            return null;
        }

        var cts = new CancellationTokenSource();

        // Capture the token BEFORE publishing the source (#208): until the
        // exchange below, no other thread can obtain the source, so a
        // racing Dispose/replace can never dispose it before its token is
        // copied. Callers run the loop on this captured token — never a
        // deferred token read on the thread-pool thread.
        var token = cts.Token;

        var previous = Interlocked.Exchange(ref _reconnectCts, cts);
        if (previous != null)
        {
            try { previous.Cancel(); } catch (ObjectDisposedException) { }
            previous.Dispose();
        }

        // Dispose or an intentional disconnect may have raced the claim
        // above (Dispose flips _disposed first, then takes _reconnectCts;
        // DisconnectAsync sets _intentionalDisconnect, then cancels
        // whatever _reconnectCts currently holds — which, before the
        // publish above, was not this fresh source): if either landed,
        // hand the slot straight back instead of running a loop on a dead
        // or deliberately disconnected service. The fresh source is
        // cancelled first (a racing Dispose may already have cancelled
        // AND disposed it, hence the ObjectDisposedException guard), then
        // EndReconnectLoop detaches/disposes it and releases the slot.
        // An intentional disconnect landing AFTER this recheck still
        // finds the fresh source published in _reconnectCts and cancels
        // its token via CancelReconnectLoop, so the dispatched loop
        // observes cancellation at its first token check (#235) — and the
        // loops recheck again immediately before and after their
        // token-less ConnectAsync, covering a disconnect landing during
        // teardown or during the connect itself (#303).
        if (_disposed || _intentionalDisconnect)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            EndReconnectLoop(cts);
            return null;
        }

        return (cts, token);
    }

    /// <summary>
    /// Releases the single-flight slot held by <paramref name="loopCts"/> and
    /// disposes that source. Order matters: the field is detached (only if it
    /// still points at this loop's source) and the source disposed BEFORE the
    /// flag is cleared, and the flag clear is the final step — a new loop can
    /// only be claimed afterwards, so this method can never clear a successor
    /// loop's flag. Dispose may already have taken and disposed the source;
    /// <see cref="CancellationTokenSource.Dispose"/> is idempotent, so the
    /// double dispose here is safe.
    /// </summary>
    private void EndReconnectLoop(CancellationTokenSource loopCts)
    {
        Interlocked.CompareExchange(ref _reconnectCts, null, loopCts);
        loopCts.Dispose();
        Interlocked.Exchange(ref _reconnectLoopRunning, 0);
    }

    /// <summary>
    /// Cancels the current loop's token without disposing the source (the
    /// loop wrapper's finally owns disposal via <see cref="EndReconnectLoop"/>,
    /// and <see cref="Dispose"/> takes ownership while tearing down). Never
    /// waits on the single-flight guard, so shutdown stays prompt.
    /// </summary>
    private void CancelReconnectLoop()
    {
        var cts = _reconnectCts;
        if (cts == null) return;

        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void OnConnected(object? sender, EventArgs e)
    {
        _logger.LogInformation("Twitch client connected");
    }

    private void OnAuthenticationFailed(object? sender, EventArgs e)
    {
        _logger.LogWarning("Twitch authentication failed - attempting token refresh");

        // Intentional-disconnect early-out (#208): mirrors OnDisconnected.
        // A stale auth failure arriving after the streamer deliberately
        // disconnected (or during teardown) must not start a refresh loop
        // that resurrects the client — no reconnect storm against a socket
        // that was closed on purpose.
        if (_intentionalDisconnect || _disposed)
        {
            _logger.LogInformation("Twitch authentication failed after intentional disconnect - not attempting token refresh");
            return;
        }

        // Attempt token refresh if we have a refresh token
        if (string.IsNullOrEmpty(_refreshToken))
        {
            _logger.LogError("No refresh token available - cannot refresh Twitch token");
            return;
        }

        // Single-flight (#107): never stack a second refresh/reconnect loop.
        // The token comes back captured before publish (#208), so the
        // dispatched loop runs on it even if Dispose lands first.
        var begin = TryBeginReconnectLoop();
        if (begin == null)
        {
            _logger.LogInformation("Twitch reconnect/refresh already in progress - ignoring authentication failure");
            return;
        }

        var (reconnectCts, reconnectToken) = begin.Value;

        _ = Task.Run(async () =>
        {
            try
            {
                await RefreshAndReconnectAsync(reconnectToken);
            }
            finally
            {
                EndReconnectLoop(reconnectCts);
            }
        });
    }

    private async Task RefreshAndReconnectAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // Cancelled (Dispose / intentional disconnect) while this loop was
            // queued behind the single-flight guard: do not resurrect a client.
            if (cancellationToken.IsCancellationRequested) return;

            _logger.LogInformation("Refreshing Twitch access token...");
            // Ensure OAuth client credentials are loaded before attempting a refresh
            try
            {
                await _oAuthService.LoadCredentialsAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load Twitch client credentials before refresh; proceeding anyway");
            }

            var result = await _oAuthService.RefreshAccessTokenAsync(_refreshToken!);
            if (result.HasValue)
            {
                _accessToken = result.Value.AccessToken;
                _refreshToken = result.Value.RefreshToken;

                // Save the new tokens
                await _oAuthService.SaveTokensAsync(_botUsername!, _accessToken, _refreshToken);

                _logger.LogInformation("Successfully refreshed Twitch access token, reconnecting...");

                // Cancelled during the refresh round-trips: tokens are saved
                // above, but do not tear down/recreate the client anymore.
                if (cancellationToken.IsCancellationRequested)
                {
                    _logger.LogInformation("Twitch token refresh cancelled before reconnect - not reconnecting");
                    return;
                }

                // Disconnect old client
                if (_client != null)
                {
                    _client.Connected -= OnConnected;
                    _client.MessageReceived -= OnMessageReceived;
                    _client.Disconnected -= OnDisconnected;
                    _client.AuthenticationFailed -= OnAuthenticationFailed;
                    _client.Dispose();
                }

                // Recreate client with new token
                var ircLogger = _loggerFactory.CreateLogger<LightweightTwitchIrc>();
                _client = new LightweightTwitchIrc(ircLogger);

                _client.Connected += OnConnected;
                _client.MessageReceived += OnMessageReceived;
                _client.Disconnected += OnDisconnected;
                _client.AuthenticationFailed += OnAuthenticationFailed;

                // Cancelled (#303) during the teardown/create above, after
                // the last token check: ConnectAsync takes no token, so
                // observe the deliberate disconnect/dispose here — immediately
                // before opening the socket — and tear down the never-connected
                // replacement instead of resurrecting the client.
                if (cancellationToken.IsCancellationRequested || _intentionalDisconnect || _disposed)
                {
                    _logger.LogInformation("Twitch token refresh cancelled before reconnect - not reconnecting");
                    var cancelledClient = _client;
                    if (cancelledClient != null)
                    {
                        cancelledClient.Connected -= OnConnected;
                        cancelledClient.MessageReceived -= OnMessageReceived;
                        cancelledClient.Disconnected -= OnDisconnected;
                        cancelledClient.AuthenticationFailed -= OnAuthenticationFailed;
                        cancelledClient.Dispose();
                        if (ReferenceEquals(_client, cancelledClient))
                        {
                            _client = null;
                        }
                    }

                    return;
                }

                await _client.ConnectAsync(_botUsername!, _accessToken, _channel!);

                // Cancelled (#303) during the token-less ConnectAsync await:
                // only observable now. Tear down the just-connected client
                // and skip the success path instead of ending JOINed after
                // a deliberate disconnect.
                if (cancellationToken.IsCancellationRequested || _intentionalDisconnect || _disposed)
                {
                    _logger.LogInformation("Twitch reconnect cancelled after connect - disconnecting replacement client");
                    var cancelledClient = _client;
                    if (cancelledClient != null)
                    {
                        cancelledClient.Connected -= OnConnected;
                        cancelledClient.MessageReceived -= OnMessageReceived;
                        cancelledClient.Disconnected -= OnDisconnected;
                        cancelledClient.AuthenticationFailed -= OnAuthenticationFailed;
                        cancelledClient.Dispose();
                        if (ReferenceEquals(_client, cancelledClient))
                        {
                            _client = null;
                        }
                    }

                    return;
                }

                _logger.LogInformation("Successfully reconnected to Twitch with refreshed token");
            }
            else
            {
                _logger.LogError("Failed to refresh Twitch access token");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error refreshing Twitch token");
        }
    }

    private void OnDisconnected(object? sender, EventArgs e)
    {
        _logger.LogWarning("Twitch client disconnected");

        // Attempt reconnection if not intentional disconnect
        if (!_intentionalDisconnect && !_disposed &&
            !string.IsNullOrEmpty(_botUsername) &&
            !string.IsNullOrEmpty(_accessToken) &&
            !string.IsNullOrEmpty(_channel))
        {
            // Single-flight (#107): the read loop can raise Disconnected
            // repeatedly; only the first signal starts a loop. The token
            // is captured before the source is published (#208) and handed
            // to the loop directly — never re-read on the thread-pool
            // thread, where a racing Dispose/replace may already have
            // cancelled and disposed the source.
            var begin = TryBeginReconnectLoop();
            if (begin == null)
            {
                _logger.LogInformation("Twitch reconnect/refresh already in progress - ignoring disconnect");
                return;
            }

            var (reconnectCts, reconnectToken) = begin.Value;

            _logger.LogInformation("Attempting to reconnect to Twitch...");
            _ = Task.Run(async () =>
            {
                try
                {
                    await ReconnectAsync(reconnectToken);
                }
                finally
                {
                    EndReconnectLoop(reconnectCts);
                }
            });
        }
    }

    private async Task ReconnectAsync(CancellationToken cancellationToken)
    {
        const int maxRetries = 5;
        int retryCount = 0;

        while (!cancellationToken.IsCancellationRequested && retryCount < maxRetries)
        {
            try
            {
                retryCount++;
                var delay = TimeSpan.FromSeconds(Math.Min(retryCount * 5, 30)); // Exponential backoff up to 30 seconds

                _logger.LogInformation("Reconnection attempt {Attempt}/{MaxRetries} in {Delay} seconds",
                    retryCount, maxRetries, delay.TotalSeconds);

                await Task.Delay(delay, cancellationToken);

                if (cancellationToken.IsCancellationRequested) break;

                // Clean up old client
                if (_client != null)
                {
                    _client.Connected -= OnConnected;
                    _client.MessageReceived -= OnMessageReceived;
                    _client.Disconnected -= OnDisconnected;
                    _client.AuthenticationFailed -= OnAuthenticationFailed;
                    _client.Dispose();
                }

                // Recreate client and reconnect
                var ircLogger = _loggerFactory.CreateLogger<LightweightTwitchIrc>();
                _client = new LightweightTwitchIrc(ircLogger);

                _client.Connected += OnConnected;
                _client.MessageReceived += OnMessageReceived;
                _client.Disconnected += OnDisconnected;
                _client.AuthenticationFailed += OnAuthenticationFailed;

                // Cancelled (#303) during the teardown/create above, after
                // the post-delay token check: ConnectAsync takes no token,
                // so observe the deliberate disconnect/dispose here —
                // immediately before opening the socket — and tear down the
                // never-connected replacement instead of resurrecting it.
                if (cancellationToken.IsCancellationRequested || _intentionalDisconnect || _disposed)
                {
                    _logger.LogInformation("Twitch reconnection cancelled before reconnect - not reconnecting");
                    var cancelledClient = _client;
                    if (cancelledClient != null)
                    {
                        cancelledClient.Connected -= OnConnected;
                        cancelledClient.MessageReceived -= OnMessageReceived;
                        cancelledClient.Disconnected -= OnDisconnected;
                        cancelledClient.AuthenticationFailed -= OnAuthenticationFailed;
                        cancelledClient.Dispose();
                        if (ReferenceEquals(_client, cancelledClient))
                        {
                            _client = null;
                        }
                    }

                    break;
                }

                await _client.ConnectAsync(_botUsername!, _accessToken!, _channel!);

                // Cancelled (#303) during the token-less ConnectAsync
                // await: only observable now. Tear down the just-connected
                // client and stop instead of returning success and ending
                // JOINed after a deliberate disconnect.
                if (cancellationToken.IsCancellationRequested || _intentionalDisconnect || _disposed)
                {
                    _logger.LogInformation("Twitch reconnection cancelled after connect - disconnecting replacement client");
                    var cancelledClient = _client;
                    if (cancelledClient != null)
                    {
                        cancelledClient.Connected -= OnConnected;
                        cancelledClient.MessageReceived -= OnMessageReceived;
                        cancelledClient.Disconnected -= OnDisconnected;
                        cancelledClient.AuthenticationFailed -= OnAuthenticationFailed;
                        cancelledClient.Dispose();
                        if (ReferenceEquals(_client, cancelledClient))
                        {
                            _client = null;
                        }
                    }

                    break;
                }

                _logger.LogInformation("Successfully reconnected to Twitch");
                return; // Success
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Deliberate disconnect/Dispose during the backoff delay
                // (#303): cancellation, not a failed attempt — stop quietly
                // instead of logging an attempt failure and retrying.
                _logger.LogInformation("Twitch reconnection cancelled");
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Reconnection attempt {Attempt} failed", retryCount);
            }
        }

        // #323: a final attempt cancelled by an intentional disconnect /
        // dispose is a cancellation, not a failure — route it to the
        // cancelled outcome instead of the misleading "failed after
        // 5 attempts" error. The recheck covers every cancellation exit
        // (delay, before-connect and after-connect guards) plus a
        // disconnect landing after the last failed attempt's catch.
        LogReconnectOutcome(retryCount, maxRetries,
            cancellationToken.IsCancellationRequested || _intentionalDisconnect || _disposed);
    }

    /// <summary>
    /// Logs the reconnect loop's terminal outcome (#323). A cancelled
    /// final attempt logs a cancelled outcome, never the failure error;
    /// a genuine failure on the final attempt keeps the error. Attempts
    /// before the final one log nothing here — their cancellation exits
    /// already logged at the exit path (#303).
    /// </summary>
    private void LogReconnectOutcome(int retryCount, int maxRetries, bool cancelled)
    {
        if (retryCount < maxRetries) return;

        if (cancelled)
        {
            _logger.LogInformation("Twitch reconnection cancelled on final attempt {Attempt}/{MaxRetries} - not reporting reconnect failure", retryCount, maxRetries);
            return;
        }

        _logger.LogError("Failed to reconnect to Twitch after {MaxRetries} attempts", maxRetries);
    }

    /// <summary>
    /// Publishes an event without blocking the IRC read thread on handler
    /// execution. Invoked directly from the sync callback (no Task.Run):
    /// PublishAsync is a non-blocking channel write that completes
    /// synchronously in the normal path, so the enqueue happens on the
    /// callback thread, in arrival order, before the helper's first await
    /// that could suspend (#33). Failures are swallowed and logged so a
    /// publish can never break the read loop.
    /// </summary>
    private async Task SafePublishAsync<TEvent>(TEvent evt, string eventName, string username)
        where TEvent : IEvent
    {
        try
        {
            await _eventBus.PublishAsync(evt).ConfigureAwait(false);
            _logger.LogDebug("Published {Event} from {Username}", eventName, username);
        }
        catch (Exception pubEx)
        {
            _logger.LogError(pubEx, "Failed to publish {Event} to EventBus", eventName);
        }
    }

    /// <summary>
    /// Enqueues a chat event for persistence without blocking the IRC read
    /// thread (#54). This is a non-blocking TryWrite to the bounded
    /// DropOldest store queue: it never spawns a task per message and never
    /// blocks; under sustained overload the oldest PENDING write is dropped
    /// instead of queueing unboundedly. The single background consumer
    /// (<see cref="StoreWritesLoopAsync"/>) performs the real SQLite I/O
    /// serially in arrival order — no per-message Task.Run racing the other
    /// writes (the pre-#54 behaviour) — and logs failures exactly as the old
    /// per-message task did (#44), so a faulted write is never lost silently
    /// and never faults the consumer or the caller.
    /// </summary>
    private void SafeStoreAsync(TwitchChatMessageEvent chatEvent)
    {
        if (_chatMessageStore == null || _disposed)
        {
            return;
        }

        // TryWrite returns false only once the queue is completed (Dispose);
        // with DropOldest it otherwise always succeeds without blocking.
        _storeQueue.Writer.TryWrite(new ChatStoreItem("Twitch", _channel ?? "Unknown", chatEvent));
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
                    _logger.LogError(storeEx, "Failed to store Twitch chat message from {Username} in the message store", (item.Event as TwitchChatMessageEvent)?.Username ?? "unknown");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown (Dispose cancels the token) - fall through.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Twitch chat-store consumer loop terminated unexpectedly");
        }
    }

    private void OnMessageReceived(object? sender, TwitchMessageEventArgs e)
    {
        _logger.LogDebug("Received Twitch message from {Username}: {Message}",
            e.Username, e.Message);

        try
        {
            var chatEvent = new TwitchChatMessageEvent
            {
                Source = "Twitch",
                Channel = e.Channel,
                Username = e.Username,
                UserId = e.UserId ?? "",
                DisplayName = e.DisplayName ?? e.Username,
                Message = e.Message,
                Color = e.Color ?? "",
                IsSubscriber = e.IsSubscriber,
                IsModerator = e.IsModerator,
                IsBroadcaster = e.IsBroadcaster,
                IsVip = e.IsVip,
                SubscriberMonths = 0,
                Badges = e.Badges,
                Emotes = new List<string>()
            };

            // Publish directly (no Task.Run): the channel write is non-blocking
            // and synchronous in the normal path, so arrival order is preserved
            // without blocking the WebSocket read thread on handlers (#33).
            // (Blocking on it with .GetAwaiter().GetResult() was the original
            // IRC-loop stall — invoking the async helper direct is not that.)
            _ = SafePublishAsync(chatEvent, nameof(TwitchChatMessageEvent), e.Username);

            // Also publish the platform-agnostic chat message event so unified
            // pipelines (commands, currency, giveaways, polls, watchtime) run for
            // Twitch messages too (KI-1: this event was previously never published).
            var genericEvent = new ChatMessageReceivedEvent
            {
                Source = "Twitch",
                Platform = "Twitch",
                Channel = e.Channel,
                Username = e.Username,
                UserId = e.UserId,
                Message = e.Message,
                IsModerator = e.IsModerator,
                IsSubscriber = e.IsSubscriber,
                IsVip = e.IsVip,
                IsBroadcaster = e.IsBroadcaster
            };

            _ = SafePublishAsync(genericEvent, nameof(ChatMessageReceivedEvent), e.Username);

            // Store to database (always store - TwitchChatEnabled controls display, not storage)
            if (_platform?.TwitchChatEnabled ?? true)
            {
                _logger.LogDebug("💾 Storing Twitch message in database for channel: {Channel}", _channel ?? "Unknown");
                SafeStoreAsync(chatEvent);
            }
            else
            {
                // Still store even when disabled - user may want to load history later
                _logger.LogDebug("💾 Storing Twitch message (TwitchChatEnabled=false): {Username}", e.Username);
                SafeStoreAsync(chatEvent);
            }

            _logger.LogDebug("✅ Twitch chat message processed: {Username}: {Message}", e.Username, e.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing Twitch chat message");
        }
    }

    /// <summary>
    /// Disposes <see cref="_storeShutdownCts"/> exactly once (#156, mirroring
    /// the #115 YouTube fix): immediately when no consumer is running,
    /// otherwise on consumer completion — without waiting for it, so a stuck
    /// store write cannot hang shutdown and the consumer's
    /// <c>ReadAllAsync</c> never observes a disposed token source (which
    /// could surface ObjectDisposedException in the loop). The Interlocked
    /// guard keeps re-entered/concurrent Dispose calls from scheduling the
    /// disposal twice; <see cref="CancellationTokenSource.Dispose"/> is
    /// idempotent as a backstop.
    /// </summary>
    private void DisposeStoreShutdownCtsWhenConsumerEnds()
    {
        if (Interlocked.Exchange(ref _storeShutdownCtsDisposalScheduled, 1) != 0)
        {
            return;
        }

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
    }

    public void Dispose()
    {
        if (_disposed) return;

        // Flip _disposed FIRST (#107): TryBeginReconnectLoop re-checks it after
        // claiming the single-flight slot, so a disconnect racing Dispose can
        // never install a fresh loop on this dead service. Taking the source
        // via Exchange (instead of field-read + Cancel + Dispose) makes the
        // cancel race-free against the loop wrapper's EndReconnectLoop, and
        // nothing here waits on the loop or the guard — cancellation is
        // prompt and Dispose cannot hang on a running loop.
        _disposed = true;
        _intentionalDisconnect = true;
        var reconnectCts = Interlocked.Exchange(ref _reconnectCts, null);
        if (reconnectCts != null)
        {
            try
            {
                reconnectCts.Cancel();
            }
            catch (Exception ex)
            {
                // A previous partial Dispose may already have disposed the
                // reconnect CTS: cancelling it again throws
                // ObjectDisposedException, which must neither surface to
                // callers nor skip the shutdown handling below (#156).
                _logger.LogWarning(ex, "Error cancelling Twitch reconnect");
            }

            reconnectCts.Dispose();
        }

        // Stop the chat-store consumer (#54): complete the queue and cancel
        // the loop WITHOUT waiting for it (no shutdown hang); the discarded
        // consumer task observes the cancellation and ends on its own. Any
        // still-queued writes are dropped, as with TextToSpeechService.
        try
        {
            _storeQueue.Writer.TryComplete();
            _storeShutdownCts.Cancel();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error stopping Twitch chat-store consumer");
        }

        // Dispose the shutdown CTS (#156): cancel-only leaked it. Outside
        // the try/catch above so a failed TryComplete/Cancel cannot skip
        // it, and scheduled before the EventSub/client disposal below so
        // a fault there cannot skip it either.
        DisposeStoreShutdownCtsWhenConsumerEnds();

        // Dispose EventSub
        if (_eventSubService != null)
        {
            try
            {
                _eventSubService.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error disposing EventSub");
            }
        }

        // Unsubscribe from events
        if (_client != null)
        {
            _client.Connected -= OnConnected;
            _client.MessageReceived -= OnMessageReceived;
            _client.Disconnected -= OnDisconnected;
            _client.AuthenticationFailed -= OnAuthenticationFailed;

            _client.Dispose();
            _client = null;
        }

        _logger.LogInformation("TwitchService disposed");
    }
}
