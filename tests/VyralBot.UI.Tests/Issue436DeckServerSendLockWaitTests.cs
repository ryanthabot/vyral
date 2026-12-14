using System.Collections;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Integrations.StreamStatus;
using VyralBot.UI.Services.VyralDeck;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #436: <see cref="DeckServer"/> broadcast sends queue on the
/// per-client send lock, but the 2s per-send timeout covers BOTH the
/// lock wait and the socket send. A broadcast queued behind another
/// broadcast's send therefore has its budget consumed by the wait: when
/// it finally acquires the lock, its remaining budget can expire
/// mid-send even though every individual send is healthy and well
/// inside the bound — and the timeout path evicts the (healthy) client
/// permanently. Same defect class as /audio-ws #393 (fixed in #401:
/// per-client gates serialize sends, lock-wait does not consume the
/// send budget / drop-frame backstop, eviction only on an actual send
/// timeout or other fault).
/// </summary>
public class Issue436DeckServerSendLockWaitTests
{
    private static readonly TimeSpan BroadcastBound = TimeSpan.FromSeconds(12);

    // Each individual send is slow-but-healthy at ~1.2s — comfortably
    // inside the 2s per-send bound. Two concurrent broadcasts serialize
    // on the client's send lock, so the second waits ~1.2s before its
    // own 1.2s send even starts.
    private static readonly TimeSpan SlowHealthySendDelay = TimeSpan.FromMilliseconds(1200);

    [Fact]
    public async Task ConcurrentBroadcasts_OnSlowButHealthyClient_SecondDoesNotEvictItForLockWait()
    {
        var logger = new CapturingLogger436<DeckServer>();
        var harness = CreateServer(logger);
        var healthy = new SlowHealthyWebSocket436(SlowHealthySendDelay);
        Task? first = null;
        Task? second = null;
        try
        {
            AddClient(harness, healthy, "token-healthy", "HealthyPhone");
            Assert.Equal(1, harness.ClientCount);

            // First broadcast enters its (slow but healthy) send and
            // holds the per-client send lock.
            first = InvokeBroadcastAsync(harness, new { type = "state", marker = "vyral-436-first" });
            await WaitUntilAsync(() => healthy.SendCalls >= 1,
                "first broadcast to enter the healthy client's send (holding the send lock)");

            // Second broadcast queues on the send lock behind the first.
            second = InvokeBroadcastAsync(harness, new { type = "state", marker = "vyral-436-second" });

            var all = Task.WhenAll(first, second);
            var winner = await Task.WhenAny(all, Task.Delay(BroadcastBound));
            Assert.True(winner == all,
                $"concurrent broadcasts did not complete within {BroadcastBound.TotalSeconds}s (status={all.Status})");
            await all; // must not fault because of the queue

            // The healthy client must NOT be evicted because its second
            // broadcast spent its timeout budget waiting for the lock:
            // the timeout (if any) it should be judged on is its own
            // actual send, which completed well inside 2s.
            Assert.Equal(1, harness.ClientCount);
            Assert.Equal(0, healthy.AbortCalls);
            Assert.Equal(0, healthy.DisposeCalls);
            Assert.Equal(WebSocketState.Open, healthy.State);

            // Both frames delivered (serialized), and the client is
            // still usable: a later broadcast reaches it normally.
            Assert.Contains(healthy.Received, payload => payload.Contains("vyral-436-first"));
            Assert.Contains(healthy.Received, payload => payload.Contains("vyral-436-second"));

            await InvokeBroadcastAsync(harness, new { type = "state", marker = "vyral-436-third" })
                .WaitAsync(BroadcastBound);
            Assert.Contains(healthy.Received, payload => payload.Contains("vyral-436-third"));
            Assert.Equal(1, harness.ClientCount);
            Assert.Equal(WebSocketState.Open, healthy.State);
        }
        finally
        {
            healthy.Abort();
            if (first != null)
            {
                try { await first.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }

            if (second != null)
            {
                try { await second.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }

            harness.Dispose();
        }
    }

    [Fact]
    public async Task ConcurrentBroadcasts_OnStalledClient_FirstSendTimeoutEvicts_SecondCompletesWithinBound()
    {
        var logger = new CapturingLogger436<DeckServer>();
        var harness = CreateServer(logger);
        var stalled = new StalledWebSocket436();
        var healthy = new SlowHealthyWebSocket436(TimeSpan.FromMilliseconds(50));
        Task? first = null;
        Task? second = null;
        try
        {
            AddClient(harness, stalled, "token-stalled", "StalledPhone");
            AddClient(harness, healthy, "token-healthy", "HealthyPhone");
            Assert.Equal(2, harness.ClientCount);

            // First broadcast holds the stalled client's send lock in a
            // send that only ends when its own token cancels it.
            first = InvokeBroadcastAsync(harness, new { type = "state", marker = "vyral-436-stalled-first" });
            await WaitUntilAsync(() => stalled.SendCalls >= 1,
                "first broadcast to enter the stalled send (holding the send lock)");

            // Second broadcast queues on the stalled client's lock.
            second = InvokeBroadcastAsync(harness, new { type = "state", marker = "vyral-436-stalled-second" });

            var all = Task.WhenAll(first, second);
            var winner = await Task.WhenAny(all, Task.Delay(BroadcastBound));
            Assert.True(winner == all,
                $"concurrent broadcasts to a stalled client did not complete within {BroadcastBound.TotalSeconds}s (status={all.Status})");
            await all; // must not fault because of the stall

            // #392 semantics preserved: the ACTUAL send timed out, so
            // the stalled client is evicted exactly once and the
            // healthy client in the same fan-outs is unaffected.
            Assert.Equal(1, harness.ClientCount);
            Assert.True(stalled.AbortCalls + stalled.DisposeCalls >= 1,
                "stalled client whose actual send timed out was not evicted");

            // The queued second broadcast dropped its frame: it never
            // attempted a send to the (now evicted) stalled socket —
            // no second stall paid on the dead client (#405 shape).
            Assert.Equal(1, stalled.SendCalls);
            Assert.NotEqual(WebSocketState.Open, stalled.State);
            Assert.Contains(healthy.Received, payload => payload.Contains("vyral-436-stalled-first"));
            Assert.Contains(healthy.Received, payload => payload.Contains("vyral-436-stalled-second"));
            Assert.Equal(WebSocketState.Open, healthy.State);
        }
        finally
        {
            stalled.Abort();
            healthy.Abort();
            if (first != null)
            {
                try { await first.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }

            if (second != null)
            {
                try { await second.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }

            harness.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // Harness / reflection helpers (same injection shape as #392/#402:
    // DeckServer's client set, connection type and broadcast are private).
    // ------------------------------------------------------------------

    private static DeckServer CreateServer(ILogger<DeckServer> logger)
    {
        var data = new IntegrationWave8DataService();
        var pairing = new DeckPairingStore(data, NullLogger<DeckPairingStore>.Instance);
        var layout = new DeckLayoutStore(data, NullLogger<DeckLayoutStore>.Instance);
        var provider = new ServiceCollection().BuildServiceProvider();
        var obs = new ObsRemoteBridge(NullLogger<ObsRemoteBridge>.Instance);
        var executor = new DeckActionExecutor(provider, NullLogger<DeckActionExecutor>.Instance, obs);
        var live = new StreamLiveRegistry();
        return new DeckServer(logger, pairing, layout, executor, live, provider);
    }

    private static void AddClient(DeckServer server, WebSocket socket, string token, string deviceName)
    {
        var connectionType = typeof(DeckServer).GetNestedType(
            "DeckClientConnection", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("DeckClientConnection nested type not found — update the #436 tests");
        var ctor = connectionType.GetConstructor(
                       BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                       binder: null,
                       types: [typeof(WebSocket), typeof(string), typeof(string)],
                       modifiers: null)
            ?? throw new InvalidOperationException("DeckClientConnection constructor not found — update the #436 tests");
        var connection = ctor.Invoke([socket, token, deviceName]);

        var clientsField = typeof(DeckServer).GetField("_clients", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_clients field not found — update the #436 tests");
        var clients = (IDictionary)(clientsField.GetValue(server)
            ?? throw new InvalidOperationException("_clients was null"));
        clients[connection] = (byte)0;
    }

    private static Task InvokeBroadcastAsync(DeckServer server, object payload)
    {
        var method = typeof(DeckServer).GetMethod(
            "BroadcastAsync", BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null, types: [typeof(object)], modifiers: null)
            ?? throw new InvalidOperationException("BroadcastAsync(object) not found — update the #436 tests");
        return (Task)(method.Invoke(server, [payload])
            ?? throw new InvalidOperationException("BroadcastAsync returned null"));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out waiting for {what}.");
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// An Open socket whose every send takes a fixed healthy duration
    /// (respecting the caller's cancellation token, like a real socket)
    /// and then records the payload.
    /// </summary>
    private sealed class SlowHealthyWebSocket436(TimeSpan sendDelay) : WebSocket
    {
        private int _sendCalls;
        private int _abortCalls;
        private int _disposeCalls;
        private WebSocketState _state = WebSocketState.Open;
        private readonly CancellationTokenSource _abortCts = new();
        private readonly object _receivedLock = new();
        private readonly List<string> _received = new();

        public int SendCalls => Volatile.Read(ref _sendCalls);
        public int AbortCalls => Volatile.Read(ref _abortCalls);
        public int DisposeCalls => Volatile.Read(ref _disposeCalls);

        public string[] Received
        {
            get { lock (_receivedLock) { return _received.ToArray(); } }
        }

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort()
        {
            Interlocked.Increment(ref _abortCalls);
            _state = WebSocketState.Aborted;
            try { _abortCts.Cancel(); } catch { }
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override void Dispose()
        {
            Interlocked.Increment(ref _disposeCalls);
            _state = WebSocketState.Closed;
            try { _abortCts.Cancel(); } catch { }
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ContinueWith(
                _ => new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _sendCalls);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _abortCts.Token);
            await Task.Delay(sendDelay, linked.Token).ConfigureAwait(false);
            var payload = buffer.Array == null
                ? string.Empty
                : Encoding.UTF8.GetString(buffer.Array, buffer.Offset, buffer.Count);
            lock (_receivedLock) { _received.Add(payload); }
        }
    }

    /// <summary>An Open socket whose send stalls until its token cancels it (or it is aborted).</summary>
    private sealed class StalledWebSocket436 : WebSocket
    {
        private int _sendCalls;
        private int _abortCalls;
        private int _disposeCalls;
        private WebSocketState _state = WebSocketState.Open;
        private readonly CancellationTokenSource _abortCts = new();

        public int SendCalls => Volatile.Read(ref _sendCalls);
        public int AbortCalls => Volatile.Read(ref _abortCalls);
        public int DisposeCalls => Volatile.Read(ref _disposeCalls);

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort()
        {
            Interlocked.Increment(ref _abortCalls);
            _state = WebSocketState.Aborted;
            try { _abortCts.Cancel(); } catch { }
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override void Dispose()
        {
            Interlocked.Increment(ref _disposeCalls);
            _state = WebSocketState.Closed;
            try { _abortCts.Cancel(); } catch { }
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ContinueWith(
                _ => new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _sendCalls);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _abortCts.Token);
            await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token).ConfigureAwait(false);
        }
    }

    private sealed class CapturingLogger436<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public IReadOnlyCollection<(LogLevel Level, string Message, Exception? Exception)> Entries
            => _entries.ToArray();

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _entries.Enqueue((logLevel, formatter(state, exception), exception));

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }
}
