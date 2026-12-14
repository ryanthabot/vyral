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

    // Bounded sends (#526, cf. DeckServer's two-phase send #436): the
    // gate wait and the actual socket send carry SEPARATE bounds, the
    // wait bound shorter than the send bound so a lock-wait expiry is
    // reachable while the holder's send is still legitimately in
    // flight. Without them a holder stalled on a half-open socket (the
    // send neither completes nor faults) blocked every queued send
    // forever. The send bound is more generous than DeckServer's 2s
    // LAN bound because this socket is a WAN connection to Twitch.
    private static readonly TimeSpan SendGateWaitTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(5);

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

    // Set when an actual socket send faults/times out (#526, mirroring
    // DeckServer's _sendFailed): queued senders recheck it after
    // acquiring the gate and fail honestly instead of paying a second
    // stall writing to the faulted socket. Reset only when a new
    // socket is assigned in ConnectAsync. A gate-WAIT timeout never
    // sets this — lock-wait alone does not condemn the socket.
    private volatile bool _sendFailed;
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
            // A fresh socket gets a fresh send-fault slate (#526): the
            // previous socket's condemnation must not fail this one.
            _sendFailed = false;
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
    ///
    /// Both phases are bounded (#526, cf. DeckServer #436). Phase 1,
    /// the gate wait, is bounded by <see cref="SendGateWaitTimeout"/>
    /// linked with the connection lifetime token: a send that waited
    /// too long drops its frame (loudly, per #458) WITHOUT condemning
    /// the socket — the holder's own send judges the socket, never
    /// another sender's queue time. Phase 2, the actual socket send,
    /// gets a fresh <see cref="SendTimeout"/> measured from gate
    /// acquisition (queue time never consumes it), linked with the
    /// same lifetime token so shutdown/dispose still cancels promptly.
    /// A phase-2 fault or timeout condemns the socket
    /// (<see cref="CondemnFaultedSocket"/>) before the gate is
    /// released, so senders queued behind it fail at the recheck
    /// instead of paying a second stall.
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

        // Capture the lifetime token synchronously, before any await:
        // this API carries no per-call token, so the connection token
        // (cancelled by Dispose/Disconnect) is the caller token both
        // phases link against. Null when no connect ever ran (the
        // injected-socket tests) — the bounds below still apply.
        var lifetimeToken = _cts?.Token ?? CancellationToken.None;

        // Phase 1 (#526): bounded gate wait. Serialize sends (#492)
        // behind a wait that expires instead of hanging forever when
        // the holder stalls on a half-open socket. Expiry drops only
        // this frame and faults loudly; it never condemns the socket.
        var acquired = await _sendGate.WaitAsync(SendGateWaitTimeout, lifetimeToken);
        if (!acquired)
        {
            throw new TimeoutException("Timed out waiting to send to Twitch IRC.");
        }

        var sendCompleted = false;
        try
        {
            // Recheck after acquiring: the socket may have died (or been
            // disposed) while this send queued, or the holder's send may
            // have condemned it. Fail loudly rather than writing to a
            // dead socket — queued chat sends keep the #458
            // honest-failure contract.
            if (_sendFailed || webSocket.State != WebSocketState.Open)
            {
                throw new InvalidOperationException("Not connected to Twitch IRC.");
            }

            // Phase 2 (#526): the actual send, with a fresh budget from
            // gate acquisition, linked with the lifetime token.
            var bytes = Encoding.UTF8.GetBytes(message + "\r\n");
            using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
            sendCts.CancelAfter(SendTimeout);
            await webSocket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, sendCts.Token);
            sendCompleted = true;
            _lastMessageTime = DateTime.UtcNow;
        }
        finally
        {
            // Any exit without a completed send (fault, timeout, or the
            // recheck above) means this socket is faulted: condemn it
            // BEFORE releasing the gate so the next queued sender drops
            // its frame at the recheck instead of stalling again. The
            // fault itself still propagates untouched (#458) — this
            // finally only records the condemnation, it never swallows.
            if (!sendCompleted)
            {
                CondemnFaultedSocket(webSocket);
            }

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
    /// Marks the socket faulted after an actual send fault/timeout
    /// (#526) and aborts it best-effort, so the read loop ends (raising
    /// <see cref="Disconnected"/> for the reconnect path) instead of
    /// lingering on a half-open connection. Called from
    /// <see cref="SendRawAsync"/>'s finally BEFORE the gate is released,
    /// so queued senders observe the condemnation at their recheck.
    /// </summary>
    private void CondemnFaultedSocket(WebSocket socket)
    {
        _sendFailed = true;
        // Best-effort: the socket may already be disposed by a racing
        // Dispose; aborting here must never mask the original send fault.
        try { socket.Abort(); } catch { }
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
