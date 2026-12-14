using System.Collections;
using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Integrations.StreamStatus;
using VyralBot.UI.Services.VyralDeck;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #402 (held follow-ups from the #399/#392 review): three adjacent
/// <see cref="DeckServer"/> paths still await unbounded work:
///
/// 1. <c>StopAsync</c> awaits <c>_app.DisposeAsync()</c> with no timeout —
///    a hung Kestrel host disposal blocks shutdown indefinitely (the
///    WebServer #347/#366 class). A staged host whose service disposal
///    never completes must let StopAsync finish within a bound, with a
///    warning logged (like the WebServer bounded-disposal pattern).
/// 2. <c>DisconnectDeviceAsync</c> (unpair) closes the device's sessions
///    sequentially, awaiting each close in turn — N stalled phones pay
///    N × the per-close bound instead of one concurrent bound, so one
///    stalled phone serializes unpair behind every other close.
/// 3. Direct per-connection sends outside the broadcast fan-out
///    (welcome, press_result, pong, error, config_saved replies via
///    <c>DeckClientConnection.SendAsync(payload, ct)</c>) carry only the
///    session's RequestAborted token — a phone that stops reading but
///    never disconnects stalls the session's receive loop forever. The
///    same 2s CTS + fault-evict pattern as the broadcast must apply.
///
/// These drive the real private paths with fake sockets / a staged hung
/// host injected into the server, mirroring the #392 harness shape.
/// </summary>
public class Issue402DeckServerBoundedPathsTests
{
    private static readonly TimeSpan CompletionBound = TimeSpan.FromSeconds(12);

    // ------------------------------------------------------------------
    // 1. StopAsync must bound _app.DisposeAsync().
    // ------------------------------------------------------------------

    [Fact]
    public async Task StopAsync_WithHungHostDisposal_CompletesWithinBound_AndLogsWarning()
    {
        var logger = new CapturingLogger402<DeckServer>();
        var harness = CreateServer(logger);
        WebApplication? stagedApp = null;
        HangingDisposableService402? hanging = null;
        Task? stopTask = null;
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddSingleton<HangingDisposableService402>();
            stagedApp = builder.Build();
            // Force creation so provider disposal actually awaits it (same
            // staging shape as the #347 WebServer termination tests).
            hanging = stagedApp.Services.GetRequiredService<HangingDisposableService402>();

            SetPrivateField(harness, "_isRunning", true);
            SetPrivateField(harness, "_cts", new CancellationTokenSource());
            SetPrivateField(harness, "_runTask", Task.CompletedTask);
            SetPrivateField(harness, "_app", stagedApp);
            SetPrivateField(harness, "_port", DeckServer.DefaultPort);

            stopTask = harness.StopAsync();
            await WaitUntilAsync(() => hanging.DisposeStarted.IsSet,
                "the staged stop to suspend inside the hung host disposal");

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var winner = await Task.WhenAny(stopTask, Task.Delay(CompletionBound));
            Assert.True(winner == stopTask,
                $"StopAsync did not complete within {CompletionBound.TotalSeconds}s while the host " +
                $"DisposeAsync was hung (status={stopTask.Status}); _app.DisposeAsync() is awaited unbounded");
            await stopTask; // must not fault
            stopwatch.Stop();

            Assert.False(harness.IsRunning);
            Assert.True(logger.Entries.Any(
                e => e.Level == LogLevel.Warning
                     && e.Message.Contains("disposal", StringComparison.OrdinalIgnoreCase)
                     && (e.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase)
                         || e.Message.Contains("pending", StringComparison.OrdinalIgnoreCase))),
                "expected a warning that the host disposal timed out / is pending; got: " +
                string.Join(" | ", logger.Entries.Select(e => $"{e.Level}:{e.Message}")));
        }
        finally
        {
            // Never await the staged app here: its disposal is hung by
            // design. DeckServer.Dispose only re-stops when _isRunning,
            // which StopAsync already flipped, so this cannot block.
            try { harness.Dispose(); } catch { }
            _ = hanging;
            _ = stagedApp;
        }
    }

    // ------------------------------------------------------------------
    // 2. Unpair closes must be concurrent/bounded, not sequential.
    // ------------------------------------------------------------------

    [Fact]
    public async Task DisconnectDevice_WithMultipleStalledCloses_CompletesConcurrentlyWithinOneBound()
    {
        var logger = new CapturingLogger402<DeckServer>();
        var harness = CreateServer(logger);
        var stalled = new[]
        {
            new FakeWebSocket402(FakeMode402.Healthy, stallClose: true),
            new FakeWebSocket402(FakeMode402.Healthy, stallClose: true),
            new FakeWebSocket402(FakeMode402.Healthy, stallClose: true),
        };
        var bystander = new FakeWebSocket402(FakeMode402.Healthy);
        Task? disconnectTask = null;
        try
        {
            foreach (var (socket, i) in stalled.Select((s, i) => (s, i)))
            {
                AddClient(harness, socket, "token-unpair", $"StalledPhone{i}");
            }

            AddClient(harness, bystander, "token-other", "BystanderPhone");
            Assert.Equal(4, harness.ClientCount);

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            disconnectTask = InvokeDisconnectDeviceAsync(harness, "token-unpair");
            var winner = await Task.WhenAny(disconnectTask, Task.Delay(CompletionBound));
            Assert.True(winner == disconnectTask,
                $"unpair disconnect did not complete within {CompletionBound.TotalSeconds}s " +
                $"(status={disconnectTask.Status})");
            await disconnectTask;
            stopwatch.Stop();

            // Each individual close is bounded at 2s (#392). Sequentially
            // awaiting three stalled closes pays ~6s; concurrently it pays
            // one ~2s bound. The 4s threshold separates the two shapes.
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4),
                $"unpair took {stopwatch.Elapsed} for three stalled closes — closes are being " +
                $"awaited sequentially instead of concurrently (one stalled phone serializes unpair)");

            foreach (var socket in stalled)
            {
                Assert.True(socket.CloseCalls >= 1, "stalled client was never closed during unpair");
                Assert.True(socket.LastCloseToken.CanBeCanceled,
                    "close to a stalled client carried CancellationToken.None (unbounded)");
            }

            // Only the unpaired device's sessions are gone.
            Assert.Equal(1, harness.ClientCount);
            Assert.Equal(0, bystander.CloseCalls);
        }
        finally
        {
            foreach (var socket in stalled) socket.Abort();
            bystander.Abort();
            if (disconnectTask != null)
            {
                try { await disconnectTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }

            try { harness.Dispose(); } catch { }
        }
    }

    // ------------------------------------------------------------------
    // 3. Direct per-connection sends must be bounded + evicting.
    // ------------------------------------------------------------------

    [Fact]
    public async Task DirectSend_PingToStalledClient_TimesOutWithinBound_EvictsAndLogs()
    {
        var logger = new CapturingLogger402<DeckServer>();
        var harness = CreateServer(logger);
        var stalled = new FakeWebSocket402(FakeMode402.StallSend);
        var healthy = new FakeWebSocket402(FakeMode402.Healthy);
        Task? sendTask = null;
        try
        {
            var stalledConnection = AddClient(harness, stalled, "token-stalled", "StalledPhone");
            AddClient(harness, healthy, "token-healthy", "HealthyPhone");
            Assert.Equal(2, harness.ClientCount);

            // A `ping` elicits a direct per-connection `pong` reply — the
            // non-broadcast send path. CancellationToken.None stands in for
            // a RequestAborted token that never fires (the phone is still
            // connected, just never reading): the send must still be
            // bounded by its own timeout, not by the caller's token.
            sendTask = InvokeHandleMessageAsync(harness, stalledConnection,
                "{\"type\":\"ping\"}", CancellationToken.None);
            var winner = await Task.WhenAny(sendTask, Task.Delay(CompletionBound));
            Assert.True(winner == sendTask,
                $"direct send (ping->pong) did not complete within {CompletionBound.TotalSeconds}s " +
                $"while the client was stalled (status={sendTask.Status}); per-connection sends are unbounded");
            await sendTask; // the evicting send path must not fault the caller

            Assert.True(stalled.SendCalls >= 1, "stalled fake never received a send");
            Assert.True(stalled.LastSendToken.CanBeCanceled,
                "direct per-connection send carried CancellationToken.None (unbounded)");

            // Fault-evict, mirroring the broadcast path: gone from the set,
            // socket torn down best-effort, stall logged per client.
            Assert.Equal(1, harness.ClientCount);
            Assert.True(stalled.AbortCalls + stalled.DisposeCalls >= 1,
                "stalled direct-send socket was not aborted/disposed on eviction");
            Assert.True(logger.Entries.Any(
                e => e.Level == LogLevel.Warning
                     && (e.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase)
                         || e.Message.Contains("evict", StringComparison.OrdinalIgnoreCase))),
                "expected a per-client warning that the direct send timed out / client evicted; got: " +
                string.Join(" | ", logger.Entries.Select(e => $"{e.Level}:{e.Message}")));
        }
        finally
        {
            stalled.Abort();
            healthy.Abort();
            if (sendTask != null)
            {
                try { await sendTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }

            try { harness.Dispose(); } catch { }
        }
    }

    // ------------------------------------------------------------------
    // 1b. A still-pending (abandoned) host disposal must be tracked like
    // the WebServer #366/#377 pattern: StopAsync returns within the bound,
    // but a restart on the same port is refused honestly while the old
    // listener may still be held — not attempted against a half-disposed
    // host. (The staged app never bound a listener, so only the pending
    // tracking can refuse the restart; the port probe alone would pass.)
    // ------------------------------------------------------------------

    [Fact]
    public async Task StopAsync_HungHostDisposalPending_RefusesSamePortRestart()
    {
        var logger = new CapturingLogger402<DeckServer>();
        var harness = CreateServer(logger);
        WebApplication? stagedApp = null;
        HangingDisposableService402? hanging = null;
        Task? stopTask = null;
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddSingleton<HangingDisposableService402>();
            stagedApp = builder.Build();
            hanging = stagedApp.Services.GetRequiredService<HangingDisposableService402>();

            SetPrivateField(harness, "_isRunning", true);
            SetPrivateField(harness, "_cts", new CancellationTokenSource());
            SetPrivateField(harness, "_runTask", Task.CompletedTask);
            SetPrivateField(harness, "_app", stagedApp);
            SetPrivateField(harness, "_port", DeckServer.DefaultPort);

            stopTask = harness.StopAsync();
            await WaitUntilAsync(() => hanging.DisposeStarted.IsSet,
                "the staged stop to suspend inside the hung host disposal");

            var winner = await Task.WhenAny(stopTask, Task.Delay(CompletionBound));
            Assert.True(winner == stopTask,
                $"StopAsync did not complete within {CompletionBound.TotalSeconds}s while the host " +
                $"DisposeAsync was hung (status={stopTask.Status})");
            await stopTask;

            var restarted = await harness.StartAsync(DeckServer.DefaultPort)
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(restarted,
                "restart on the same port was attempted while the previous host disposal is still " +
                "pending — the abandoned disposal is not tracked, so the listener state is a lie");
        }
        finally
        {
            try { await harness.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            try { harness.Dispose(); } catch { }
            _ = hanging;
            _ = stagedApp;
        }
    }

    // ------------------------------------------------------------------
    // Source pins: the three bounded shapes, so a regression cannot hide
    // behind timing (the behavioural tests above are the primary pins,
    // mirroring the #347/#392 pairing of behaviour + source).
    // ------------------------------------------------------------------

    [Fact]
    public void BoundedPaths_SourcePins()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        var source = File.ReadAllText(Path.Combine(
            root, "VyralBot/src/VyralBot.UI/Services/VyralDeck/DeckServer.cs"));

        // 1. Host disposal is bounded with a warning and pending tracking,
        //    and no bare unbounded disposal await remains.
        // #423 item 5: balanced-brace extraction instead of a 3000-char
        // slice (the DeckServer helper is ~1600 chars, so the slice
        // spilled ~1400 chars into neighbouring methods). Post-#437 the
        // 2-arg DisposeAppBoundedAsync is a forwarding wrapper and the
        // asserts live in the 3-arg deadline overload (the merged #424
        // WaitAsync assert below assumed slice spill from the wrapper).
        var wrapperBody = ExtractMethodBody(source, "private async Task<bool> DisposeAppBoundedAsync");
        Assert.Contains("DisposeAppBoundedAsync(app, port, NewStopDeadline())", wrapperBody);
        var helperBody = ExtractMethodBody(source,
            "private async Task<bool> DisposeAppBoundedAsync(WebApplication app, int port, long stopDeadline)");
        Assert.Contains("app.DisposeAsync().AsTask()", helperBody);
        // Issue #424: the disposal wait is bounded by the stop's shared
        // monotonic deadline (RemainingStopBudget), not a fresh 5s.
        Assert.Contains("WaitAsync(RemainingStopBudget(stopDeadline))", helperBody);
        Assert.Contains("LogWarning", helperBody);
        Assert.Contains("TrackPendingDisposal(disposalTask, port)", helperBody);
        Assert.DoesNotContain("await _app.DisposeAsync", source);

        // 2. Unpair closes fan out concurrently instead of awaiting each
        //    close inside a sequential loop.
        var disconnect = source.IndexOf("private async Task DisconnectDeviceAsync", StringComparison.Ordinal);
        Assert.True(disconnect >= 0, "DisconnectDeviceAsync not found");
        var disconnectEnd = source.IndexOf("IsDeviceConnected", disconnect, StringComparison.Ordinal);
        Assert.True(disconnectEnd > disconnect, "DisconnectDeviceAsync region terminator not found");
        var disconnectRegion = source.Substring(disconnect, disconnectEnd - disconnect);
        Assert.Contains("Task.WhenAll", disconnectRegion);
        Assert.DoesNotContain("await client.CloseAsync", disconnectRegion);

        // 3. Every direct per-connection send routes through the bounded,
        //    evicting helper (no direct connection.SendAsync call sites
        //    remain), and the socket-layer send links the caller's token
        //    with its own per-send timeout so no caller can await unbounded.
        Assert.DoesNotContain("connection.SendAsync", source);
        // #423 item 5: balanced-brace extraction instead of a 2500-char slice.
        var directBody = ExtractMethodBody(source, "private async Task SendDirectAsync");
        Assert.Contains("EvictFailedClient", directBody);
        var sendRaw = source.IndexOf("public async Task SendRawAsync(ArraySegment<byte> payload", StringComparison.Ordinal);
        Assert.True(sendRaw >= 0, "DeckClientConnection.SendRawAsync(ArraySegment) not found");
        var sendRawEnd = source.IndexOf("AbortSocket", sendRaw, StringComparison.Ordinal);
        Assert.True(sendRawEnd > sendRaw, "SendRawAsync region terminator not found");
        var sendRawRegion = source.Substring(sendRaw, sendRawEnd - sendRaw);
        Assert.Contains("CreateLinkedTokenSource", sendRawRegion);
        Assert.Contains("CancelAfter(ClientSocketTimeout)", sendRawRegion);
    }

    // ------------------------------------------------------------------
    // Harness / reflection helpers (DeckServer's client set, connection
    // type and session paths are private — same injection shape as #392).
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

    private static object AddClient(DeckServer server, WebSocket socket, string token, string deviceName)
    {
        var connectionType = typeof(DeckServer).GetNestedType(
            "DeckClientConnection", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("DeckClientConnection nested type not found — update the #402 tests");
        var ctor = connectionType.GetConstructor(
                       BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                       binder: null,
                       types: [typeof(WebSocket), typeof(string), typeof(string)],
                       modifiers: null)
            ?? throw new InvalidOperationException("DeckClientConnection constructor not found — update the #402 tests");
        var connection = ctor.Invoke([socket, token, deviceName]);

        var clientsField = typeof(DeckServer).GetField("_clients", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_clients field not found — update the #402 tests");
        var clients = (IDictionary)(clientsField.GetValue(server)
            ?? throw new InvalidOperationException("_clients was null"));
        clients[connection] = (byte)0;
        return connection;
    }

    private static Task InvokeHandleMessageAsync(
        DeckServer server, object connection, string message, CancellationToken ct)
    {
        var method = typeof(DeckServer).GetMethod(
            "HandleMessageAsync", BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            types: [connection.GetType(), typeof(string), typeof(CancellationToken)],
            modifiers: null)
            ?? throw new InvalidOperationException("HandleMessageAsync(comnection,string,ct) not found — update the #402 tests");
        return (Task)(method.Invoke(server, [connection, message, ct])
            ?? throw new InvalidOperationException("HandleMessageAsync returned null"));
    }

    private static Task InvokeDisconnectDeviceAsync(DeckServer server, string token)
    {
        var method = typeof(DeckServer).GetMethod(
            "DisconnectDeviceAsync", BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null, types: [typeof(string)], modifiers: null)
            ?? throw new InvalidOperationException("DisconnectDeviceAsync(string) not found — update the #402 tests");
        return (Task)(method.Invoke(server, [token])
            ?? throw new InvalidOperationException("DisconnectDeviceAsync returned null"));
    }

    private static void SetPrivateField(DeckServer server, string name, object? value)
    {
        var field = typeof(DeckServer).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"DeckServer field '{name}' not found — update the #402 tests");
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

    /// <summary>
    /// Balanced-brace method-body extraction (Issue413 precedent, #423
    /// item 5): substring from the method's opening brace to its
    /// matching close, so pin asserts cannot be satisfied by
    /// neighbouring methods the way fixed-length slices could.
    /// </summary>
    private static string ExtractMethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"method '{signature}' not found");
        var openBrace = source.IndexOf('{', start);
        Assert.True(openBrace >= 0, $"method '{signature}' has no body opening brace");

        var depth = 0;
        for (var i = openBrace; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return source.Substring(openBrace, i - openBrace + 1);
            }
        }
        Assert.Fail($"method '{signature}' body never closes");
        return string.Empty;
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

    private sealed class HangingDisposableService402 : IAsyncDisposable
    {
        private readonly TaskCompletionSource _never =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Signalled synchronously when disposal reaches this service.</summary>
        public ManualResetEventSlim DisposeStarted { get; } = new(false);

        public ValueTask DisposeAsync()
        {
            DisposeStarted.Set();
            return new ValueTask(_never.Task);
        }
    }

    private enum FakeMode402
    {
        StallSend,
        Healthy,
    }

    /// <summary>
    /// An Open socket whose send stalls (until the caller's token cancels
    /// it or the fake is aborted in test cleanup) or succeeds and records
    /// the payload; whose close optionally stalls the same way. Mirrors
    /// the #392 fake.
    /// </summary>
    private sealed class FakeWebSocket402(FakeMode402 mode, bool stallClose = false) : WebSocket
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
            return mode == FakeMode402.StallSend
                ? StallUntilCancelledAsync(cancellationToken)
                : RecordAndComplete(buffer);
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

    private sealed class CapturingLogger402<T> : ILogger<T>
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
