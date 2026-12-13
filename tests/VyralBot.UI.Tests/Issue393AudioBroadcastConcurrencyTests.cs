using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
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
/// Issue #393 (#388 regression): two broadcasts racing on one healthy
/// /audio-ws socket — the second <c>WebSocket.SendAsync</c> throws
/// <see cref="InvalidOperationException"/> ("already one outstanding
/// send") because nothing serializes broadcasts per client. The #388
/// generic catch treats that concurrency fault exactly like a dead
/// socket and permanently Abort+Disposes the healthy OBS browser-source
/// client. The frame loss from the race is acceptable; the permanent
/// eviction is not.
///
/// Behavioural tests drive the real installed delegate, mirroring the
/// #365/#380 harnesses: a fake <see cref="WebSocket"/> injected into the
/// delegate's captured client dictionary whose first send blocks on a
/// gate (a real socket with a send outstanding) and which — like a real
/// <see cref="WebSocket"/> — throws the outstanding-send
/// <see cref="InvalidOperationException"/> if a second send is attempted
/// concurrently, then succeeds normally once the first send completes.
/// Runs in the DisableParallelization
/// <see cref="SoundServiceBroadcasterCollectionDefinition"/> because
/// the broadcaster slot is process-wide static state.
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue393AudioBroadcastConcurrencyTests
{
    private static readonly TimeSpan BroadcastBound = TimeSpan.FromSeconds(12);

    [Fact]
    public async Task ConcurrentBroadcasts_OnOneHealthyClient_DoNotEvictIt_LaterBroadcastStillDelivers()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness(new CapturingLogger393<WebServerService>());
        ConcurrentDictionary<WebSocket, bool>? clients = null;
        ConcurrentFakeWebSocket393? healthy = null;
        try
        {
            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0");
            var broadcast = AudioWebSocketBroadcaster.BroadcastAsync;
            Assert.NotNull(broadcast);

            clients = GetAudioClients(broadcast!);
            healthy = new ConcurrentFakeWebSocket393();
            clients[healthy] = true;

            // Stage the race deterministically: invoke (do not await) the
            // first broadcast. The delegate runs synchronously into the
            // fake's first SendAsync, which blocks on the gate — one send
            // is now outstanding on this otherwise healthy socket, exactly
            // as a real socket mid-send under one broadcast.
            var firstBroadcast = broadcast!("vyral-393-first");
            Assert.True(healthy.FirstSendEntered.Task.IsCompleted,
                "first broadcast never started its send on the healthy client");

            // The racing second broadcast: nothing serializes it against
            // the outstanding first send, so its SendAsync attempt hits
            // the outstanding-send fault. Invoked synchronously, so on
            // the buggy code its eviction has already happened by the
            // time this call returns.
            var secondBroadcast = broadcast!("vyral-393-second");

            // Let the first send finish well inside its 2s bound.
            healthy.ReleaseFirstSend();

            var all = Task.WhenAll(firstBroadcast, secondBroadcast);
            var winner = await Task.WhenAny(all, Task.Delay(BroadcastBound));
            Assert.True(winner == all,
                $"racing broadcasts did not complete within {BroadcastBound.TotalSeconds}s (status={all.Status})");
            await all; // must not fault because of the race

            // The healthy client must NOT be permanently evicted for a
            // concurrency fault: still in the set, never aborted/disposed,
            // still Open.
            Assert.True(clients.ContainsKey(healthy),
                "healthy client was evicted because two broadcasts raced on its socket");
            Assert.Equal(0, healthy.AbortCalls);
            Assert.Equal(0, healthy.DisposeCalls);
            Assert.Equal(WebSocketState.Open, healthy.State);

            // The first frame was delivered; the racing second frame may
            // be delivered (serialized) or dropped — either is acceptable,
            // only the eviction is the bug.
            Assert.Contains("vyral-393-first", healthy.Received);

            // And it is still usable: a later broadcast delivers normally.
            await broadcast!("vyral-393-third").WaitAsync(BroadcastBound);
            Assert.Contains("vyral-393-third", healthy.Received);
            Assert.True(clients.ContainsKey(healthy),
                "healthy client disappeared after a post-race broadcast");
            Assert.Equal(WebSocketState.Open, healthy.State);
        }
        finally
        {
            if (healthy != null)
            {
                healthy.ReleaseFirstSend();
                healthy.Abort();
                clients?.TryRemove(healthy, out _);
            }

            try { await harness.Server.StopAsync(); } catch { }
            harness.Server.Dispose();
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
        }
    }

    [Fact]
    public async Task OutstandingSendFault_DropsFrameWithoutEvicting_AndLaterBroadcastDelivers()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness(new CapturingLogger393<WebServerService>());
        ConcurrentDictionary<WebSocket, bool>? clients = null;
        OutstandingOnceWebSocket393? healthy = null;
        try
        {
            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0");
            var broadcast = AudioWebSocketBroadcaster.BroadcastAsync;
            Assert.NotNull(broadcast);

            clients = GetAudioClients(broadcast!);
            healthy = new OutstandingOnceWebSocket393();
            clients[healthy] = true;

            // A single broadcast whose send hits the outstanding-send
            // concurrency fault (an outsider send raced it): the frame is
            // dropped, the broadcast does not fault, and the healthy
            // client is retained — not evicted like a dead socket.
            await broadcast!("vyral-393-raced").WaitAsync(BroadcastBound);
            Assert.True(clients.ContainsKey(healthy),
                "client was evicted for an outstanding-send concurrency fault");
            Assert.Equal(0, healthy.AbortCalls);
            Assert.Equal(0, healthy.DisposeCalls);
            Assert.Equal(WebSocketState.Open, healthy.State);

            // Still usable afterwards.
            await broadcast!("vyral-393-after").WaitAsync(BroadcastBound);
            Assert.Contains("vyral-393-after", healthy.Received);
        }
        finally
        {
            if (healthy != null)
            {
                healthy.Abort();
                clients?.TryRemove(healthy, out _);
            }

            try { await harness.Server.StopAsync(); } catch { }
            harness.Server.Dispose();
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
        }
    }

    // ------------------------------------------------------------------
    // Harness / helpers (mirrors the #365/#380 harnesses)
    // ------------------------------------------------------------------

    private sealed record Harness393(WebServerService Server, EventBus Bus, ServiceProvider Provider);

    private static Harness393 CreateHarness(ILogger<WebServerService> logger)
    {
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();
        var server = new WebServerService(logger, provider);
        return new Harness393(server, eventBus, provider);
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
            "could not locate the audioClients dictionary in the broadcast delegate closure — update the #393 tests");
    }

    /// <summary>
    /// A healthy Open socket with real <see cref="WebSocket"/> send
    /// semantics: while one send is outstanding, a concurrent send throws
    /// the outstanding-send <see cref="InvalidOperationException"/>. The
    /// first send blocks until <see cref="ReleaseFirstSend"/> (well inside
    /// the broadcast's 2s bound in these tests); later sends complete
    /// immediately and record their payload.
    /// </summary>
    private sealed class ConcurrentFakeWebSocket393 : WebSocket
    {
        private readonly TaskCompletionSource _releaseFirst =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _sendInFlight;
        private int _abortCalls;
        private int _disposeCalls;
        private WebSocketState _state = WebSocketState.Open;
        private readonly object _receivedLock = new();
        private readonly List<string> _received = new();

        public TaskCompletionSource FirstSendEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int AbortCalls => Volatile.Read(ref _abortCalls);
        public int DisposeCalls => Volatile.Read(ref _disposeCalls);

        public string[] Received
        {
            get { lock (_receivedLock) { return _received.ToArray(); } }
        }

        public void ReleaseFirstSend() => _releaseFirst.TrySetResult();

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

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            // Real-socket semantics: a second outstanding send faults.
            if (Interlocked.CompareExchange(ref _sendInFlight, 1, 0) != 0)
            {
                throw new InvalidOperationException(
                    "There is already one outstanding 'SendAsync' call for this WebSocket instance.");
            }

            try
            {
                var payload = buffer.Array == null
                    ? string.Empty
                    : Encoding.UTF8.GetString(buffer.Array, buffer.Offset, buffer.Count);
                FirstSendEntered.TrySetResult();
                await _releaseFirst.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                lock (_receivedLock) { _received.Add(payload); }
            }
            finally
            {
                Volatile.Write(ref _sendInFlight, 0);
            }
        }
    }

    /// <summary>
    /// A healthy Open socket whose first send faults with the
    /// outstanding-send <see cref="InvalidOperationException"/> (an
    /// outsider send raced the broadcast) and whose later sends succeed.
    /// </summary>
    private sealed class OutstandingOnceWebSocket393 : WebSocket
    {
        private int _sendCalls;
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
            if (Interlocked.Increment(ref _sendCalls) == 1)
            {
                return Task.FromException(new InvalidOperationException(
                    "There is already one outstanding 'SendAsync' call for this WebSocket instance."));
            }

            var payload = buffer.Array == null
                ? string.Empty
                : Encoding.UTF8.GetString(buffer.Array, buffer.Offset, buffer.Count);
            lock (_receivedLock) { _received.Add(payload); }
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingLogger393<T> : ILogger<T>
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
