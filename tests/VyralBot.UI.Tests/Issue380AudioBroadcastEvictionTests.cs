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
/// Issue #380 (follow-up from #365): the bounded per-client /audio-ws
/// sends log and continue on timeout/fault, but the dead socket stayed
/// in the broadcast set, so every later broadcast paid the full 2s
/// stall for that client again. A client whose send times out or faults
/// must be evicted (removed from the broadcast set, socket closed on a
/// best-effort basis) so subsequent broadcasts skip it immediately,
/// while healthy clients stay unaffected. Eviction under concurrent
/// broadcasts must be safe, and an evicted client must not come back.
///
/// Behavioural tests drive the real installed delegate, mirroring the
/// #365 harness: a real healthy <see cref="ClientWebSocket"/> where a
/// real receiver matters, plus fake <see cref="WebSocket"/>s injected
/// into the delegate's captured client dictionary whose sends stall,
/// fault, or succeed. Runs in the DisableParallelization
/// <see cref="SoundServiceBroadcasterCollectionDefinition"/> because
/// the broadcaster slot is process-wide static state.
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue380AudioBroadcastEvictionTests
{
    private static readonly TimeSpan BroadcastBound = TimeSpan.FromSeconds(12);

    [Fact]
    public async Task StalledClient_IsEvictedAfterFirstTimeout_SecondBroadcastSkipsItAndCompletesFast()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var logger = new CapturingLogger380<WebServerService>();
        var harness = CreateHarness(logger);
        ClientWebSocket? healthy = null;
        ConcurrentDictionary<WebSocket, bool>? clients = null;
        FakeWebSocket380? stalled = null;
        try
        {
            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0");
            var port = harness.Server.Port;
            Assert.True(port > 0, $"server reports Port={port}");
            var broadcast = AudioWebSocketBroadcaster.BroadcastAsync;
            Assert.NotNull(broadcast);

            healthy = await ConnectAudioClientAsync(port);
            await WaitUntilAsync(
                () => AudioWebSocketBroadcaster.ConnectedClientCount == 1,
                "healthy audio client to join the broadcast set");

            clients = GetAudioClients(broadcast!);
            stalled = new FakeWebSocket380(FakeSendMode380.StallForever);
            clients[stalled] = true;

            // First broadcast: pays the bounded 2s stall once, healthy
            // client still receives, and the stall is logged.
            var firstReceive = ReceiveTextAsync(healthy);
            await broadcast!("vyral-380-first").WaitAsync(BroadcastBound);
            Assert.Equal("vyral-380-first",
                await firstReceive.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Equal(1, stalled.SendCalls);
            Assert.Contains(logger.Entries,
                e => e.Level == LogLevel.Warning
                     && e.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase));

            // Eviction: gone from the broadcast set, socket torn down
            // best-effort (not left Open for the next broadcast).
            Assert.False(clients.ContainsKey(stalled),
                "timed-out client was not evicted from the broadcast set");
            Assert.True(stalled.AbortCalls + stalled.DisposeCalls + stalled.CloseCalls >= 1,
                "evicted client socket was not closed/aborted/disposed (best-effort)");
            Assert.NotEqual(WebSocketState.Open, stalled.State);

            // Second broadcast: must not attempt a send to the evicted
            // client, while the healthy client still receives. The
            // SendCalls count below is the behavioural proof (#397) — the
            // old <1.5s elapsed pin flaked under full-suite parallel load
            // even when eviction worked, since scheduling delays alone can
            // exceed it; no send attempt to the stalled socket IS "no
            // second stall". (The 12s BroadcastBound above still caps hangs.)
            var secondReceive = ReceiveTextAsync(healthy);
            await broadcast!("vyral-380-second").WaitAsync(BroadcastBound);
            Assert.Equal("vyral-380-second",
                await secondReceive.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Equal(1, stalled.SendCalls);

            // Not resurrected: a third broadcast still skips it and the
            // healthy client is unaffected throughout.
            var thirdReceive = ReceiveTextAsync(healthy);
            await broadcast!("vyral-380-third").WaitAsync(BroadcastBound);
            Assert.Equal("vyral-380-third",
                await thirdReceive.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Equal(1, stalled.SendCalls);
            Assert.False(clients.ContainsKey(stalled),
                "evicted client reappeared in the broadcast set");
        }
        finally
        {
            if (stalled != null)
            {
                stalled.Abort();
                clients?.TryRemove(stalled, out _);
            }

            healthy?.Dispose();
            try { await harness.Server.StopAsync(); } catch { }
            harness.Server.Dispose();
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
        }
    }

    [Fact]
    public async Task FaultingClient_IsEvictedAfterFirstFault_SecondBroadcastDoesNotRetry()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness(new CapturingLogger380<WebServerService>());
        ConcurrentDictionary<WebSocket, bool>? clients = null;
        FakeWebSocket380? faulting = null;
        FakeWebSocket380? healthy = null;
        try
        {
            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0");
            var broadcast = AudioWebSocketBroadcaster.BroadcastAsync;
            Assert.NotNull(broadcast);

            clients = GetAudioClients(broadcast!);
            faulting = new FakeWebSocket380(FakeSendMode380.Fault);
            healthy = new FakeWebSocket380(FakeSendMode380.Healthy);
            clients[faulting] = true;
            clients[healthy] = true;

            await broadcast!("vyral-380-fault-1").WaitAsync(BroadcastBound);
            Assert.Equal(1, faulting.SendCalls);
            Assert.Equal(1, healthy.SendCalls);
            Assert.False(clients.ContainsKey(faulting),
                "faulting client was not evicted from the broadcast set");
            Assert.True(faulting.AbortCalls + faulting.DisposeCalls + faulting.CloseCalls >= 1,
                "evicted faulting socket was not closed/aborted/disposed (best-effort)");

            await broadcast!("vyral-380-fault-2").WaitAsync(BroadcastBound);
            Assert.Equal(1, faulting.SendCalls);
            Assert.Equal(2, healthy.SendCalls);
            Assert.Equal(new[] { "vyral-380-fault-1", "vyral-380-fault-2" }, healthy.Received);
            Assert.True(clients.ContainsKey(healthy),
                "healthy client must survive another client's eviction");
        }
        finally
        {
            if (faulting != null)
            {
                faulting.Abort();
                clients?.TryRemove(faulting, out _);
            }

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

    [Fact]
    public async Task ConcurrentBroadcasts_EvictingSameStalledClient_AreSafeAndEvictOnce()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness(new CapturingLogger380<WebServerService>());
        ConcurrentDictionary<WebSocket, bool>? clients = null;
        FakeWebSocket380? stalled = null;
        FakeWebSocket380? healthy = null;
        try
        {
            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0");
            var broadcast = AudioWebSocketBroadcaster.BroadcastAsync;
            Assert.NotNull(broadcast);

            clients = GetAudioClients(broadcast!);
            stalled = new FakeWebSocket380(FakeSendMode380.StallForever);
            healthy = new FakeWebSocket380(FakeSendMode380.Healthy);
            clients[stalled] = true;
            clients[healthy] = true;

            // Fire several broadcasts concurrently so multiple fan-outs
            // time out on the same socket at roughly the same moment
            // and race to evict it. No collection-modified fault, no
            // broadcast fault, and exactly one eviction teardown.
            var broadcastTasks = new List<Task>();
            for (var i = 0; i < 6; i++)
            {
                var message = $"vyral-380-concurrent-{i}";
                broadcastTasks.Add(Task.Run(() => broadcast!(message)));
            }

            var all = Task.WhenAll(broadcastTasks);
            var winner = await Task.WhenAny(all, Task.Delay(BroadcastBound));
            Assert.True(winner == all,
                $"concurrent broadcasts did not complete within {BroadcastBound.TotalSeconds}s (status={all.Status})");
            await all; // must not fault because of the stalled client

            await WaitUntilAsync(() => !clients.ContainsKey(stalled),
                "stalled client to be evicted under concurrent broadcasts");
            Assert.Equal(1, stalled.AbortCalls);
            Assert.Equal(1, stalled.DisposeCalls);
            Assert.True(clients.ContainsKey(healthy),
                "healthy client must survive concurrent eviction of another client");
            Assert.Equal(6, healthy.SendCalls);

            // A later broadcast skips the evicted client entirely.
            var stalledCallsAfterConcurrent = stalled.SendCalls;
            await broadcast!("vyral-380-after-concurrent").WaitAsync(BroadcastBound);
            Assert.Equal(stalledCallsAfterConcurrent, stalled.SendCalls);
            Assert.Equal(7, healthy.SendCalls);
            Assert.False(clients.ContainsKey(stalled),
                "evicted client was resurrected by a later broadcast");
        }
        finally
        {
            if (stalled != null)
            {
                stalled.Abort();
                clients?.TryRemove(stalled, out _);
            }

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
    // Harness / helpers (mirrors the #365 harness)
    // ------------------------------------------------------------------

    private sealed record Harness380(WebServerService Server, EventBus Bus, ServiceProvider Provider);

    private static Harness380 CreateHarness(ILogger<WebServerService> logger)
    {
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();
        var server = new WebServerService(logger, provider);
        return new Harness380(server, eventBus, provider);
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
            "could not locate the audioClients dictionary in the broadcast delegate closure — update the #380 tests");
    }

    private static async Task<ClientWebSocket> ConnectAudioClientAsync(int port)
    {
        var client = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await client.ConnectAsync(new Uri($"ws://localhost:{port}/audio-ws"), timeout.Token);
        return client;
    }

    private static async Task<string> ReceiveTextAsync(ClientWebSocket client)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var buffer = new byte[4096];
        var text = new StringBuilder();
        while (true)
        {
            var result = await client.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
            Assert.Equal(WebSocketMessageType.Text, result.MessageType);
            text.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
            if (result.EndOfMessage)
                return text.ToString();
        }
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

    private enum FakeSendMode380
    {
        StallForever,
        Fault,
        Healthy,
    }

    /// <summary>
    /// An Open socket whose sends stall (until the caller's token
    /// cancels them), fault immediately, or succeed and record the
    /// payload. Tracks teardown attempts so eviction's best-effort
    /// close/abort/dispose is observable.
    /// </summary>
    private sealed class FakeWebSocket380(FakeSendMode380 mode) : WebSocket
    {
        private int _sendCalls;
        private int _abortCalls;
        private int _disposeCalls;
        private int _closeCalls;
        private WebSocketState _state = WebSocketState.Open;
        private readonly object _receivedLock = new();
        private readonly List<string> _received = new();

        public int SendCalls => Volatile.Read(ref _sendCalls);
        public int AbortCalls => Volatile.Read(ref _abortCalls);
        public int DisposeCalls => Volatile.Read(ref _disposeCalls);
        public int CloseCalls => Volatile.Read(ref _closeCalls);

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
            Interlocked.Increment(ref _closeCalls);
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _closeCalls);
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
            switch (mode)
            {
                case FakeSendMode380.StallForever:
                    return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                case FakeSendMode380.Fault:
                    return Task.FromException(new InvalidOperationException("fake broadcast send fault"));
                default:
                    var payload = buffer.Array == null
                        ? string.Empty
                        : Encoding.UTF8.GetString(buffer.Array, buffer.Offset, buffer.Count);
                    lock (_receivedLock) { _received.Add(payload); }
                    return Task.CompletedTask;
            }
        }
    }

    private sealed class CapturingLogger380<T> : ILogger<T>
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
