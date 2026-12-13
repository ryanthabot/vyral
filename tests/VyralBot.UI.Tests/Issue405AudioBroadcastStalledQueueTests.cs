using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.EventBus;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #405 (follow-up from #401 review): pin the concurrent-broadcast
/// scenario #393 did not cover — two broadcasts racing on one STALLED
/// /audio-ws client, not a healthy one.
///
/// <para>PR #401 serialized sends per client with gate
/// <see cref="SemaphoreSlim"/>s plus an outstanding-send drop-frame, so a
/// healthy client can no longer be evicted by a send race. The held
/// question was the stalled twin: the first broadcast holds the gate in a
/// send that times out after 2s and evicts per #388 semantics; the second
/// is queued on the gate with no token. It must then recheck
/// membership/state, drop its frame without sending to the evicted
/// socket, and complete — no deadlock behind the gate, no second stall,
/// no send-to-evicted — while healthy clients in the same fan-outs are
/// unaffected and no gate entry leaks in the registry.</para>
///
/// <para>Behavioural test drives the real installed delegate, mirroring
/// the #380/#393 harnesses: a fake <see cref="WebSocket"/> injected into
/// the delegate's captured client dictionary whose send stalls until the
/// caller's token cancels it (the real-socket shape of a stalled peer,
/// as in #380's StallForever), plus a healthy recording fake. Runs in
/// the DisableParallelization
/// <see cref="SoundServiceBroadcasterCollectionDefinition"/> because the
/// broadcaster slot is process-wide static state.</para>
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue405AudioBroadcastStalledQueueTests
{
    private static readonly TimeSpan BroadcastBound = TimeSpan.FromSeconds(12);

    [Fact]
    public async Task ConcurrentBroadcasts_OnStalledClient_FirstTimesOutAndEvicts_SecondDropsFrameWithoutSending_HealthyUnaffected_NoGateLeak()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var logger = new CapturingLogger405<WebServerService>();
        var harness = CreateHarness(logger);
        ConcurrentDictionary<WebSocket, bool>? clients = null;
        ConcurrentDictionary<WebSocket, SemaphoreSlim>? gates = null;
        StalledFakeWebSocket405? stalled = null;
        HealthyFakeWebSocket405? healthy = null;
        try
        {
            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0");
            var broadcast = AudioWebSocketBroadcaster.BroadcastAsync;
            Assert.NotNull(broadcast);

            clients = GetAudioClients(broadcast!);
            gates = GetAudioSendGates(broadcast!);
            stalled = new StalledFakeWebSocket405();
            healthy = new HealthyFakeWebSocket405();
            clients[stalled] = true;
            clients[healthy] = true;

            // Stage deterministically (as in #393): invoke — do not await —
            // the first broadcast. It runs synchronously into the stalled
            // fake's SendAsync, which blocks until the broadcast's own 2s
            // token cancels it; the gate for the stalled socket is now held
            // by an outstanding (stalled) send. The healthy send in the
            // same fan-out completes synchronously.
            var firstBroadcast = broadcast!("vyral-405-first");
            Assert.True(stalled.FirstSendEntered.Task.IsCompleted,
                "first broadcast never started its send on the stalled client");
            Assert.Contains("vyral-405-first", healthy.Received);

            // The racing second broadcast, invoked synchronously so its
            // per-client work has staged by the time the call returns:
            // on the healthy client it sends immediately; on the stalled
            // client it queues on the per-client gate behind the first
            // broadcast's stalled send.
            var secondBroadcast = broadcast!("vyral-405-second");
            Assert.Contains("vyral-405-second", healthy.Received);

            // Both broadcasts must complete within the bound: the first
            // when its send times out (~2s) and evicts the stalled client,
            // the second via the post-gate membership recheck dropping
            // its frame. A gate deadlock or a second stalled send to the
            // evicted socket fails here (deadlock) or on SendCalls below.
            var all = Task.WhenAll(firstBroadcast, secondBroadcast);
            var winner = await Task.WhenAny(all, Task.Delay(BroadcastBound));
            Assert.True(winner == all,
                $"concurrent broadcasts to a stalled client did not complete within {BroadcastBound.TotalSeconds}s (status={all.Status})");
            await all; // must not fault because of the stall

            // #388 semantics for the first broadcast: the stalled send
            // carried a bounded token, timed out, was logged, and the
            // client was evicted exactly once (Abort+Dispose by the
            // removal winner).
            Assert.True(stalled.LastSendToken.CanBeCanceled,
                "stalled send carried CancellationToken.None (unbounded)");
            Assert.Contains(logger.Entries,
                e => e.Level == LogLevel.Warning
                     && e.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase));
            Assert.False(clients.ContainsKey(stalled),
                "timed-out stalled client was not evicted from the broadcast set");
            Assert.Equal(1, stalled.AbortCalls);
            Assert.Equal(1, stalled.DisposeCalls);
            Assert.NotEqual(WebSocketState.Open, stalled.State);

            // The queued second broadcast dropped its frame: it never
            // attempted a send to the (now evicted) stalled socket.
            Assert.Equal(1, stalled.SendCalls);

            // No permanent gate leak: the stalled client's gate entry is
            // gone from the registry once both broadcasts have drained.
            Assert.False(gates.ContainsKey(stalled),
                "send gate for the evicted stalled client leaked in the gate registry");

            // Healthy client in the same fan-outs unaffected: received
            // both frames, still connected, never torn down.
            Assert.True(clients.ContainsKey(healthy),
                "healthy client was evicted by a stalled client's timeout");
            Assert.Equal(0, healthy.AbortCalls);
            Assert.Equal(0, healthy.DisposeCalls);
            Assert.Equal(WebSocketState.Open, healthy.State);
            Assert.Equal(new[] { "vyral-405-first", "vyral-405-second" }, healthy.Received);

            // And the fan-out is healthy afterwards: a later broadcast
            // skips the evicted client (no new send, no resurrected gate
            // entry) and still delivers to the healthy client.
            await broadcast!("vyral-405-third").WaitAsync(BroadcastBound);
            Assert.Equal(1, stalled.SendCalls);
            Assert.False(clients.ContainsKey(stalled),
                "evicted stalled client was resurrected by a later broadcast");
            Assert.False(gates.ContainsKey(stalled),
                "later broadcast recreated a gate entry for the evicted stalled client");
            Assert.Contains("vyral-405-third", healthy.Received);
            Assert.True(clients.ContainsKey(healthy),
                "healthy client disappeared after a post-eviction broadcast");
        }
        finally
        {
            if (stalled != null)
            {
                stalled.Abort();
                clients?.TryRemove(stalled, out _);
                gates?.TryRemove(stalled, out _);
            }

            if (healthy != null)
            {
                healthy.Abort();
                clients?.TryRemove(healthy, out _);
                gates?.TryRemove(healthy, out _);
            }

            try { await harness.Server.StopAsync(); } catch { }
            harness.Server.Dispose();
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
        }
    }

    // ------------------------------------------------------------------
    // Harness / helpers (mirrors the #380/#393 harnesses)
    // ------------------------------------------------------------------

    private sealed record Harness405(WebServerService Server, EventBus Bus, ServiceProvider Provider);

    private static Harness405 CreateHarness(ILogger<WebServerService> logger)
    {
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();
        var server = new WebServerService(logger, provider);
        return new Harness405(server, eventBus, provider);
    }

    private static ConcurrentDictionary<WebSocket, bool> GetAudioClients(Func<string, Task> broadcast)
    {
        var target = broadcast.Target
            ?? throw new InvalidOperationException("broadcast delegate has no closure target");
        foreach (var field in target.GetType().GetFields(
                     BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (field.FieldType == typeof(ConcurrentDictionary<WebSocket, bool>)
                && field.GetValue(target) is ConcurrentDictionary<WebSocket, bool> clients)
            {
                return clients;
            }
        }

        throw new InvalidOperationException(
            "could not locate the audioClients dictionary in the broadcast delegate closure — update the #405 tests");
    }

    private static ConcurrentDictionary<WebSocket, SemaphoreSlim> GetAudioSendGates(Func<string, Task> broadcast)
    {
        var target = broadcast.Target
            ?? throw new InvalidOperationException("broadcast delegate has no closure target");
        foreach (var field in target.GetType().GetFields(
                     BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (field.FieldType == typeof(ConcurrentDictionary<WebSocket, SemaphoreSlim>)
                && field.GetValue(target) is ConcurrentDictionary<WebSocket, SemaphoreSlim> gates)
            {
                return gates;
            }
        }

        throw new InvalidOperationException(
            "could not locate the audioSendGates dictionary in the broadcast delegate closure — update the #405 tests");
    }

    /// <summary>
    /// An Open <see cref="WebSocket"/> whose send stalls forever until the
    /// caller's token cancels it — the #380 StallForever shape of a real
    /// stalled peer (the broadcast's 2s <c>CancellationTokenSource</c> is
    /// what ends the send). Counts every send attempt so a second
    /// broadcast that (incorrectly) sends to the evicted socket is
    /// observable, and tracks Abort/Dispose so eviction teardown is
    /// observable.
    /// </summary>
    private sealed class StalledFakeWebSocket405 : WebSocket
    {
        private int _sendCalls;
        private int _abortCalls;
        private int _disposeCalls;
        private WebSocketState _state = WebSocketState.Open;

        public TaskCompletionSource FirstSendEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken LastSendToken { get; private set; }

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
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ContinueWith(
                _ => new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _sendCalls);
            LastSendToken = cancellationToken;
            FirstSendEntered.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    /// <summary>
    /// A healthy Open socket whose sends record their payload and
    /// complete immediately.
    /// </summary>
    private sealed class HealthyFakeWebSocket405 : WebSocket
    {
        private int _abortCalls;
        private int _disposeCalls;
        private WebSocketState _state = WebSocketState.Open;
        private readonly object _receivedLock = new();
        private readonly List<string> _received = new();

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
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ContinueWith(
                _ => new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            var payload = buffer.Array == null
                ? string.Empty
                : Encoding.UTF8.GetString(buffer.Array, buffer.Offset, buffer.Count);
            lock (_receivedLock) { _received.Add(payload); }
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingLogger405<T> : ILogger<T>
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
