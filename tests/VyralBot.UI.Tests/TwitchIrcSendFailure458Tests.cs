using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Integrations.Twitch;
using VyralBot.UI.Services.VyralDeck;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #458 — <see cref="LightweightTwitchIrc.SendMessageAsync"/> silently
/// completed when the socket was not connected / not open, and
/// <c>SendRawAsync</c> swallowed every send fault, so
/// <c>TwitchService.SendMessageAsync</c> callers (mod notices, the deck
/// executor's chat-send) reported a message as sent when it never left the
/// socket.
///
/// Contract under test:
///  - chat-send path THROWS <see cref="InvalidOperationException"/> when not
///    connected, when the socket is not open, and when the send faults
///    (faults are wrapped, inner exception preserved);
///  - the happy path still sends (loopback WebSocket server receives the
///    PRIVMSG) — the fix must not over-throw;
///  - internal protocol sends (keep-alive PING, PONG reply) stay
///    best-effort and cannot fault their loops (source pins, since staging a
///    faulting-but-connected socket deterministically needs a network
///    failure mid-send);
///  - <c>TwitchService.SendMessageAsync</c> propagates the failure (no catch
///    around the delegate call — source pin);
///  - the deck executor reports ❌ (Ok=false) for a faulting Twitch send and
///    ✅ only when the send actually completes (DispatchProxy fake whose
///    IsConnected is true but whose send throws — the race shape).
/// </summary>
public class TwitchIrcSendFailure458Tests
{
    // ------------------------------------------------------------------
    // Behavioural: disconnected / not-open shapes (no network needed)
    // ------------------------------------------------------------------

    [Fact]
    public async Task SendMessageAsync_WhenNeverConnected_ThrowsInsteadOfCompleting()
    {
        using var irc = new LightweightTwitchIrc(NullLogger<LightweightTwitchIrc>.Instance);

        Assert.False(irc.IsConnected);

        // Pre-fix this completed successfully (the bug): the message was
        // dropped and every caller upstream reported ✅.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => irc.SendMessageAsync("hello chat"));
        Assert.Contains("Not connected", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendMessageAsync_WhenSocketExistsButNotOpen_Throws()
    {
        using var irc = new LightweightTwitchIrc(NullLogger<LightweightTwitchIrc>.Instance);
        // A socket object that was never connected: State == None, not Open.
        var socket = new ClientWebSocket();
        SetIrcField(irc, "_webSocket", socket);

        Assert.False(irc.IsConnected);
        Assert.NotEqual(WebSocketState.Open, socket.State);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => irc.SendMessageAsync("hello chat"));
    }

    [Fact]
    public async Task SendRawAsync_WhenSocketNotOpen_ThrowsInsteadOfReturningSilently()
    {
        using var irc = new LightweightTwitchIrc(NullLogger<LightweightTwitchIrc>.Instance);

        var sendRaw = typeof(LightweightTwitchIrc).GetMethod(
                "SendRawAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("SendRawAsync moved — update the #458 tests");

        var task = (Task)sendRaw.Invoke(irc, new object[] { "PRIVMSG #chan :hi" })!;

        // Pre-fix SendRawAsync returned normally when State != Open.
        await Assert.ThrowsAsync<InvalidOperationException>(() => task);
    }

    // ------------------------------------------------------------------
    // Behavioural: happy path over a loopback WebSocket server
    // ------------------------------------------------------------------

    [Fact]
    public async Task SendMessageAsync_WhenConnectedToLoopbackServer_DeliversPrivmsgWithoutThrowing()
    {
        var port = GetFreeLoopbackPort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        WebSocket? serverSocket = null;
        LightweightTwitchIrc? irc = null;
        try
        {
            // Start the server-side accept BEFORE connecting: the WebSocket
            // handshake (101 response) only completes once the server accepts,
            // so awaiting the client connect first would deadlock.
            var serverAcceptTask = Task.Run(async () =>
            {
                var context = await listener.GetContextAsync();
                return (await context.AcceptWebSocketAsync((string?)null)).WebSocket;
            });
            var clientSocket = new ClientWebSocket();
            using (var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                await clientSocket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), connectCts.Token);
            }

            serverSocket = await serverAcceptTask.WaitAsync(TimeSpan.FromSeconds(10));

            irc = new LightweightTwitchIrc(NullLogger<LightweightTwitchIrc>.Instance);
            SetIrcField(irc, "_webSocket", clientSocket);
            SetIrcProperty(irc, "Channel", "somechannel");

            Assert.True(irc.IsConnected);

            // Must complete without throwing (the fix must not over-throw).
            await irc.SendMessageAsync("hello chat");

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var buffer = new byte[4096];
            var received = new StringBuilder();
            while (received.ToString().IndexOf("\r\n", StringComparison.Ordinal) < 0)
            {
                var result = await serverSocket.ReceiveAsync(buffer, cts.Token);
                Assert.Equal(WebSocketMessageType.Text, result.MessageType);
                received.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                if (result.EndOfMessage)
                {
                    break;
                }
            }

            Assert.Contains("PRIVMSG #somechannel :hello chat", received.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            // Abort the server side first so the client's Dispose close-wait
            // does not stall on an unanswered close handshake.
            serverSocket?.Abort();
            serverSocket?.Dispose();
            irc?.Dispose();
            listener.Stop();
            listener.Close();
        }
    }

    // ------------------------------------------------------------------
    // Source pins: path separation + propagation (fault staging needs a
    // network failure mid-send, so the wrap/propagate shape is pinned)
    // ------------------------------------------------------------------

    private static string ReadIrcSource()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, "VyralBot/src/VyralBot.Integrations/Twitch/LightweightTwitchIrc.cs");
                if (File.Exists(candidate))
                {
                    return File.ReadAllText(candidate);
                }

                dir = dir.Parent;
            }
        }

        throw new InvalidOperationException(
            "Could not locate VyralBot/src/VyralBot.Integrations/Twitch/LightweightTwitchIrc.cs from " + AppContext.BaseDirectory);
    }

    private static string ExtractBody(string source, string signature, string nextSignature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Signature not found: {signature} — update the #458 tests.");
        var end = source.IndexOf(nextSignature, start, StringComparison.Ordinal);
        Assert.True(end > start, $"No following member after: {signature} — update the #458 tests.");
        return source[start..end];
    }

    [Fact]
    public void SendPaths_ChatSendThrows_ProtocolSendsStayBestEffort_SourcePin()
    {
        var source = ReadIrcSource();

        // Raw send: throws when not open, never catches-and-returns.
        var raw = ExtractBody(source, "private async Task SendRawAsync", "private async Task SendRawBestEffortAsync");
        Assert.Contains("throw new InvalidOperationException(\"Not connected to Twitch IRC.\")", raw);
        Assert.DoesNotContain("catch", raw);

        // Best-effort wrapper: the ONLY swallow left, and it logs.
        var bestEffort = ExtractBody(source, "private async Task SendRawBestEffortAsync", "public async Task SendMessageAsync");
        Assert.Contains("catch (Exception ex)", bestEffort);
        Assert.Contains("LogWarning", bestEffort);

        // Chat send: throws when disconnected and wraps send faults.
        var send = ExtractBody(source, "public async Task SendMessageAsync", "private async Task KeepAliveAsync");
        Assert.Contains("throw new InvalidOperationException(\"Not connected to Twitch IRC.\")", send);
        Assert.Contains("throw new InvalidOperationException(\"Failed to send message to Twitch chat.\", ex)", send);

        // Call-site separation: PING/PONG best-effort, handshake + PRIVMSG throwing.
        Assert.Contains("await SendRawBestEffortAsync(\"PING :tmi.twitch.tv\")", source);
        Assert.Contains("_ = SendRawBestEffortAsync($\"PONG {server}\")", source);
        Assert.Contains("await SendRawAsync($\"PASS oauth:{oauthToken}\")", source);
        Assert.Contains("await SendRawAsync($\"JOIN #{Channel}\")", source);
        Assert.Contains("await SendRawAsync($\"PRIVMSG #{Channel} :{message}\")", send);
    }

    [Fact]
    public void TwitchServiceSend_PropagatesIrcFailureWithoutCatching_SourcePin()
    {
        var source = ReadTwitchServiceSource();
        var body = ExtractBody(source, "public async Task SendMessageAsync(string message)", "#region Stream Management");

        Assert.Contains("await _client!.SendMessageAsync(message);", body);
        Assert.DoesNotContain("catch", body);
    }

    private static string ReadTwitchServiceSource()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, "VyralBot/src/VyralBot.Integrations/Twitch/TwitchService.cs");
                if (File.Exists(candidate))
                {
                    return File.ReadAllText(candidate);
                }

                dir = dir.Parent;
            }
        }

        throw new InvalidOperationException(
            "Could not locate VyralBot/src/VyralBot.Integrations/Twitch/TwitchService.cs from " + AppContext.BaseDirectory);
    }

    // ------------------------------------------------------------------
    // Deck executor: ❌ on faulting send, ✅ only on completed send
    // ------------------------------------------------------------------

    /// <summary>DispatchProxy fake: connected at the entry check, send faults
    /// (the #458 race shape) or completes, per <see cref="SendFaults"/>.</summary>
    public class TwitchSendHandler : DispatchProxy
    {
        public bool SendFaults { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod?.Name switch
            {
                "get_IsConnected" => true,
                "SendMessageAsync" => SendFaults
                    ? Task.FromException(new InvalidOperationException("Failed to send message to Twitch chat."))
                    : Task.CompletedTask,
                _ => throw new NotImplementedException(targetMethod?.Name),
            };
        }
    }

    private static (DeckActionExecutor Executor, TwitchSendHandler Handler, ServiceProvider Provider) CreateDeckExecutor(bool sendFaults)
    {
        var proxy = DispatchProxy.Create<ITwitchService, TwitchSendHandler>();
        var handler = (TwitchSendHandler)(object)proxy;
        handler.SendFaults = sendFaults;

        var services = new ServiceCollection();
        services.AddSingleton<ITwitchService>(proxy);
        var provider = services.BuildServiceProvider();
        var executor = new DeckActionExecutor(
            provider,
            NullLogger<DeckActionExecutor>.Instance,
            new ObsRemoteBridge(NullLogger<ObsRemoteBridge>.Instance));
        return (executor, handler, provider);
    }

    private static DeckButton ChatSendButton() => new()
    {
        Label = "Say hi",
        ActionType = DeckActionType.ChatSend,
        Param1 = "hello chat",
        Param2 = "twitch",
    };

    [Fact]
    public async Task DeckChatSend_WhenTwitchSendFaults_ReportsFailureNotSent()
    {
        var (executor, _, provider) = CreateDeckExecutor(sendFaults: true);
        using (provider)
        {
            var result = await executor.ExecuteAsync(ChatSendButton());

            Assert.False(result.Ok, $"Faulting Twitch send must report Ok=false, got Ok=true: '{result.Message}'");
            Assert.StartsWith("❌", result.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("✅ Sent", result.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task DeckChatSend_WhenTwitchSendCompletes_ReportsSent()
    {
        var (executor, _, provider) = CreateDeckExecutor(sendFaults: false);
        using (provider)
        {
            var result = await executor.ExecuteAsync(ChatSendButton());

            Assert.True(result.Ok, $"Completed Twitch send must report Ok=true, got Ok=false: '{result.Message}'");
            Assert.StartsWith("✅ Sent to Twitch", result.Message, StringComparison.Ordinal);
        }
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static void SetIrcField(LightweightTwitchIrc irc, string name, object? value)
    {
        var field = typeof(LightweightTwitchIrc).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"LightweightTwitchIrc.{name} moved — update the #458 tests");
        field.SetValue(irc, value);
    }

    private static void SetIrcProperty(LightweightTwitchIrc irc, string name, object? value)
    {
        var property = typeof(LightweightTwitchIrc).GetProperty(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"LightweightTwitchIrc.{name} moved — update the #458 tests");
        property.SetValue(irc, value);
    }

    private static int GetFreeLoopbackPort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }
}
