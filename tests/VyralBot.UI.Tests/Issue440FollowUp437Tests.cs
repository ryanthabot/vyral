using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Services.EventBus;
using VyralBot.Integrations.Lights;
using VyralBot.Integrations.StreamStatus;
using VyralBot.UI.Services.VyralDeck;
using Xunit;
using Microsoft.Extensions.Logging;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #440 (follow-ups from the PR #437 review): three low-severity
/// residuals of the #424 total-bound fixes.
/// 1. WebhookLightsClient stacked deadline: HttpClient bounds headers,
///    then ReadErrorBodyAsync starts a fresh 5s body window, so headers
///    at ~4s + a trickling error body stack to ~9s. One linked 5s CTS
///    per request must cover send + body (mirroring Hue #424).
/// 2. DeckServer cooperative-only close cap: the per-client close CTS
///    only bounds sockets that honour their token; a close that ignores
///    cancellation hangs StopAsync past the shared total budget. After
///    the cap expires the socket must be aborted/disposed and the
///    abandoned close observed, so Stop completes within budget.
/// 3. WebServer port-0 reap-all: an ephemeral (port 0) start reaps
///    pending disposals on EVERY port (5s bound), so a hung disposal on
///    an unrelated port taxes every ephemeral start. Port-0 starts are
///    per-port independent: refusal never judges port 0, and the newly
///    bound ephemeral listener cannot collide with the still-held old
///    one, so a hung other-port entry must not delay the start.
/// </summary>
public class WebhookIssue440StackedDeadlineTests
{
    [Fact]
    public async Task Webhook_HeadersAt4sThenTrickleErrorBody_CompletesWithinSingleBound_NotStacked5Plus5()
    {
        var handler = new SlowHeadersTrickleErrorHandler440(headerDelayMs: 4000);
        var client = new WebhookLightsClient(
            () => Task.FromResult(("http://example.com/lights", (string?)"tok123")), handler);

        var watch = Stopwatch.StartNew();
        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);
        watch.Stop();

        Assert.StartsWith("❌", result);
        Assert.Contains("500", result, StringComparison.Ordinal);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(7),
            $"request took {watch.ElapsedMilliseconds}ms; a stacked 5s-headers + fresh-5s-body deadline would take ~9000ms, one shared 5s deadline ~5000ms");
    }

    [Fact]
    public async Task Webhook_SetPower_HeadersAt4sThenTrickleErrorBody_CompletesWithinSingleBound()
    {
        var handler = new SlowHeadersTrickleErrorHandler440(headerDelayMs: 4000);
        var client = new WebhookLightsClient(
            () => Task.FromResult(("http://example.com/lights", (string?)"tok123")), handler);

        var watch = Stopwatch.StartNew();
        var result = await client.SetPowerAsync(true);
        watch.Stop();

        Assert.StartsWith("❌", result);
        Assert.Contains("500", result, StringComparison.Ordinal);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(7),
            $"request took {watch.ElapsedMilliseconds}ms; stacked deadlines would take ~9000ms, one shared 5s deadline ~5000ms");
    }

    private sealed class SlowHeadersTrickleErrorHandler440(int headerDelayMs) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(headerDelayMs, ct).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StreamContent(new TrickleStream440()),
            };
        }
    }

    private sealed class TrickleStream440 : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>DeckServer non-cooperative close (issue #440 item 2).</summary>
public class DeckIssue440NonCooperativeCloseTests
{
    [Fact]
    public async Task DeckServer_Stop_NonCooperativeClose_ReleasesWithinTotalBudgetViaAbort()
    {
        var server = CreateServer();
        var stubborn = new NonCooperativeCloseSocket440();
        WebApplication? stagedApp = null;
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddSingleton<HangingDisposable440>();
            stagedApp = builder.Build();
            _ = stagedApp.Services.GetRequiredService<HangingDisposable440>();

            AddClient(server, stubborn);
            SetField(server, "_isRunning", true);
            SetField(server, "_cts", new CancellationTokenSource());
            SetField(server, "_runTask", new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task);
            SetField(server, "_app", stagedApp);
            SetField(server, "_port", DeckServer.DefaultPort);

            var watch = Stopwatch.StartNew();
            var stopTask = server.StopAsync();
            var winner = await Task.WhenAny(stopTask, Task.Delay(TimeSpan.FromSeconds(8)));
            watch.Stop();

            Assert.True(winner == stopTask,
                $"StopAsync did not complete within 8s (status={stopTask.Status}); a close that ignores its token would hang the stop past the shared ~5s budget forever");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8),
                $"StopAsync took {watch.ElapsedMilliseconds}ms; the shared total budget is ~5s");
            await stopTask;
            Assert.False(server.IsRunning);
            Assert.True(stubborn.AbortCalled || stubborn.DisposeCalled,
                "the non-cooperative close must be released via the abort/dispose fallback after the cap expires");
        }
        finally
        {
            stubborn.Abort();
            try { server.Dispose(); } catch { }
            _ = stagedApp;
        }
    }

    private static DeckServer CreateServer()
    {
        var data = new IntegrationWave8DataService();
        var pairing = new DeckPairingStore(data, NullLogger<DeckPairingStore>.Instance);
        var layout = new DeckLayoutStore(data, NullLogger<DeckLayoutStore>.Instance);
        var provider = new ServiceCollection().BuildServiceProvider();
        var obs = new ObsRemoteBridge(NullLogger<ObsRemoteBridge>.Instance);
        var executor = new DeckActionExecutor(provider, NullLogger<DeckActionExecutor>.Instance, obs);
        var live = new StreamLiveRegistry();
        return new DeckServer(NullLogger<DeckServer>.Instance, pairing, layout, executor, live, provider);
    }

    private static void AddClient(DeckServer server, WebSocket socket)
    {
        var connectionType = typeof(DeckServer).GetNestedType(
                "DeckClientConnection", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("DeckClientConnection nested type not found — update the #440 tests");
        var ctor = connectionType.GetConstructor(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                binder: null,
                types: [typeof(WebSocket), typeof(string), typeof(string)],
                modifiers: null)
            ?? throw new InvalidOperationException("DeckClientConnection constructor not found — update the #440 tests");
        var connection = ctor.Invoke([socket, "token-440", "StubbornPhone"]);

        var clientsField = typeof(DeckServer).GetField("_clients", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_clients field not found — update the #440 tests");
        var clients = (IDictionary)(clientsField.GetValue(server)
            ?? throw new InvalidOperationException("_clients was null"));
        clients[connection] = (byte)0;
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"field {name} not found — update the #440 tests");
        field.SetValue(target, value);
    }

    private sealed class HangingDisposable440 : IAsyncDisposable
    {
        private readonly TaskCompletionSource _never =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask DisposeAsync() => new(_never.Task);
    }

    /// <summary>
    /// Open socket whose CloseAsync ignores the caller's token entirely
    /// (only Abort/Dispose unblocks it) — the non-cooperative close the
    /// token-only cap cannot bound.
    /// </summary>
    private sealed class NonCooperativeCloseSocket440 : WebSocket
    {
        private WebSocketState _state = WebSocketState.Open;
        private readonly CancellationTokenSource _abortCts = new();

        public bool AbortCalled { get; private set; }
        public bool DisposeCalled { get; private set; }

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort()
        {
            AbortCalled = true;
            _state = WebSocketState.Aborted;
            try { _abortCts.Cancel(); } catch { }
        }

        public override async Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            // Deliberately NOT linked to cancellationToken: this close
            // never observes caller cancellation. Only Abort unblocks it.
            await Task.Delay(Timeout.InfiniteTimeSpan, _abortCts.Token).ConfigureAwait(false);
            _state = WebSocketState.Closed;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public override void Dispose()
        {
            DisposeCalled = true;
            _state = WebSocketState.Closed;
            try { _abortCts.Cancel(); } catch { }
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ContinueWith(
                _ => new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
}

/// <summary>
/// WebServer port-0 reap (issue #440 item 3). Runs in
/// <see cref="SoundServiceBroadcasterCollectionDefinition"/> because the
/// start test drives the real server, which owns the process-wide
/// broadcast slot.
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class WebServerIssue440PortZeroReapTests
{
    private const int HungPendingPort = 59991;

    [Fact]
    public async Task WebServer_StartPort0_HungPendingOnOtherPort_DoesNotTaxEphemeralStart_AndStaysTracked()
    {
        var provider = CreateProvider();
        var server = new WebServerService(NullLogger<WebServerService>.Instance, provider);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            PendingDisposals(server)[HungPendingPort] = never.Task;

            var watch = Stopwatch.StartNew();
            var started = await server.StartAsync(0).WaitAsync(TimeSpan.FromSeconds(20));
            watch.Stop();

            Assert.True(started, "ephemeral start was refused despite the pending disposal being on another port");
            Assert.True(server.Port != 0, $"ephemeral start must report its bound port, got {server.Port}");
            Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(3500),
                $"ephemeral start took {watch.ElapsedMilliseconds}ms; reap-all over a hung other-port disposal would take >=5000ms");
            Assert.True(PendingDisposals(server).Contains(HungPendingPort),
                "the still-hung pending disposal must stay tracked (per-port independence, not eviction)");
        }
        finally
        {
            try { PendingDisposals(server).Remove(HungPendingPort); } catch { }
            try { await server.StopAsync().WaitAsync(TimeSpan.FromSeconds(15)); } catch { }
            try { server.Dispose(); } catch { }
            provider.Dispose();
        }
    }

    private static ServiceProvider CreateProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(new EventBus(NullLogger<EventBus>.Instance));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        return services.BuildServiceProvider();
    }

    private static IDictionary PendingDisposals(WebServerService server)
    {
        var field = typeof(WebServerService).GetField("_pendingDisposals",
                BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_pendingDisposals moved — update the #440 tests");
        return (IDictionary)field.GetValue(server)!;
    }
}
