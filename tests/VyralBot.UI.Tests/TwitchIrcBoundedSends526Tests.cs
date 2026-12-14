using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Integrations.Twitch;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #526 — <see cref="LightweightTwitchIrc"/> sends serialize on the
/// per-socket <c>_sendGate</c> (#492), but neither the gate wait nor the
/// holder's socket send is bounded: <c>SendRawAsync</c> waits with no
/// token and sends with <c>CancellationToken.None</c>. If the gate holder
/// stalls on a half-open socket (the send neither completes nor faults),
/// every queued chat/protocol send waits indefinitely behind it.
///
/// Contract under test (the #436 two-phase bounded-send pattern):
///  - the gate WAIT is bounded: a queued send exceeding the bound drops
///    its frame without condemning the socket on lock-wait alone; a
///    queued chat send surfaces that honestly (<see cref="InvalidOperationException"/>,
///    #458 — it must never report success for a frame that never left),
///    while a queued protocol (best-effort) send completes silently;
///  - the holder's actual SEND is bounded by its own per-send timeout:
///    a stalled holder send faults honestly (wrapped for chat, logged
///    and swallowed for protocol) and queued sends behind it never get
///    written to the faulted socket;
///  - no deadlock: after the holder faults/releases, the gate is free
///    and later sends complete (honestly) instead of hanging.
///
/// Staging note: the fake socket's send stalls until its cancellation
/// token fires (or the socket is aborted/released), mirroring a real
/// <see cref="ClientWebSocket"/> send on a half-open connection and the
/// stalled-socket fakes of the #392/#436 DeckServer tests. Pre-fix the
/// production code passes the wait/send no token at all, so nothing can
/// ever cancel the stall and these tests fail by timing out their
/// <c>WaitAsync</c> bounds.
/// </summary>
public class TwitchIrcBoundedSends526Tests
{
    /// <summary>Overall bound each send must complete (fault or drop)
    /// within while the holder is stalled. Generous vs. any sane
    /// per-phase timeout (DeckServer uses 2s/phase), tight enough that
    /// an unbounded wait fails the test instead of hanging the suite.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task QueuedSends_WhenGateHolderStallsOnHalfOpenSocket_CompleteWithinBoundWithoutDeadlock()
    {
        var socket = new Stalled526Socket();
        using var irc = CreateIrcWithSocket(socket);
        try
        {
            // Holder goes in-flight and stalls inside the socket.
            var holder = irc.SendMessageAsync("holder-chat");
            await socket.FirstSendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Queued behind the holder: a chat send and a protocol PONG
            // (the two production caller shapes).
            var queuedChat = irc.SendMessageAsync("queued-chat");
            var queuedPong = InvokeBestEffort(irc, "PONG :tmi.twitch.tv");

            // Queued sends must be waiting on the gate, not in the socket.
            // (Both calls run synchronously up to the gate wait, and the
            // holder is already signalled inside the socket — no fixed
            // settling delay is needed, cf. the #228 guard.)
            Assert.Equal(1, socket.SendCount);
            Assert.False(holder.IsCompleted, "Holder must still be stalled inside the socket send.");

            // Everything must settle within the bound WITHOUT the holder
            // being released: the holder's own send times out and faults
            // honestly (#458 wrap), the queued chat send drops its frame
            // and faults honestly (never reported as sent), and the
            // queued protocol send drops its frame best-effort.
            // Pre-fix all three hang forever behind the stalled holder.
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => queuedChat.WaitAsync(Bound));

            var holderEx = await Assert.ThrowsAsync<InvalidOperationException>(
                () => holder.WaitAsync(Bound));
            Assert.Contains("Failed to send message", holderEx.Message, StringComparison.Ordinal);

            await queuedPong.WaitAsync(Bound);

            // Queued frames were dropped, never written to the socket —
            // in particular the queued sends did not pay a second stall
            // (or race a concurrent send) after the holder faulted.
            Assert.Equal(1, socket.SendCount);
            Assert.Equal(1, socket.MaxInFlight);
            Assert.DoesNotContain(socket.SentTexts,
                t => t.Contains("queued-chat", StringComparison.Ordinal));
            Assert.DoesNotContain(socket.SentTexts,
                t => t.Contains("PONG", StringComparison.Ordinal));

            // No deadlock / no leaked gate: a later send completes
            // (honestly faulting against the faulted socket) within the
            // bound instead of hanging behind the dead holder.
            var afterHolder = irc.SendMessageAsync("after-holder");
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => afterHolder.WaitAsync(Bound));
            Assert.Equal(1, socket.MaxInFlight);
        }
        finally
        {
            // Unblock the stalled fake send so a failing (pre-fix) run
            // cannot strand tasks in the test host.
            socket.ReleaseStall();
        }
    }

    [Fact]
    public async Task HolderSend_WhenSocketSendStalls_FaultsHonestlyWithinBoundAndReleasesGate()
    {
        var socket = new Stalled526Socket();
        using var irc = CreateIrcWithSocket(socket);
        try
        {
            var holder = irc.SendMessageAsync("holder-chat");
            await socket.FirstSendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // The holder's actual send is bounded by its own per-send
            // timeout and faults per #458 (wrapped InvalidOperationException
            // with the send fault preserved as the inner exception),
            // rather than awaiting the half-open socket forever.
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => holder.WaitAsync(Bound));
            Assert.Contains("Failed to send message", ex.Message, StringComparison.Ordinal);
            Assert.Equal(1, socket.SendCount);
            Assert.Equal(1, socket.MaxInFlight);

            // Gate released in the finally even on timeout: the next send
            // gets its own bounded, honest outcome instead of deadlocking.
            var next = irc.SendMessageAsync("next-chat");
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => next.WaitAsync(Bound));
            Assert.Equal(1, socket.MaxInFlight);
        }
        finally
        {
            socket.ReleaseStall();
        }
    }

    [Fact]
    public async Task QueuedChatSend_WhenHolderIsSlowButHealthy_DropsAtGateWaitBound_WithoutCondemningSocket()
    {
        // Holder staging (deterministic, no wall-clock race): the
        // holder's send blocks on a test gate that is released only
        // AFTER the queued send has provably dropped, and released
        // promptly (the drop happens at the 2s gate-wait bound, well
        // inside the holder's 5s per-send bound), so the holder's send
        // is slow-but-healthy — never faulted, never timed out. A
        // correct two-phase implementation drops the queued send on
        // lock-wait alone while the holder is still in flight, then the
        // holder completes normally. Pre-fix the queued send simply
        // waits for the (never-released) holder and never completes.
        var socket = new BlockedFirstSendSocket526();
        using var irc = CreateIrcWithSocket(socket);
        try
        {
            var holder = irc.SendMessageAsync("slow-holder");
            await socket.FirstSendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var queuedChat = irc.SendMessageAsync("queued-chat");

            // Poll (bounded) until the queued send settles on its own —
            // the holder is still blocked, so settling can only mean the
            // gate-wait bound expired and dropped it.
            var deadline = DateTime.UtcNow + Bound;
            while (!queuedChat.IsCompleted && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            Assert.True(queuedChat.IsCompleted,
                $"queued chat send did not drop within {Bound.TotalSeconds}s behind a blocked-but-healthy holder (status={queuedChat.Status})");

            // Must fault honestly (#458) without being sent, and must
            // have done so while the healthy holder is still in flight.
            await Assert.ThrowsAsync<InvalidOperationException>(() => queuedChat);
            Assert.False(holder.IsCompleted,
                "Queued send dropped only after the holder finished — it waited out the holder instead of expiring at the gate-wait bound.");
            Assert.Equal(1, socket.SendCount);
            Assert.Equal(WebSocketState.Open, socket.State);
            Assert.DoesNotContain(socket.SentTexts,
                t => t.Contains("queued-chat", StringComparison.Ordinal));

            // Release the healthy holder: its send completes normally…
            socket.ReleaseFirstSend();
            await holder.WaitAsync(Bound);
            Assert.Contains(socket.SentTexts,
                t => t.Contains("slow-holder", StringComparison.Ordinal));

            // …and the socket was NOT condemned by the queued send's
            // lock-wait drop: a later send goes through.
            await irc.SendMessageAsync("after-queued-drop").WaitAsync(Bound);
            Assert.Equal(2, socket.SendCount);
            Assert.Contains(socket.SentTexts,
                t => t.Contains("after-queued-drop", StringComparison.Ordinal));
            Assert.Equal(WebSocketState.Open, socket.State);
            Assert.Equal(1, socket.MaxInFlight);
        }
        finally
        {
            socket.ReleaseFirstSend();
            socket.ReleaseStall();
        }
    }

    // ------------------------------------------------------------------
    // Fakes + helpers (same injection shape as the #458/#492 tests:
    // ClientWebSocket is sealed, hence the abstract-type field).
    // ------------------------------------------------------------------

    /// <summary>An Open socket whose send stalls until the caller's
    /// cancellation token fires or the stall is released/aborted —
    /// a half-open connection that neither completes nor faults.
    /// Honours the token exactly like a real socket send.</summary>
    private sealed class Stalled526Socket : WebSocket
    {
        private readonly CancellationTokenSource _stallCts = new();
        private readonly ConcurrentQueue<string> _sentTexts = new();
        private int _inFlight;
        private int _maxInFlight;
        private int _sendCount;

        public TaskCompletionSource FirstSendEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public WebSocketState CurrentState { get; private set; } = WebSocketState.Open;

        public override WebSocketState State => CurrentState;
        public override string? SubProtocol => null;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;

        public int SendCount => Volatile.Read(ref _sendCount);
        public int MaxInFlight => Volatile.Read(ref _maxInFlight);
        public string[] SentTexts => _sentTexts.ToArray();

        /// <summary>Ends every stalled send (test cleanup / fault injection).</summary>
        public void ReleaseStall()
        {
            try { _stallCts.Cancel(); } catch (ObjectDisposedException) { }
        }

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
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stallCts.Token);
                await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token).ConfigureAwait(false);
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

        public override void Abort()
        {
            CurrentState = WebSocketState.Aborted;
            ReleaseStall();
        }

        public override void Dispose()
        {
            CurrentState = WebSocketState.Closed;
            ReleaseStall();
        }
    }

    /// <summary>An Open socket whose FIRST send blocks until
    /// <see cref="ReleaseFirstSend"/> (honouring the caller's token,
    /// like a real socket); later sends complete immediately.</summary>
    private sealed class BlockedFirstSendSocket526 : WebSocket
    {
        private readonly CancellationTokenSource _stallCts = new();
        private readonly TaskCompletionSource _releaseFirstSend = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentQueue<string> _sentTexts = new();
        private int _inFlight;
        private int _maxInFlight;
        private int _sendCount;

        public void ReleaseFirstSend() => _releaseFirstSend.TrySetResult();

        public TaskCompletionSource FirstSendEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public WebSocketState CurrentState { get; private set; } = WebSocketState.Open;

        public override WebSocketState State => CurrentState;
        public override string? SubProtocol => null;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;

        public int SendCount => Volatile.Read(ref _sendCount);
        public int MaxInFlight => Volatile.Read(ref _maxInFlight);
        public string[] SentTexts => _sentTexts.ToArray();

        public void ReleaseStall()
        {
            try { _stallCts.Cancel(); } catch (ObjectDisposedException) { }
        }

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _inFlight);
            int observed;
            do
            {
                observed = Volatile.Read(ref _maxInFlight);
                if (now <= observed) break;
            } while (Interlocked.CompareExchange(ref _maxInFlight, now, observed) != observed);

            var sendNumber = Interlocked.Increment(ref _sendCount);
            _sentTexts.Enqueue(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count));
            FirstSendEntered.TrySetResult();
            try
            {
                if (sendNumber == 1)
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stallCts.Token);
                    await _releaseFirstSend.Task.WaitAsync(linked.Token).ConfigureAwait(false);
                }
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

        public override void Abort()
        {
            CurrentState = WebSocketState.Aborted;
            ReleaseStall();
        }

        public override void Dispose()
        {
            CurrentState = WebSocketState.Closed;
            ReleaseStall();
        }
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
            ?? throw new InvalidOperationException("SendRawBestEffortAsync moved — update the #526 tests");
        return (Task)method.Invoke(irc, new object[] { message })!;
    }

    private static void SetIrcField(LightweightTwitchIrc irc, string name, object? value)
    {
        var field = typeof(LightweightTwitchIrc).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"LightweightTwitchIrc.{name} moved — update the #526 tests");
        field.SetValue(irc, value);
    }

    private static void SetIrcProperty(LightweightTwitchIrc irc, string name, object? value)
    {
        var property = typeof(LightweightTwitchIrc).GetProperty(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"LightweightTwitchIrc.{name} moved — update the #526 tests");
        property.SetValue(irc, value);
    }
}
