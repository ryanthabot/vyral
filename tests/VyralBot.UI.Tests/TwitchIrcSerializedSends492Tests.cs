using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Integrations.Twitch;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #492 — follow-ups from the PR #483 review of the #458 honest-failure
/// fix:
///
///  1. <see cref="LightweightTwitchIrc.SendRawAsync"/> issued
///     <c>WebSocket.SendAsync</c> with no serialization. A WebSocket allows
///     only ONE outstanding send, and the IRC client has concurrent send
///     callers: chat sends (<c>SendMessageAsync</c> from commands, decks,
///     workflows, mod notices — freely concurrent), the keep-alive PING
///     loop, and fire-and-forget PONG replies from the read loop. Racing
///     sends fault the loser with "already one outstanding SendAsync" —
///     for a chat send that lost (or won) the race the caller sees a bogus
///     failure, and frames can interleave. Contract under test: all sends
///     serialize behind one per-socket gate (cf. the /audio-ws per-client
///     gate in WebServerService and DeckServer's send lock, #401/#436),
///     and a send that queued rechecks socket openness after acquiring
///     the gate instead of sending on a socket that died while it waited.
///
///  2. The shipped in-app docs (VyralBot/AppDocs/platforms/twitch.md) must
///     describe the #458 send-failure semantics — chat sends throw/report
///     failure honestly, protocol traffic (keep-alive PING, PONG) stays
///     best-effort — matching the VyralBot/docs wording. Pre-fix the
///     AppDocs page never mentions send failure at all.
///
/// Staging note: the concurrency tests inject a ClientWebSocket subclass
/// whose SendAsync blocks in-flight and records how many sends were ever
/// concurrently outstanding, making the race deterministic (no network
/// timing involved).
/// </summary>
public class TwitchIrcSerializedSends492Tests
{
    /// <summary>Detection window for a (buggy) concurrent send to enter the
    /// fake socket. Post-fix the queued sends sit on the gate, so nothing
    /// can enter during this window.</summary>
    private static readonly TimeSpan DetectionWindow = TimeSpan.FromMilliseconds(300);

    // ------------------------------------------------------------------
    // Behavioural: concurrent chat + protocol sends serialize
    // ------------------------------------------------------------------

    [Fact]
    public async Task ConcurrentChatAndProtocolSends_SerializeOnSingleOutstandingSend()
    {
        var socket = new BlockingFakeSocket();
        using var irc = CreateIrcWithSocket(socket);
        try
        {
            // First chat send goes in-flight and blocks inside the socket.
            var firstChat = irc.SendMessageAsync("first-chat");
            await socket.FirstSendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Concurrent callers, exactly the production shapes: more chat
            // sends plus a protocol PONG (read-loop fire-and-forget shape).
            var secondChat = irc.SendMessageAsync("second-chat");
            var pong = InvokeBestEffort(irc, "PONG :tmi.twitch.tv");
            var thirdChat = irc.SendMessageAsync("third-chat");

            await Task.Delay(DetectionWindow);

            // Pre-fix every send entered the socket at once (the bug):
            // SendCount climbs to 4 and MaxInFlight > 1.
            Assert.Equal(1, socket.SendCount);
            Assert.Equal(1, socket.MaxInFlight);
            Assert.False(secondChat.IsCompleted, "Second chat send must queue behind the outstanding send, not race it.");
            Assert.False(pong.IsCompleted, "Protocol PONG must queue behind the outstanding send, not race it.");
            Assert.False(thirdChat.IsCompleted, "Third chat send must queue behind the outstanding send, not race it.");

            socket.ReleaseAll();

            // Every send completes honestly — none faults with the
            // concurrent-send InvalidOperationException.
            await Task.WhenAll(firstChat, secondChat, pong, thirdChat)
                .WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(4, socket.SendCount);
            Assert.Equal(1, socket.MaxInFlight);
            var sent = socket.SentTexts;
            Assert.Contains(sent, t => t.Contains("PRIVMSG #somechannel :first-chat", StringComparison.Ordinal));
            Assert.Contains(sent, t => t.Contains("PRIVMSG #somechannel :second-chat", StringComparison.Ordinal));
            Assert.Contains(sent, t => t.Contains("PRIVMSG #somechannel :third-chat", StringComparison.Ordinal));
            Assert.Contains(sent, t => t.Contains("PONG :tmi.twitch.tv", StringComparison.Ordinal));
        }
        finally
        {
            socket.ReleaseAll();
        }
    }

    [Fact]
    public async Task QueuedChatSend_WhenSocketClosesWhileQueued_ThrowsAndNeverSends()
    {
        var socket = new BlockingFakeSocket();
        using var irc = CreateIrcWithSocket(socket);
        try
        {
            var firstChat = irc.SendMessageAsync("first-chat");
            await socket.FirstSendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var queuedChat = irc.SendMessageAsync("queued-chat");
            await Task.Delay(DetectionWindow);

            // The queued send must be waiting on the gate, not in the socket.
            Assert.Equal(1, socket.SendCount);

            // Socket dies while the second send is queued; releasing the
            // first send lets the queued one acquire the gate — it must
            // recheck openness and fail honestly instead of sending.
            socket.CurrentState = WebSocketState.Closed;
            socket.ReleaseAll();

            await firstChat.WaitAsync(TimeSpan.FromSeconds(10));

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => queuedChat.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Contains("Not connected", ex.Message, StringComparison.Ordinal);
            Assert.Equal(1, socket.SendCount);
            Assert.DoesNotContain(socket.SentTexts,
                t => t.Contains("queued-chat", StringComparison.Ordinal));
        }
        finally
        {
            socket.ReleaseAll();
        }
    }

    [Fact]
    public async Task QueuedProtocolSend_WhenSocketClosesWhileQueued_StaysBestEffortAndNeverSends()
    {
        var socket = new BlockingFakeSocket();
        using var irc = CreateIrcWithSocket(socket);
        try
        {
            var firstChat = irc.SendMessageAsync("first-chat");
            await socket.FirstSendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var queuedPong = InvokeBestEffort(irc, "PONG :tmi.twitch.tv");
            await Task.Delay(DetectionWindow);

            Assert.Equal(1, socket.SendCount);

            socket.CurrentState = WebSocketState.Closed;
            socket.ReleaseAll();

            await firstChat.WaitAsync(TimeSpan.FromSeconds(10));

            // Best-effort (#458): completes silently, sends nothing.
            await queuedPong.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, socket.SendCount);
        }
        finally
        {
            socket.ReleaseAll();
        }
    }

    // ------------------------------------------------------------------
    // Source pin: gate + post-acquire recheck in SendRawAsync
    // ------------------------------------------------------------------

    [Fact]
    public void SendRawAsync_SerializesBehindGateAndRechecksAfterAcquiring_SourcePin()
    {
        var source = ReadRepoFile("VyralBot/src/VyralBot.Integrations/Twitch/LightweightTwitchIrc.cs");
        var raw = ExtractBody(source, "private async Task SendRawAsync", "private async Task SendRawBestEffortAsync");

        Assert.Contains("SemaphoreSlim _sendGate", source);
        Assert.Contains("_sendGate.WaitAsync", raw);
        Assert.Contains("finally", raw);
        Assert.Contains("_sendGate.Release()", raw);

        var waitIndex = raw.IndexOf("_sendGate.WaitAsync", StringComparison.Ordinal);
        var sendIndex = raw.IndexOf("webSocket.SendAsync", StringComparison.Ordinal);
        Assert.True(waitIndex >= 0 && sendIndex > waitIndex,
            "SendRawAsync must acquire the send gate before issuing WebSocket.SendAsync.");

        // The not-open throw must appear (at least) twice: the pre-gate
        // fast fail and the post-acquire recheck for queued sends.
        var throws = raw.Split("throw new InvalidOperationException(\"Not connected to Twitch IRC.\")").Length - 1;
        Assert.True(throws >= 2,
            $"SendRawAsync must recheck socket openness after acquiring the gate (found {throws} not-connected throw(s)).");
    }

    // ------------------------------------------------------------------
    // Docs pin: shipped AppDocs Twitch page mirrors #458 semantics
    // ------------------------------------------------------------------

    [Fact]
    public void AppDocsTwitchPage_DescribesSendFailureSemantics()
    {
        var docs = ReadRepoFile("VyralBot/AppDocs/platforms/twitch.md");

        // Chat sends surface failure honestly (never reported as sent).
        Assert.Contains("InvalidOperationException", docs, StringComparison.Ordinal);
        // Protocol traffic stays best-effort.
        Assert.Contains("best-effort", docs, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("PONG", docs, StringComparison.Ordinal);
        Assert.Contains("PING", docs, StringComparison.Ordinal);
        // Sends serialize on the one socket.
        Assert.Contains("serial", docs, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------
    // Fakes + helpers
    // ------------------------------------------------------------------

    /// <summary>WebSocket whose SendAsync blocks until released and
    /// records concurrency + payloads deterministically. (ClientWebSocket
    /// is sealed, hence the abstract-type field in production code.)</summary>
    private sealed class BlockingFakeSocket : WebSocket
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentQueue<string> _sentTexts = new();
        private int _inFlight;
        private int _maxInFlight;
        private int _sendCount;

        public TaskCompletionSource FirstSendEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public WebSocketState CurrentState { get; set; } = WebSocketState.Open;

        public override WebSocketState State => CurrentState;
        public override string? SubProtocol => null;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;

        public int SendCount => Volatile.Read(ref _sendCount);
        public int MaxInFlight => Volatile.Read(ref _maxInFlight);
        public string[] SentTexts => _sentTexts.ToArray();

        public void ReleaseAll() => _release.TrySetResult();

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _inFlight);
            int observed;
            do
            {
                observed = Volatile.Read(ref _maxInFlight);
                if (now <= observed) break;
            } while (Interlocked.CompareExchange(ref _maxInFlight, now, observed) != observed);

            Interlocked.Increment(ref _sendCount);
            _sentTexts.Enqueue(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count));
            FirstSendEntered.TrySetResult();
            try
            {
                await _release.Task.ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            CurrentState = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            CurrentState = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override void Abort() => CurrentState = WebSocketState.Aborted;

        public override void Dispose() => CurrentState = WebSocketState.Closed;
    }

    private static LightweightTwitchIrc CreateIrcWithSocket(WebSocket socket)
    {
        var irc = new LightweightTwitchIrc(NullLogger<LightweightTwitchIrc>.Instance);
        SetIrcField(irc, "_webSocket", socket);
        SetIrcProperty(irc, "Channel", "somechannel");
        return irc;
    }

    private static Task InvokeBestEffort(LightweightTwitchIrc irc, string message)
    {
        var method = typeof(LightweightTwitchIrc).GetMethod(
                "SendRawBestEffortAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("SendRawBestEffortAsync moved — update the #492 tests");
        return (Task)method.Invoke(irc, new object[] { message })!;
    }

    private static void SetIrcField(LightweightTwitchIrc irc, string name, object? value)
    {
        var field = typeof(LightweightTwitchIrc).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"LightweightTwitchIrc.{name} moved — update the #492 tests");
        field.SetValue(irc, value);
    }

    private static void SetIrcProperty(LightweightTwitchIrc irc, string name, object? value)
    {
        var property = typeof(LightweightTwitchIrc).GetProperty(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"LightweightTwitchIrc.{name} moved — update the #492 tests");
        property.SetValue(irc, value);
    }

    private static string ReadRepoFile(string relativePath)
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, relativePath);
                if (File.Exists(candidate))
                {
                    return File.ReadAllText(candidate);
                }

                dir = dir.Parent;
            }
        }

        throw new InvalidOperationException(
            $"Could not locate {relativePath} from {AppContext.BaseDirectory}");
    }

    private static string ExtractBody(string source, string signature, string nextSignature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Signature not found: {signature} — update the #492 tests.");
        var end = source.IndexOf(nextSignature, start, StringComparison.Ordinal);
        Assert.True(end > start, $"No following member after: {signature} — update the #492 tests.");
        return source[start..end];
    }
}
