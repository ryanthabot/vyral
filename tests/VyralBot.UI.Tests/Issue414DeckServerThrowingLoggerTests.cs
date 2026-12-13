using System.Collections;
using System.Collections.Concurrent;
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
/// Issue #414 (held follow-up from the PR #411/#402 review): the timeout /
/// fault <c>LogWarning</c> calls in <c>DeckServer.DisposeAppBoundedAsync</c>
/// (and the new <c>SendDirectAsync</c> bounded-path warnings from #411) are
/// unguarded — a throwing logger faults <c>StopAsync</c> cleanup, and on the
/// timeout path it throws BEFORE <c>TrackPendingDisposal</c>, so the
/// abandoned disposal is never tracked and a same-port restart is no longer
/// refused. Same class as WebServer #377 finally-clear / #398 faulted-reap.
///
/// Acceptance: logging can never fault shutdown / eviction; pending-tracking
/// state is retained (timeout) or settled (fault) per the existing
/// semantics regardless of a throwing logger.
/// </summary>
public class Issue414DeckServerThrowingLoggerTests
{
    private static readonly TimeSpan CompletionBound = TimeSpan.FromSeconds(12);

    // ------------------------------------------------------------------
    // 1. Timeout path: hung host disposal + logger throwing on Warning.
    //    StopAsync must complete within the bound without faulting, and
    //    the abandoned disposal must still be tracked as pending.
    // ------------------------------------------------------------------

    [Fact]
    public async Task StopAsync_HungDisposal_ThrowingLoggerOnWarning_CompletesAndStillTracksPending()
    {
        var logger = new ThrowingOnWarningLogger414();
        var harness = CreateServer(logger);
        WebApplication? stagedApp = null;
        HangingDisposableService414? hanging = null;
        Task? stopTask = null;
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddSingleton<HangingDisposableService414>();
            stagedApp = builder.Build();
            hanging = stagedApp.Services.GetRequiredService<HangingDisposableService414>();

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
            await stopTask; // must not fault even though the timeout warning threw

            Assert.False(harness.IsRunning);
            Assert.Contains(logger.Entries,
                e => e.Level == LogLevel.Warning
                     && e.Message.Contains("disposal", StringComparison.OrdinalIgnoreCase));

            // Tracking retained per timeout semantics: the abandoned
            // disposal is pending for this port, so a same-port restart
            // is refused honestly instead of binding a half-disposed host.
            Assert.True(IsDisposalPendingForPort(harness, DeckServer.DefaultPort),
                "pending disposal was not tracked for the port after the throwing timeout warning — " +
                "the logger fault skipped TrackPendingDisposal");

            var restarted = await harness.StartAsync(DeckServer.DefaultPort)
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(restarted,
                "restart on the same port was attempted while the previous host disposal is still " +
                "pending — the abandoned disposal is not tracked despite the throwing logger");
        }
        finally
        {
            // Never await the staged app here: its disposal is hung by design.
            try { harness.Dispose(); } catch { }
            _ = hanging;
            _ = stagedApp;
        }
    }

    // ------------------------------------------------------------------
    // 2. Fault path: host disposal faults quickly + logger throwing on
    //    Warning. StopAsync must complete without faulting and run its
    //    cleanup (fields cleared, not running); a faulted disposal is
    //    settled, so no pending entry is retained for the port.
    // ------------------------------------------------------------------

    [Fact]
    public async Task StopAsync_FaultedDisposal_ThrowingLoggerOnWarning_CompletesCleanup()
    {
        var logger = new ThrowingOnWarningLogger414();
        var harness = CreateServer(logger);
        WebApplication? stagedApp = null;
        Task? stopTask = null;
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddSingleton<FaultingDisposableService414>();
            stagedApp = builder.Build();
            _ = stagedApp.Services.GetRequiredService<FaultingDisposableService414>();

            SetPrivateField(harness, "_isRunning", true);
            SetPrivateField(harness, "_cts", new CancellationTokenSource());
            SetPrivateField(harness, "_runTask", Task.CompletedTask);
            SetPrivateField(harness, "_app", stagedApp);
            SetPrivateField(harness, "_port", DeckServer.DefaultPort);

            stopTask = harness.StopAsync();
            var winner = await Task.WhenAny(stopTask, Task.Delay(CompletionBound));
            Assert.True(winner == stopTask,
                $"StopAsync did not complete within {CompletionBound.TotalSeconds}s " +
                $"while the host DisposeAsync faulted (status={stopTask.Status})");
            await stopTask; // must not fault even though the fault warning threw

            Assert.False(harness.IsRunning);
            Assert.Contains(logger.Entries,
                e => e.Level == LogLevel.Warning
                     && e.Message.Contains("disposal failed", StringComparison.OrdinalIgnoreCase));

            // Cleanup after the bounded disposal ran: fields cleared.
            Assert.Null(GetPrivateField(harness, "_app"));
            Assert.Null(GetPrivateField(harness, "_cts"));
            Assert.Null(GetPrivateField(harness, "_runTask"));

            // Faulted = settled semantics: nothing pending for the port.
            Assert.False(IsDisposalPendingForPort(harness, DeckServer.DefaultPort),
                "a faulted (settled) disposal must not be retained as pending");
        }
        finally
        {
            try { await harness.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            try { harness.Dispose(); } catch { }
            _ = stagedApp;
        }
    }

    // ------------------------------------------------------------------
    // 3. SendDirectAsync (#411 bounded path): a stalled direct send times
    //    out and the warning logger throws — the client must still be
    //    evicted and the caller must not fault.
    // ------------------------------------------------------------------

    [Fact]
    public async Task DirectSend_StalledClient_ThrowingLoggerOnWarning_StillEvictsAndDoesNotFault()
    {
        var logger = new ThrowingOnWarningLogger414();
        var harness = CreateServer(logger);
        var stalled = new FakeWebSocket414(stallSend: true);
        Task? sendTask = null;
        try
        {
            var stalledConnection = AddClient(harness, stalled, "token-stalled", "StalledPhone");
            Assert.Equal(1, harness.ClientCount);

            sendTask = InvokeHandleMessageAsync(harness, stalledConnection,
                "{\"type\":\"ping\"}", CancellationToken.None);
            var winner = await Task.WhenAny(sendTask, Task.Delay(CompletionBound));
            Assert.True(winner == sendTask,
                $"direct send (ping->pong) did not complete within {CompletionBound.TotalSeconds}s " +
                $"while the client was stalled (status={sendTask.Status})");
            await sendTask; // must not fault even though the timeout warning threw

            Assert.Equal(0, harness.ClientCount);
            Assert.True(stalled.AbortCalls + stalled.DisposeCalls >= 1,
                "stalled direct-send socket was not aborted/disposed on eviction — " +
                "the throwing logger skipped EvictFailedClient");
        }
        finally
        {
            stalled.Abort();
            if (sendTask != null)
            {
                try { await sendTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }

            try { harness.Dispose(); } catch { }
        }
    }

    // ------------------------------------------------------------------
    // 4. StopAsync's closing Log() (Information) must also survive a
    //    logger that throws on EVERY level — "logging can never fault
    //    shutdown" includes the final "Server stopped"/pending line.
    // ------------------------------------------------------------------

    [Fact]
    public async Task StopAsync_HungDisposal_AlwaysThrowingLogger_CompletesAndStillTracksPending()
    {
        var logger = new ThrowingAlwaysLogger414();
        var harness = CreateServer(logger);
        WebApplication? stagedApp = null;
        HangingDisposableService414? hanging = null;
        Task? stopTask = null;
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddSingleton<HangingDisposableService414>();
            stagedApp = builder.Build();
            hanging = stagedApp.Services.GetRequiredService<HangingDisposableService414>();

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
            await stopTask; // must not fault even though every log call threw

            Assert.False(harness.IsRunning);
            Assert.True(IsDisposalPendingForPort(harness, DeckServer.DefaultPort),
                "pending disposal was not tracked for the port after the always-throwing logger");

            var restarted = await harness.StartAsync(DeckServer.DefaultPort)
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(restarted,
                "restart on the same port was not refused after the always-throwing-logger stop");
        }
        finally
        {
            try { harness.Dispose(); } catch { }
            _ = hanging;
            _ = stagedApp;
        }
    }

    // ------------------------------------------------------------------
    // 5. Broadcast fan-out (same evict-after-log shape): a stalled client
    //    times out, the warning logger throws — the client must still be
    //    evicted and the broadcast must not fault.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Broadcast_StalledClient_ThrowingLoggerOnWarning_StillEvictsAndDoesNotFault()
    {
        var logger = new ThrowingOnWarningLogger414();
        var harness = CreateServer(logger);
        var stalled = new FakeWebSocket414(stallSend: true);
        Task? broadcastTask = null;
        try
        {
            AddClient(harness, stalled, "token-stalled", "StalledPhone");
            Assert.Equal(1, harness.ClientCount);

            broadcastTask = InvokeBroadcastAsync(harness, new { type = "state" });
            var winner = await Task.WhenAny(broadcastTask, Task.Delay(CompletionBound));
            Assert.True(winner == broadcastTask,
                $"broadcast did not complete within {CompletionBound.TotalSeconds}s " +
                $"while a client was stalled (status={broadcastTask.Status})");
            await broadcastTask; // must not fault even though the timeout warning threw

            Assert.Equal(0, harness.ClientCount);
            Assert.True(stalled.AbortCalls + stalled.DisposeCalls >= 1,
                "stalled broadcast socket was not aborted/disposed on eviction — " +
                "the throwing logger skipped EvictFailedClient");
        }
        finally
        {
            stalled.Abort();
            if (broadcastTask != null)
            {
                try { await broadcastTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }

            try { harness.Dispose(); } catch { }
        }
    }

    // ------------------------------------------------------------------
    // Harness / reflection helpers (mirroring the #402 harness shape).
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
            ?? throw new InvalidOperationException("DeckClientConnection nested type not found — update the #414 tests");
        var ctor = connectionType.GetConstructor(
                       BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                       binder: null,
                       types: [typeof(WebSocket), typeof(string), typeof(string)],
                       modifiers: null)
            ?? throw new InvalidOperationException("DeckClientConnection constructor not found — update the #414 tests");
        var connection = ctor.Invoke([socket, token, deviceName]);

        var clientsField = typeof(DeckServer).GetField("_clients", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_clients field not found — update the #414 tests");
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
            ?? throw new InvalidOperationException("HandleMessageAsync(comnection,string,ct) not found — update the #414 tests");
        return (Task)(method.Invoke(server, [connection, message, ct])
            ?? throw new InvalidOperationException("HandleMessageAsync returned null"));
    }

    private static Task InvokeBroadcastAsync(DeckServer server, object payload)
    {
        var method = typeof(DeckServer).GetMethod(
            "BroadcastAsync", BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            types: [typeof(object)],
            modifiers: null)
            ?? throw new InvalidOperationException("BroadcastAsync(object) not found — update the #414 tests");
        return (Task)(method.Invoke(server, [payload])
            ?? throw new InvalidOperationException("BroadcastAsync returned null"));
    }

    private static void SetPrivateField(DeckServer server, string name, object? value)
    {
        var field = typeof(DeckServer).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"DeckServer field '{name}' not found — update the #414 tests");
        field.SetValue(server, value);
    }

    private static object? GetPrivateField(DeckServer server, string name)
    {
        var field = typeof(DeckServer).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"DeckServer field '{name}' not found — update the #414 tests");
        return field.GetValue(server);
    }

    private static bool IsDisposalPendingForPort(DeckServer server, int port)
    {
        var field = typeof(DeckServer).GetField("_pendingDisposals", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_pendingDisposals field not found — update the #414 tests");
        var pending = (IDictionary)(field.GetValue(server)
            ?? throw new InvalidOperationException("_pendingDisposals was null"));
        return pending[port] is Task task && !task.IsCompleted;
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

    private sealed class HangingDisposableService414 : IAsyncDisposable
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

    private sealed class FaultingDisposableService414 : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
            => new(Task.FromException(new InvalidOperationException(
                "staged host disposal fault (test #414)")));
    }

    /// <summary>An Open socket whose send stalls until aborted / the caller's token cancels.</summary>
    private sealed class FakeWebSocket414(bool stallSend) : WebSocket
    {
        private int _abortCalls;
        private int _disposeCalls;
        private WebSocketState _state = WebSocketState.Open;
        private readonly CancellationTokenSource _abortCts = new();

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

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
            => stallSend ? StallUntilCancelledAsync(cancellationToken) : Task.CompletedTask;

        private async Task StallUntilCancelledAsync(CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _abortCts.Token);
            await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Records every entry, then throws on Warning — the staged logging
    /// fault for the bounded-path warnings under test. Non-warning calls
    /// (e.g. the Information-level <c>Log()</c> helper) succeed normally,
    /// isolating the defect to the warning call sites.
    /// </summary>
    private sealed class ThrowingOnWarningLogger414 : ILogger<DeckServer>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public IReadOnlyCollection<(LogLevel Level, string Message, Exception? Exception)> Entries
            => _entries.ToArray();

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            _entries.Enqueue((logLevel, formatter(state, exception), exception));
            if (logLevel == LogLevel.Warning)
            {
                throw new InvalidOperationException("throwing logger fault (test #414)");
            }
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }

    /// <summary>Records, then throws on every level — including the Information <c>Log()</c> helper.</summary>
    private sealed class ThrowingAlwaysLogger414 : ILogger<DeckServer>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public IReadOnlyCollection<(LogLevel Level, string Message, Exception? Exception)> Entries
            => _entries.ToArray();

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            _entries.Enqueue((logLevel, formatter(state, exception), exception));
            throw new InvalidOperationException("always-throwing logger fault (test #414)");
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }
}
