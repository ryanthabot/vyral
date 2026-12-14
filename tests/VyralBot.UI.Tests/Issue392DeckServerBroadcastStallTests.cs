using System.Collections;
using System.Collections.Concurrent;
using System.IO;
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
/// Issue #392: <see cref="DeckServer"/> broadcast fan-out awaited each
/// client's send sequentially with <c>CancellationToken.None</c>, and
/// <c>StopAsync</c> awaited each client's close the same way. One stalled
/// phone (a <c>SendAsync</c>/<c>CloseAsync</c> that never completes)
/// therefore hung every later client in the same broadcast, hung state
/// pushes (<c>PushStateAsync</c> awaits the broadcast) indefinitely, and
/// could hang server shutdown — with no per-client timeout, eviction, or
/// fault isolation beyond a swallowed catch after the hang. The payload
/// was also re-encoded to UTF-8 bytes once per client.
///
/// These tests drive the real (private) broadcast/close paths with fake
/// sockets injected into the server's client set: one whose send stalls
/// forever (until its token cancels or it is aborted), one whose send
/// faults, one whose close stalls, and healthy recording sockets. The
/// broadcast and shutdown must complete within a bound, healthy clients
/// must still receive/be closed, the bad send/close must carry a bounded
/// (cancellable) token, the stall/fault must be logged per client, and a
/// timed-out/faulting client must be evicted so later broadcasts do not
/// pay its timeout again (mirrors the /audio-ws fix shape from
/// #365/#380).
/// </summary>
public class Issue392DeckServerBroadcastStallTests
{
    private static readonly TimeSpan BroadcastBound = TimeSpan.FromSeconds(12);

    [Fact]
    public async Task Broadcast_WithStalledClient_CompletesWithinBound_HealthyStillReceives_StalledEvictedAndLogged()
    {
        var logger = new CapturingLogger392<DeckServer>();
        var harness = CreateServer(logger);
        var stalled = new FakeWebSocket392(FakeMode392.StallSend);
        var healthy = new FakeWebSocket392(FakeMode392.Healthy);
        Task? broadcastTask = null;
        try
        {
            AddClient(harness, stalled, "token-stalled", "StalledPhone");
            AddClient(harness, healthy, "token-healthy", "HealthyPhone");
            Assert.Equal(2, harness.ClientCount);

            broadcastTask = InvokeBroadcastAsync(harness, new { type = "state", marker = "vyral-392-stall" });
            var winner = await Task.WhenAny(broadcastTask, Task.Delay(BroadcastBound));
            Assert.True(winner == broadcastTask,
                $"broadcast did not complete within {BroadcastBound.TotalSeconds}s while one client was stalled " +
                $"(status={broadcastTask.Status}); PushStateAsync awaits this broadcast, so state pushes hang");

            // Per-client fault isolation: the broadcast itself must not fault.
            await broadcastTask;

            Assert.Contains(healthy.Received, payload => payload.Contains("vyral-392-stall"));
            Assert.True(stalled.SendCalls >= 1, "stalled fake never received a send");
            Assert.True(stalled.LastSendToken.CanBeCanceled,
                "broadcast send to the stalled client carried CancellationToken.None (unbounded)");

            // The stall is logged per client, not silently swallowed.
            Assert.Contains(logger.Entries,
                e => e.Level == LogLevel.Warning
                     && (e.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase)
                         || e.Message.Contains("evict", StringComparison.OrdinalIgnoreCase)));

            // Eviction: gone from the client set, socket torn down best-effort.
            Assert.Equal(1, harness.ClientCount);
            Assert.True(stalled.AbortCalls + stalled.DisposeCalls + stalled.CloseCalls >= 1,
                "evicted stalled socket was not closed/aborted/disposed (best-effort)");
            Assert.NotEqual(WebSocketState.Open, stalled.State);

            // A follow-up broadcast skips the evicted client entirely (no
            // second timeout payment) and still reaches the healthy phone.
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var second = InvokeBroadcastAsync(harness, new { type = "state", marker = "vyral-392-second" });
            var secondWinner = await Task.WhenAny(second, Task.Delay(BroadcastBound));
            Assert.True(secondWinner == second,
                $"follow-up broadcast did not complete within {BroadcastBound.TotalSeconds}s (status={second.Status})");
            await second;
            stopwatch.Stop();
            Assert.Equal(1, stalled.SendCalls);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromMilliseconds(1500),
                $"second broadcast took {stopwatch.Elapsed} — evicted stalled client still stalls later broadcasts");
            Assert.Contains(healthy.Received, payload => payload.Contains("vyral-392-second"));
        }
        finally
        {
            stalled.Abort();
            healthy.Abort();
            if (broadcastTask != null)
            {
                try { await broadcastTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }

            harness.Dispose();
        }
    }

    [Fact]
    public async Task Broadcast_WithFaultingClient_Completes_HealthyStillReceives_FaultingEvictedAndLogged()
    {
        var logger = new CapturingLogger392<DeckServer>();
        var harness = CreateServer(logger);
        var faulting = new FakeWebSocket392(FakeMode392.FaultSend);
        var healthy = new FakeWebSocket392(FakeMode392.Healthy);
        Task? broadcastTask = null;
        try
        {
            AddClient(harness, faulting, "token-faulting", "FaultingPhone");
            AddClient(harness, healthy, "token-healthy", "HealthyPhone");

            broadcastTask = InvokeBroadcastAsync(harness, new { type = "state", marker = "vyral-392-fault" });
            var winner = await Task.WhenAny(broadcastTask, Task.Delay(BroadcastBound));
            Assert.True(winner == broadcastTask,
                $"broadcast did not complete within {BroadcastBound.TotalSeconds}s (status={broadcastTask.Status})");
            await broadcastTask; // must not fault because of one client

            Assert.Contains(healthy.Received, payload => payload.Contains("vyral-392-fault"));
            Assert.True(faulting.LastSendToken.CanBeCanceled,
                "broadcast send to the faulting client carried CancellationToken.None (unbounded)");

            Assert.Contains(logger.Entries,
                e => e.Level == LogLevel.Warning
                     && (e.Message.Contains("failed", StringComparison.OrdinalIgnoreCase)
                         || e.Message.Contains("evict", StringComparison.OrdinalIgnoreCase)));

            // Evicted, so a second broadcast does not retry it; healthy survives.
            Assert.Equal(1, harness.ClientCount);

            var second = InvokeBroadcastAsync(harness, new { type = "state", marker = "vyral-392-fault-2" });
            await second.WaitAsync(BroadcastBound);
            Assert.Equal(1, faulting.SendCalls);
            Assert.Contains(healthy.Received, payload => payload.Contains("vyral-392-fault-2"));
        }
        finally
        {
            faulting.Abort();
            healthy.Abort();
            if (broadcastTask != null)
            {
                try { await broadcastTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }

            harness.Dispose();
        }
    }

    [Fact]
    public async Task StopAsync_WithStalledCloseClient_CompletesWithinBound_HealthyClientStillClosed()
    {
        var logger = new CapturingLogger392<DeckServer>();
        var harness = CreateServer(logger);
        var stalledClose = new FakeWebSocket392(FakeMode392.Healthy, stallClose: true);
        var healthy = new FakeWebSocket392(FakeMode392.Healthy);
        Task? stopTask = null;
        try
        {
            AddClient(harness, stalledClose, "token-stalled-close", "StalledClosePhone");
            AddClient(harness, healthy, "token-healthy", "HealthyPhone");

            // Minimal running state StopAsync needs, without binding a real
            // Kestrel host/ports in the test.
            SetPrivateField(harness, "_isRunning", true);
            SetPrivateField(harness, "_cts", new CancellationTokenSource());

            stopTask = harness.StopAsync();
            var winner = await Task.WhenAny(stopTask, Task.Delay(BroadcastBound));
            Assert.True(winner == stopTask,
                $"StopAsync did not complete within {BroadcastBound.TotalSeconds}s while one client's " +
                $"CloseAsync was stalled (status={stopTask.Status}); shutdown hangs on the stalled phone");
            await stopTask;

            Assert.True(healthy.CloseCalls >= 1, "healthy client was never closed during shutdown");
            Assert.True(stalledClose.LastCloseToken.CanBeCanceled,
                "close to the stalled client carried CancellationToken.None (unbounded)");
            Assert.Equal(0, harness.ClientCount);
        }
        finally
        {
            stalledClose.Abort();
            healthy.Abort();
            if (stopTask != null)
            {
                try { await stopTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }

            harness.Dispose();
        }
    }

    [Fact]
    public async Task Broadcast_WhileAnotherBroadcastHoldsStalledSendLock_SecondBroadcastCompletesWithinBound_AndStalledClientEvicted()
    {
        var logger = new CapturingLogger392<DeckServer>();
        var harness = CreateServer(logger);
        var stalled = new FakeWebSocket392(FakeMode392.StallSend);
        var healthy = new FakeWebSocket392(FakeMode392.Healthy);
        Task? first = null;
        Task? second = null;
        try
        {
            AddClient(harness, stalled, "token-stalled", "StalledPhone");
            AddClient(harness, healthy, "token-healthy", "HealthyPhone");

            // First broadcast grabs the stalled client's _sendLock and
            // holds it inside the stalled send. A second broadcast (the
            // state pump / live-change pushes can overlap like this)
            // must bound its lock wait instead of queueing unbounded
            // behind the hung send.
            first = InvokeBroadcastAsync(harness, new { type = "state", marker = "vyral-392-lock-first" });
            await WaitUntilAsync(() => stalled.SendCalls >= 1,
                "first broadcast to enter the stalled send (holding the send lock)");

            second = InvokeBroadcastAsync(harness, new { type = "state", marker = "vyral-392-lock-second" });
            var winner = await Task.WhenAny(second, Task.Delay(BroadcastBound));
            Assert.True(winner == second,
                $"second broadcast did not complete within {BroadcastBound.TotalSeconds}s while the stalled " +
                $"client's send lock was held by a hung send (status={second.Status})");
            await second;

            // The first broadcast also finishes bounded (its own timeout,
            // or the second broadcast's eviction aborting the socket),
            // without faulting the fan-out.
            await first.WaitAsync(BroadcastBound);

            Assert.Contains(healthy.Received, payload => payload.Contains("vyral-392-lock-second"));
            await WaitUntilAsync(() => harness.ClientCount == 1,
                "stalled client to be evicted after the lock-wait/send timeout");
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

    [Fact]
    public void Broadcast_EncodesOnceBeforeFanOut_AndSendsWithBoundedPerClientTimeout_SourcePin()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        var source = File.ReadAllText(Path.Combine(
            root, "VyralBot/src/VyralBot.UI/Services/VyralDeck/DeckServer.cs"));

        var start = source.IndexOf("private async Task BroadcastAsync", StringComparison.Ordinal);
        Assert.True(start >= 0, "BroadcastAsync not found — update the #392 tests");
        var end = source.IndexOf("UDP discovery", start, StringComparison.Ordinal);
        Assert.True(end > start, "broadcast region terminator not found — update the #392 tests");
        var region = source.Substring(start, end - start);

        // Encode once per broadcast, before (not inside) the fan-out.
        var encodeCount = region.Split("Encoding.UTF8.GetBytes").Length - 1;
        Assert.True(encodeCount == 1,
            $"expected exactly one Encoding.UTF8.GetBytes in BroadcastAsync, found {encodeCount}: {region}");
        var encodeIndex = region.IndexOf("Encoding.UTF8.GetBytes", StringComparison.Ordinal);
        var fanOutIndex = region.IndexOf(".Select(", StringComparison.Ordinal);
        Assert.True(fanOutIndex < 0 || encodeIndex < fanOutIndex,
            $"payload must be encoded before the per-client fan-out: {region}");

        // No unbounded send (issue #436 shape): the broadcast itself no
        // longer creates a per-client CTS — that budget covered the
        // send-lock wait AND the socket send and evicted healthy
        // clients whose lock queue time consumed it. The broadcast
        // passes CancellationToken.None and DeckClientConnection.
        // SendRawAsync imposes the bounded timeout at the socket layer
        // (fresh budget after lock acquisition; pinned in
        // Issue402DeckServerBoundedPathsTests.BoundedPaths_SourcePins
        // and behaviourally in Issue436DeckServerSendLockWaitTests).
        Assert.Contains("SendRawAsync(segment, CancellationToken.None)", region);
        Assert.DoesNotContain("new CancellationTokenSource(ClientSocketTimeout)", region);

        // The close path at the end of the file is bounded the same way.
        var closeStart = source.IndexOf("public async Task CloseAsync()", StringComparison.Ordinal);
        Assert.True(closeStart >= 0, "DeckClientConnection.CloseAsync not found — update the #392 tests");
        var closeRegion = source.Substring(closeStart);
        Assert.DoesNotContain("CancellationToken.None", closeRegion);
        Assert.Contains("CancellationTokenSource", closeRegion);
    }

    // ------------------------------------------------------------------
    // Harness / reflection helpers (DeckServer's client set, broadcast
    // and connection type are private — same injection shape as the
    // #365/#380 audio tests, which reflect over the private client set).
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
            ?? throw new InvalidOperationException("DeckClientConnection nested type not found — update the #392 tests");
        var ctor = connectionType.GetConstructor(
                       BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                       binder: null,
                       types: [typeof(WebSocket), typeof(string), typeof(string)],
                       modifiers: null)
            ?? throw new InvalidOperationException("DeckClientConnection constructor not found — update the #392 tests");
        var connection = ctor.Invoke([socket, token, deviceName]);

        var clientsField = typeof(DeckServer).GetField("_clients", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_clients field not found — update the #392 tests");
        var clients = (IDictionary)(clientsField.GetValue(server)
            ?? throw new InvalidOperationException("_clients was null"));
        clients[connection] = (byte)0;
    }

    private static Task InvokeBroadcastAsync(DeckServer server, object payload)
    {
        var method = typeof(DeckServer).GetMethod(
            "BroadcastAsync", BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null, types: [typeof(object)], modifiers: null)
            ?? throw new InvalidOperationException("BroadcastAsync(object) not found — update the #392 tests");
        return (Task)(method.Invoke(server, [payload])
            ?? throw new InvalidOperationException("BroadcastAsync returned null"));
    }

    private static void SetPrivateField(DeckServer server, string name, object? value)
    {
        var field = typeof(DeckServer).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"DeckServer field '{name}' not found — update the #392 tests");
        field.SetValue(server, value);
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

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(
                    dir.FullName,
                    "VyralBot/src/VyralBot.UI/Services/VyralDeck/DeckServer.cs");
                if (File.Exists(candidate))
                    return dir.FullName;

                dir = dir.Parent;
            }
        }

        return null;
    }

    private enum FakeMode392
    {
        StallSend,
        FaultSend,
        Healthy,
    }

    /// <summary>
    /// An Open socket whose send stalls (until the caller's token cancels
    /// it or the fake is aborted in test cleanup), faults, or succeeds and
    /// records the payload; whose close optionally stalls the same way.
    /// </summary>
    private sealed class FakeWebSocket392(FakeMode392 mode, bool stallClose = false) : WebSocket
    {
        private int _sendCalls;
        private int _closeCalls;
        private int _abortCalls;
        private int _disposeCalls;
        private WebSocketState _state = WebSocketState.Open;
        private readonly CancellationTokenSource _abortCts = new();
        private readonly object _receivedLock = new();
        private readonly List<string> _received = new();

        public int SendCalls => Volatile.Read(ref _sendCalls);
        public int CloseCalls => Volatile.Read(ref _closeCalls);
        public int AbortCalls => Volatile.Read(ref _abortCalls);
        public int DisposeCalls => Volatile.Read(ref _disposeCalls);
        public CancellationToken LastSendToken { get; private set; }
        public CancellationToken LastCloseToken { get; private set; }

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

        public override async Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _closeCalls);
            LastCloseToken = cancellationToken;
            if (stallClose)
            {
                await StallUntilCancelledAsync(cancellationToken).ConfigureAwait(false);
            }

            _state = WebSocketState.Closed;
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
            try { _abortCts.Cancel(); } catch { }
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ContinueWith(
                _ => new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _sendCalls);
            LastSendToken = cancellationToken;
            return mode switch
            {
                FakeMode392.StallSend => StallUntilCancelledAsync(cancellationToken),
                FakeMode392.FaultSend => Task.FromException(new InvalidOperationException("fake deck send fault")),
                _ => RecordAndComplete(buffer),
            };
        }

        private Task RecordAndComplete(ArraySegment<byte> buffer)
        {
            var payload = buffer.Array == null
                ? string.Empty
                : Encoding.UTF8.GetString(buffer.Array, buffer.Offset, buffer.Count);
            lock (_receivedLock) { _received.Add(payload); }
            return Task.CompletedTask;
        }

        private async Task StallUntilCancelledAsync(CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _abortCts.Token);
            await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token).ConfigureAwait(false);
        }
    }

    private sealed class CapturingLogger392<T> : ILogger<T>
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
