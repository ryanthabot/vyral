using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using Microsoft.Extensions.Logging;

namespace VyralBot.Integrations.Twitch;

/// <summary>
/// Lightweight Twitch IRC client using WebSocket (wss://irc-ws.chat.twitch.tv).
/// Replaces TwitchLib to reduce memory footprint by ~30MB.
/// </summary>
public sealed class LightweightTwitchIrc : IDisposable
{
    private readonly ILogger<LightweightTwitchIrc> _logger;
    private WebSocket? _webSocket;

    // Per-socket send gate (#492, cf. the /audio-ws per-client gate #401
    // and DeckServer's send lock #436): a WebSocket allows only one
    // outstanding send, but chat sends, the keep-alive PING and read-loop
    // PONG replies race on independent paths. NEVER disposed: disposing
    // it while senders queue/hold would throw ObjectDisposedException
    // from WaitAsync/Release and strand queued chat sends instead of
    // letting them fail honestly at the post-acquire recheck. It owns no
    // unmanaged handle (AvailableWaitHandle is never accessed), matching
    // the undisposed counter gate in TwitchEventSubService.
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task? _readTask;
    private Task? _keepAliveTask;
    private DateTime _lastMessageTime = DateTime.UtcNow;

    public string Username { get; private set; } = "";
    public string Channel { get; private set; } = "";
    public bool IsConnected => _webSocket?.State == WebSocketState.Open;

    public event EventHandler<TwitchMessageEventArgs>? MessageReceived;
    public event EventHandler? Connected;
    public event EventHandler? Disconnected;
    public event EventHandler? AuthenticationFailed;

    public LightweightTwitchIrc(ILogger<LightweightTwitchIrc> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task ConnectAsync(string username, string oauthToken, string channel)
    {
        if (IsConnected)
        {
            _logger.LogWarning("Already connected to Twitch IRC");
            return;
        }

        Username = username;
        Channel = channel.TrimStart('#').ToLower();

        try
        {
            var webSocket = new ClientWebSocket();
            _webSocket = webSocket;
            _cts = new CancellationTokenSource();

            // Connect to Twitch IRC WebSocket
            await webSocket.ConnectAsync(new Uri("wss://irc-ws.chat.twitch.tv:443"), _cts.Token);

            // Authenticate
            _logger.LogInformation("Sending authentication...");
            await SendRawAsync($"PASS oauth:{oauthToken}");
            await SendRawAsync($"NICK {username}");

            // Request capabilities
            await SendRawAsync("CAP REQ :twitch.tv/tags twitch.tv/commands twitch.tv/membership");

            // Join channel
            await SendRawAsync($"JOIN #{Channel}");

            _logger.LogInformation("Authentication and JOIN sent, starting read loop...");

            _readTask = Task.Run(() => ReadMessagesAsync(_cts.Token));
            _keepAliveTask = Task.Run(() => KeepAliveAsync(_cts.Token));

            _logger.LogInformation("Connected to Twitch IRC WebSocket: {Channel}", Channel);
            Connected?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to connect to Twitch IRC WebSocket");
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// Sends one IRC line and SURFACES failure (#458): throws
    /// <see cref="InvalidOperationException"/> when the socket is not open
    /// (rechecked here, so a socket that dies between a caller's connected
    /// check and this send still fails loudly) and propagates any fault from
    /// the underlying WebSocket send. Callers that must not fail — the
    /// keep-alive PING and the PONG reply — use
    /// <see cref="SendRawBestEffortAsync"/> instead; the connect handshake
    /// uses this throwing path so a dead socket mid-auth fails the connect
    /// rather than silently skipping PASS/NICK/JOIN.
    ///
    /// Sends are serialized on a per-socket gate (#492): at most one
    /// outstanding socket send exists at any time, however many paths
    /// (chat, PING, PONG, handshake) send concurrently. A send that
    /// queued rechecks socket openness after acquiring the gate, so a
    /// socket that died while it waited fails loudly here instead of
    /// being written to.
    /// </summary>
    private async Task SendRawAsync(string message)
    {
        // Snapshot the socket: Dispose() nulls the field, and reading it
        // twice (check, then send) races that teardown.
        var webSocket = _webSocket;
        if (webSocket?.State != WebSocketState.Open)
        {
            throw new InvalidOperationException("Not connected to Twitch IRC.");
        }

        // Serialize sends (#492): one outstanding socket send at a time.
        // Taken with no token — the holder's own send is the only thing
        // that can stall the queue (cf. the /audio-ws gate, #401).
        await _sendGate.WaitAsync();
        try
        {
            // Recheck after acquiring: the socket may have died (or been
            // disposed) while this send queued. Fail loudly rather than
            // writing to a dead socket — queued chat sends keep the #458
            // honest-failure contract.
            if (webSocket.State != WebSocketState.Open)
            {
                throw new InvalidOperationException("Not connected to Twitch IRC.");
            }

            var bytes = Encoding.UTF8.GetBytes(message + "\r\n");
            await webSocket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
            _lastMessageTime = DateTime.UtcNow;
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>
    /// Best-effort variant of <see cref="SendRawAsync"/> for internal
    /// protocol traffic (keep-alive PING, PONG replies): a failed send is
    /// logged and swallowed so it can never kill the keep-alive or receive
    /// loops. Chat sends must NOT use this path — see
    /// <see cref="SendMessageAsync"/>.
    /// </summary>
    private async Task SendRawBestEffortAsync(string message)
    {
        try
        {
            await SendRawAsync(message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send IRC command (best-effort)");
        }
    }

    /// <summary>
    /// Sends a chat message. Throws <see cref="InvalidOperationException"/>
    /// when not connected, when the socket is no longer open by send time,
    /// or (wrapping the underlying fault as the inner exception) when the
    /// WebSocket send faults — #458: callers must never be told a message
    /// was sent when it never left the socket. The exception messages are
    /// generic (no URLs, paths or credentials) so callers may surface them.
    /// </summary>
    public async Task SendMessageAsync(string message)
    {
        if (!IsConnected)
        {
            throw new InvalidOperationException("Not connected to Twitch IRC.");
        }

        try
        {
            await SendRawAsync($"PRIVMSG #{Channel} :{message}");
        }
        catch (InvalidOperationException)
        {
            // Socket died between the check above and the send; SendRawAsync
            // rechecked the state and threw. Already a generic message.
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send message");
            throw new InvalidOperationException("Failed to send message to Twitch chat.", ex);
        }
    }

    private async Task KeepAliveAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && _webSocket?.State == WebSocketState.Open)
            {
                await Task.Delay(TimeSpan.FromSeconds(60), cancellationToken);

                // Send PING if no activity in last 60 seconds
                if ((DateTime.UtcNow - _lastMessageTime).TotalSeconds >= 60)
                {
                    // Best-effort: a failed PING must not kill the keep-alive loop.
                    await SendRawBestEffortAsync("PING :tmi.twitch.tv");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "KeepAlive task failed");
        }
    }

    private async Task ReadMessagesAsync(CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        var messageBuffer = new StringBuilder(capacity: 512);

        try
        {
            while (!cancellationToken.IsCancellationRequested && _webSocket?.State == WebSocketState.Open)
            {
                var result = await _webSocket.ReceiveAsync(new ArraySegment<byte>(buffer, 0, 4096), cancellationToken);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _logger.LogInformation("WebSocket close message received");
                    break;
                }

                var text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                messageBuffer.Append(text);
                _lastMessageTime = DateTime.UtcNow;

                // Process complete IRC messages (ending with \r\n)
                var messages = messageBuffer.ToString();
                var lines = messages.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);

                // Keep incomplete message in buffer
                if (!messages.EndsWith("\r\n"))
                {
                    messageBuffer.Clear();
                    messageBuffer.Append(lines[^1]);
                    lines = lines[..^1];
                }
                else
                {
                    messageBuffer.Clear();
                }

                foreach (var line in lines)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        ProcessIrcMessage(line);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error reading IRC WebSocket messages");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            _logger.LogInformation("IRC WebSocket read loop ended");
            Disconnected?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ProcessIrcMessage(string line)
    {
        // Check for authentication failure
        if (line.Contains("Login authentication failed") || line.Contains("Login unsuccessful"))
        {
            _logger.LogError("❌ TWITCH AUTHENTICATION FAILED - OAuth token is invalid or expired. Please re-authenticate in the Platforms tab.");
            AuthenticationFailed?.Invoke(this, EventArgs.Empty);
            return;
        }

        // Respond to PING
        if (line.StartsWith("PING"))
        {
            var server = line.Split(' ')[1];
            // Best-effort fire-and-forget: a failed PONG must not fault the
            // receive loop (the wrapper logs and swallows).
            _ = SendRawBestEffortAsync($"PONG {server}");
            _logger.LogDebug("Sent PONG response to {Server}", server);
            return;
        }

        // Parse PRIVMSG
        if (line.Contains("PRIVMSG"))
        {
            try
            {
                // IRC format with tags: @tags :user!user@user.tmi.twitch.tv PRIVMSG #channel :message
                // IRC format without tags: :user!user@user.tmi.twitch.tv PRIVMSG #channel :message

                string username = "";
                string message = "";

                // Find the user part (starts with : after tags or at the beginning)
                int userStart = line.IndexOf(" :");
                if (userStart == -1) userStart = 0;
                else userStart += 2; // Skip " :"

                // Extract username from :username!username@username.tmi.twitch.tv
                int userEnd = line.IndexOf('!', userStart);
                if (userEnd > userStart)
                {
                    username = line.Substring(userStart, userEnd - userStart);
                }

                // Find message (after "PRIVMSG #channel :")
                var privmsgIndex = line.IndexOf("PRIVMSG");
                if (privmsgIndex != -1)
                {
                    var messageStartIndex = line.IndexOf(':', privmsgIndex) + 1;
                    if (messageStartIndex > 0 && messageStartIndex < line.Length)
                    {
                        message = line.Substring(messageStartIndex);
                    }
                }

                // Extract tags for badges, display-name, color, user-id
                var badges = new Dictionary<string, string>();
                var isMod = false;
                var isSub = false;
                var isVip = false;
                var isBroadcaster = false;
                string? displayName = null;
                string? color = null;
                string? userId = null;

                // Parse all IRC tags: @badges=broadcaster/1;color=#FF0000;display-name=User;user-id=12345;...
                if (line.StartsWith("@"))
                {
                    var tagsEnd = line.IndexOf(" :");
                    if (tagsEnd > 0)
                    {
                        var tagsSection = line.Substring(1, tagsEnd - 1);
                        var tags = tagsSection.Split(';');

                        foreach (var tag in tags)
                        {
                            if (tag.StartsWith("badges="))
                            {
                                var badgesValue = tag.Substring(7); // Remove "badges="
                                if (!string.IsNullOrEmpty(badgesValue))
                                {
                                    var badgePairs = badgesValue.Split(',');
                                    foreach (var badgePair in badgePairs)
                                    {
                                        var parts = badgePair.Split('/');
                                        if (parts.Length == 2)
                                        {
                                            badges[parts[0]] = parts[1];

                                            // Set boolean flags
                                            if (parts[0] == "broadcaster") isBroadcaster = true;
                                            if (parts[0] == "moderator") isMod = true;
                                            if (parts[0] == "subscriber") isSub = true;
                                            if (parts[0] == "vip") isVip = true;
                                        }
                                    }
                                }
                            }
                            else if (tag.StartsWith("display-name="))
                            {
                                displayName = tag.Substring(13); // Remove "display-name="
                            }
                            else if (tag.StartsWith("color="))
                            {
                                color = tag.Substring(6); // Remove "color="
                            }
                            else if (tag.StartsWith("user-id="))
                            {
                                userId = tag.Substring(8); // Remove "user-id="
                            }
                            else if (tag.StartsWith("mod="))
                            {
                                if (tag == "mod=1") isMod = true;
                            }
                            else if (tag.StartsWith("subscriber="))
                            {
                                if (tag == "subscriber=1") isSub = true;
                            }
                            else if (tag.StartsWith("first-msg=1"))
                            {
                                badges["first-time-chatter"] = "1";
                            }
                        }
                    }
                }

                if (!string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(message))
                {
                    MessageReceived?.Invoke(this, new TwitchMessageEventArgs
                    {
                        Username = username,
                        DisplayName = displayName ?? username,
                        UserId = userId ?? "",
                        Message = message,
                        Color = color ?? "",
                        IsModerator = isMod,
                        IsSubscriber = isSub,
                        IsVip = isVip,
                        IsBroadcaster = isBroadcaster,
                        Badges = badges,
                        Channel = Channel
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to parse message: {Line}", line);
            }
        }
    }

    public void Disconnect()
    {
        _cts?.Cancel();
        _keepAliveTask?.Wait(TimeSpan.FromSeconds(2));
        _readTask?.Wait(TimeSpan.FromSeconds(2));
        Dispose();
        _logger.LogInformation("Disconnected from Twitch IRC WebSocket");
    }

    public void Dispose()
    {
        _cts?.Cancel();

        if (_webSocket?.State == WebSocketState.Open)
        {
            try
            {
                _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Client disconnect", CancellationToken.None)
                    .Wait(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error closing WebSocket gracefully");
            }
        }

        _webSocket?.Dispose();
        _cts?.Dispose();

        _webSocket = null;
        _cts = null;
    }
}

public class TwitchMessageEventArgs : EventArgs
{
    public string Username { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string UserId { get; init; } = "";
    public string Message { get; init; } = "";
    public string Channel { get; init; } = "";
    public string Color { get; init; } = "";
    public bool IsModerator { get; init; }
    public bool IsSubscriber { get; init; }
    public bool IsVip { get; init; }
    public bool IsBroadcaster { get; init; }
    public Dictionary<string, string> Badges { get; init; } = new();
}
