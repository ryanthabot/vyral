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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Services.Currency;
using VyralBot.Core.Services.EventBus;
using VyralBot.Data.Entities;
using VyralBot.Integrations.Lights;
using VyralBot.Integrations.StreamStatus;
using VyralBot.UI.Services.VyralDeck;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #424 (round-20 performance residuals): five total-bound /
/// coalescing gaps left by earlier per-phase fixes.
/// 1. Hue SetPower restore (<c>RestoreToggledPowerAsync</c>) still awaits
///    each restore PUT sequentially though flash restores are bounded-parallel.
/// 2. Hue per-request deadline stacks: HttpClient 5s bounds headers, then
///    <c>ReadBoundedBodyAsync</c> starts a fresh 5s (&asymp;9.9s/request).
/// 3. WebServerService reap takes a fresh 5s on every call: in Stop it runs
///    before the shared teardown deadline exists (5+5 under the gate), and
///    in Start it reaps every port though refusal judges only the requested
///    port.
/// 4. DeckServer StopAsync stacks 2s (closes) + 5s (run wait) + 5s
///    (disposal) &asymp; 12s under a sync-blocking Dispose.
/// 5. Currency settings / unified-config cold misses have no single-flight:
///    every concurrent caller does its own SQLite read (+ default-create).
/// Each test below fails on the pre-fix shape for exactly that reason.
/// </summary>
public class HueIssue424Round20Tests
{
    private const string BridgeIp = "192.168.1.2";
    private const string AppKey = "HUEAPPKEY99";

    private static Task<(string? BridgeIp, string? AppKey, IReadOnlyList<string> LightIds)> HueConfig(
        IReadOnlyList<string> ids) =>
        Task.FromResult<(string? BridgeIp, string? AppKey, IReadOnlyList<string> LightIds)>(
            (BridgeIp, AppKey, ids));

    // ── 1. SetPower restore PUTs bounded-parallel, counts preserved ──────

    [Fact]
    public async Task Hue_SetPower_RestorePuts_AreBoundedParallel_PreservingCountsAndUnknownPriors()
    {
        // 8 lights: 1-7 switch on, 8 fails. Light 7's prior snapshot fails
        // (unknown prior, left as switched). Restores for 1-6 are delayed
        // 300ms each: sequential restore = 1800ms with max 1 in flight;
        // bounded-parallel (4) = ~600ms (2 waves). Counts must stay exact:
        // 7 of 8 switched, 6 restored, 1 not attempted, 1 unknown prior.
        var handler = new RestoreDelayHueHandler424(restoreDelayMs: 300);
        var client = new HueLightsClient(
            () => HueConfig(["1", "2", "3", "4", "5", "6", "7", "8"]), handler);

        var watch = Stopwatch.StartNew();
        var result = await client.SetPowerAsync(true);
        watch.Stop();

        Assert.Contains("7 of 8", result, StringComparison.Ordinal);
        Assert.Contains("6 restored", result, StringComparison.Ordinal);
        Assert.Contains("1 not attempted", result, StringComparison.Ordinal);
        Assert.Contains("1 switched light(s) left as switched", result, StringComparison.Ordinal);
        Assert.Equal(
            ["1", "2", "3", "4", "5", "6"],
            handler.RestorePuts.Select(p => LightIdOf(p.Url)).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.All(handler.RestorePuts, p => Assert.Equal("{\"on\":false}", p.Body));
        Assert.True(handler.MaxConcurrentRestores > 1,
            $"expected parallel restore PUTs, max in-flight was {handler.MaxConcurrentRestores}");
        Assert.True(handler.MaxConcurrentRestores <= 4,
            $"expected bounded restore concurrency (<=4), max in-flight was {handler.MaxConcurrentRestores}");
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(1400),
            $"SetPower took {watch.ElapsedMilliseconds}ms; 6 sequential 300ms restores alone would exceed 1800ms");
    }

    // ── 2. One per-request deadline covers headers + body ────────────────

    [Fact]
    public async Task Hue_HeadersAt4sThenTrickleBody_DeadlineIsTotalNotStacked5Plus5()
    {
        // Headers arrive after 4s; the body then trickles forever. A single
        // 5s per-request deadline aborts the body read at ~5s total; the
        // stacked shape (5s headers + fresh 5s body) waits ~9s.
        var handler = new SlowHeadersTrickleBodyHandler424(headerDelayMs: 4000);
        var client = new HueLightsClient(() => HueConfig([]), handler);

        var watch = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetLightsAsync());
        watch.Stop();

        Assert.Contains("could not be reached", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(7),
            $"request took {watch.ElapsedMilliseconds}ms; a stacked 5s+5s deadline would take ~9000ms, one shared 5s deadline ~5000ms");
    }

    private static string LightIdOf(string url)
    {
        var lightsAt = url.IndexOf("/lights/", StringComparison.Ordinal) + "/lights/".Length;
        var stateAt = url.IndexOf("/state", lightsAt, StringComparison.Ordinal);
        return url[lightsAt..stateAt];
    }

    /// <summary>
    /// Priors: light 7's snapshot errors (unknown prior), the rest OFF.
    /// Switch PUTs (<c>{"on":true}</c>): succeed except light 8 (error-in-200).
    /// Restore PUTs (<c>{"on":false}</c>): delayed, in-flight tracked.
    /// </summary>
    private sealed class RestoreDelayHueHandler424(int restoreDelayMs) : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<(string Url, string? Body)> _restores = [];
        private int _inFlightRestores;
        private int _maxRestores;

        public int MaxConcurrentRestores => Volatile.Read(ref _maxRestores);

        public List<(string Url, string? Body)> RestorePuts
        {
            get { lock (_gate) return _restores.ToList(); }
        }

        private static void ObserveMax(ref int slot, int value)
        {
            int seen;
            while (value > (seen = Volatile.Read(ref slot)))
            {
                if (Interlocked.CompareExchange(ref slot, value, seen) == seen)
                    break;
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();

            if (request.Method == HttpMethod.Get)
            {
                if (url.EndsWith("/lights/7", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            "[{\"error\":{\"type\":1,\"description\":\"snapshot unavailable\"}}]",
                            Encoding.UTF8, "application/json"),
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"state":{"on":false,"xy":[0.3,0.3],"bri":200}}""",
                        Encoding.UTF8, "application/json"),
                };
            }

            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var id = LightIdOf(url);

            if (body == "{\"on\":false}")
            {
                var inFlight = Interlocked.Increment(ref _inFlightRestores);
                ObserveMax(ref _maxRestores, inFlight);
                lock (_gate)
                    _restores.Add((url, body));
                try
                {
                    await Task.Delay(restoreDelayMs, ct).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref _inFlightRestores);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", Encoding.UTF8, "application/json"),
                };
            }

            if (id == "8")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "[{\"error\":{\"type\":1,\"description\":\"switch failed eight\"}}]",
                        Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json"),
            };
        }
    }

    /// <summary>Headers after a delay, then a body stream that never yields (honours its read token).</summary>
    private sealed class SlowHeadersTrickleBodyHandler424(int headerDelayMs) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(headerDelayMs, ct).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new TrickleStream424()),
            };
        }
    }

    private sealed class TrickleStream424 : Stream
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
            return 0; // unreachable unless the delay completes without cancellation
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>
/// WebServer reap (issue #424 item 3). Runs in
/// <see cref="SoundServiceBroadcasterCollectionDefinition"/> because the
/// start test drives the real server, which owns the process-wide
/// broadcast slot.
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class WebServerIssue424Round20Tests
{
    private const int HungPendingPort = 59991;

    // ── 3a. Stop: reap shares the single teardown deadline ───────────────

    [Fact]
    public async Task WebServer_Stop_HungReapPlusHungRunTask_ShareOneDeadline_NotStacked5Plus5()
    {
        var provider = CreateProvider();
        var server = new WebServerService(NullLogger<WebServerService>.Instance, provider);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            // A still-hung pending disposal from an earlier teardown, plus a
            // hung run task: pre-fix Stop pays a fresh 5s reap, then a fresh
            // 5s teardown after it (~10s under the lifecycle gate). Post-fix
            // both phases share the one monotonic teardown deadline (~5s).
            PendingDisposals(server)[HungPendingPort] = never.Task;
            SetField(server, "_isRunning", true);
            SetField(server, "_cts", new CancellationTokenSource());
            SetField(server, "_runTask", never.Task);
            SetField(server, "_generation", 1);

            var watch = Stopwatch.StartNew();
            await server.StopAsync().WaitAsync(TimeSpan.FromSeconds(20));
            watch.Stop();

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(7.5),
                $"StopAsync took {watch.ElapsedMilliseconds}ms; stacked reap-5s + teardown-5s would take ~10000ms, one shared deadline ~5000ms");
            Assert.True(PendingDisposals(server).Contains(HungPendingPort),
                "the still-hung pending disposal must stay tracked after the shared-deadline timeout");
        }
        finally
        {
            try { server.Dispose(); } catch { }
            provider.Dispose();
        }
    }

    // ── 3b. Start: reap only the requested explicit port ─────────────────

    [Fact]
    public async Task WebServer_Start_HungPendingOnOtherPort_DoesNotDelayStartOnRequestedPort()
    {
        var provider = CreateProvider();
        var server = new WebServerService(NullLogger<WebServerService>.Instance, provider);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var freePort = GetFreePort();
        try
        {
            // The hung pending disposal sits on another port: refusal judges
            // only the requested port, so the start must not pay the reap
            // bound for it. Pre-fix the reap-all waits its full 5s first.
            PendingDisposals(server)[HungPendingPort] = never.Task;

            var watch = Stopwatch.StartNew();
            var started = await server.StartAsync(freePort).WaitAsync(TimeSpan.FromSeconds(20));
            watch.Stop();

            Assert.True(started, "start on a free port was refused despite the pending disposal being on another port");
            Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(3500),
                $"start took {watch.ElapsedMilliseconds}ms; reaping another port's hung disposal first would take >=5000ms");
        }
        finally
        {
            // Drop the staged hung entry so cleanup stop is not itself
            // delayed by the (by-design) reap retry.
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
            ?? throw new InvalidOperationException("_pendingDisposals moved — update the #424 tests");
        return (IDictionary)field.GetValue(server)!;
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"field {name} not found — update the #424 tests");
        field.SetValue(target, value);
    }

    private static int GetFreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

/// <summary>DeckServer StopAsync total budget (issue #424 item 4).</summary>
public class DeckIssue424Round20Tests
{
    [Fact]
    public async Task DeckServer_Stop_StalledCloseHungRunHungDisposal_ShareOneTotalBudget_Not2Plus5Plus5()
    {
        var server = CreateServer();
        var stalled = new StalledCloseSocket424();
        WebApplication? stagedApp = null;
        Task? stopTask = null;
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddSingleton<HangingDisposable424>();
            stagedApp = builder.Build();
            _ = stagedApp.Services.GetRequiredService<HangingDisposable424>();

            AddClient(server, stalled);
            SetField(server, "_isRunning", true);
            SetField(server, "_cts", new CancellationTokenSource());
            SetField(server, "_runTask", new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task);
            SetField(server, "_app", stagedApp);
            SetField(server, "_port", DeckServer.DefaultPort);

            // Pre-fix: stalled close (2s) + hung run wait (5s) + hung
            // disposal (5s) stack to ~12s — and Dispose sync-blocks on the
            // same path. Post-fix all phases share one total budget (~5s).
            var watch = Stopwatch.StartNew();
            stopTask = server.StopAsync();
            var winner = await Task.WhenAny(stopTask, Task.Delay(TimeSpan.FromSeconds(8)));
            watch.Stop();

            Assert.True(winner == stopTask,
                $"StopAsync did not complete within 8s (status={stopTask.Status}); stacked 2s+5s+5s phases take ~12s, one shared budget ~5s");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8),
                $"StopAsync took {watch.ElapsedMilliseconds}ms; stacked phases would take ~12000ms");
            await stopTask; // must not fault
            Assert.False(server.IsRunning);
        }
        finally
        {
            stalled.Abort();
            try { server.Dispose(); } catch { }
            _ = stagedApp; // disposal hangs by design; never awaited here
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
            ?? throw new InvalidOperationException("DeckClientConnection nested type not found — update the #424 tests");
        var ctor = connectionType.GetConstructor(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                binder: null,
                types: [typeof(WebSocket), typeof(string), typeof(string)],
                modifiers: null)
            ?? throw new InvalidOperationException("DeckClientConnection constructor not found — update the #424 tests");
        var connection = ctor.Invoke([socket, "token-424", "StalledPhone"]);

        var clientsField = typeof(DeckServer).GetField("_clients", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_clients field not found — update the #424 tests");
        var clients = (IDictionary)(clientsField.GetValue(server)
            ?? throw new InvalidOperationException("_clients was null"));
        clients[connection] = (byte)0;
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"field {name} not found — update the #424 tests");
        field.SetValue(target, value);
    }

    private sealed class HangingDisposable424 : IAsyncDisposable
    {
        private readonly TaskCompletionSource _never =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask DisposeAsync() => new(_never.Task);
    }

    /// <summary>Open socket whose CloseAsync stalls until its token cancels (or it is aborted).</summary>
    private sealed class StalledCloseSocket424 : WebSocket
    {
        private WebSocketState _state = WebSocketState.Open;
        private readonly CancellationTokenSource _abortCts = new();

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort()
        {
            _state = WebSocketState.Aborted;
            try { _abortCts.Cancel(); } catch { }
        }

        public override async Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _abortCts.Token);
            await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token).ConfigureAwait(false);
            _state = WebSocketState.Closed;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public override void Dispose()
        {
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

/// <summary>Currency cold-miss single-flight (issue #424 item 5).</summary>
public class CurrencyIssue424Round20Tests
{
    [Fact]
    public async Task Currency_GetSettings_ColdMissConcurrentCallers_SingleFlightReadAndDefaultCreate()
    {
        // Cold cache, no stored settings: the first read is gated. Every
        // concurrent caller must coalesce behind one load — pre-fix each
        // caller issues its own SQLite read and its own default-create save.
        // (Calling the async method N times runs each synchronously to its
        // first incomplete await, so the entry counts are deterministic
        // before the gate is released.)
        var data = new GatedSettingsData424();
        var currency = CreateCurrency(data);

        var fills = new List<Task<CurrencySetting?>>();
        for (var i = 0; i < 12; i++)
            fills.Add(currency.GetSettingsAsync());

        var readsAtGate = data.SettingsReads;
        data.ReleaseSettingsGate();

        var results = await Task.WhenAll(fills).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(readsAtGate == 1,
            $"expected exactly 1 settings read in flight behind the single-flight gate, got {readsAtGate} concurrent cold-miss reads");
        Assert.Equal(1, data.SettingsReads);
        Assert.Equal(1, data.SettingsSaves);
        Assert.All(results, r => Assert.Equal("Points", r?.CurrencyName));
    }

    [Fact]
    public async Task Currency_IsUnifiedBalancesEnabled_ColdMissConcurrentCallers_SingleFlightConfigRead()
    {
        // Same stampede on the unified-balances config cache, exercised via
        // ConsolidateViewerBalancesAsync (its first step is the config
        // check; the fake reports no linked accounts, so it then returns).
        var data = new GatedSettingsData424();
        var currency = CreateCurrency(data);

        var calls = new List<Task>();
        for (var i = 0; i < 12; i++)
            calls.Add(currency.ConsolidateViewerBalancesAsync("viewer-424"));

        var readsAtGate = data.ConfigReads;
        data.ReleaseConfigGate();

        await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(readsAtGate == 1,
            $"expected exactly 1 unified-config read in flight behind the single-flight gate, got {readsAtGate} concurrent cold-miss reads");
        Assert.Equal(1, data.ConfigReads);
    }

    // The fake subclasses the shared wave fake and overrides only the two
    // reads under test.
    private static CurrencyService CreateCurrency(GatedSettingsData424 data) => new(
        NullLogger<CurrencyService>.Instance, data,
        new StubBoost424(), new StubLoyalty424());

    private sealed class GatedSettingsData424 : Wave2TestDataService
    {
        private readonly TaskCompletionSource _settingsGate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _configGate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _settingsReads;
        private int _settingsSaves;
        private int _configReads;

        public int SettingsReads => Volatile.Read(ref _settingsReads);
        public int SettingsSaves => Volatile.Read(ref _settingsSaves);
        public int ConfigReads => Volatile.Read(ref _configReads);

        public void ReleaseSettingsGate() => _settingsGate.TrySetResult();
        public void ReleaseConfigGate() => _configGate.TrySetResult();

        public override async Task<CurrencySetting?> GetCurrencySettingsAsync()
        {
            Interlocked.Increment(ref _settingsReads);
            await _settingsGate.Task.ConfigureAwait(false);
            return null; // no stored settings: the loader must create defaults (once)
        }

        public override Task SaveCurrencySettingsAsync(CurrencySetting settings)
        {
            Interlocked.Increment(ref _settingsSaves);
            return Task.CompletedTask;
        }

        public override async Task<string?> GetConfigValueAsync(string key)
        {
            Interlocked.Increment(ref _configReads);
            await _configGate.Task.ConfigureAwait(false);
            return "true";
        }

        public override Task<IEnumerable<VyralBot.Data.Entities.LinkedAccount>> GetLinkedAccountsByViewerIdAsync(string viewerId)
            => Task.FromResult(Enumerable.Empty<VyralBot.Data.Entities.LinkedAccount>());
    }

    private sealed class StubBoost424 : ICurrencyBoostService
    {
        public Task<double> GetActiveMultiplierAsync(string? platform = null) => Task.FromResult(1.0);
        public Task<CurrencyBoost> StartBoostAsync(double multiplier, int durationMinutes, string reason, string source = "Manual", string? platform = null) => throw new NotImplementedException();
        public Task<bool> EndBoostAsync(string boostId) => throw new NotImplementedException();
        public Task<IEnumerable<CurrencyBoost>> GetActiveBoostsAsync(string? platform = null) => throw new NotImplementedException();
        public Task<IEnumerable<CurrencyBoost>> GetBoostHistoryAsync(int limit = 50) => throw new NotImplementedException();
        public Task ExpireBoostsAsync() => throw new NotImplementedException();
        public Task<CurrencyBoost?> TriggerHypeTrainBoostAsync(string platform, int level) => throw new NotImplementedException();
    }

    private sealed class StubLoyalty424 : ILoyaltyTierService
    {
        public Task<double> GetTierMultiplierAsync(string username, string platform) => Task.FromResult(1.0);
        public Task<IEnumerable<LoyaltyTier>> GetTiersAsync() => throw new NotImplementedException();
        public Task<LoyaltyTier?> GetUserTierAsync(string username, string platform) => throw new NotImplementedException();
        public Task<LoyaltyTier?> GetNextTierAsync(string username, string platform) => throw new NotImplementedException();
        public Task<LoyaltyTier?> EvaluateTierAsync(int totalEarned) => throw new NotImplementedException();
        public Task SaveTierAsync(LoyaltyTier tier) => throw new NotImplementedException();
        public Task DeleteTierAsync(string id) => throw new NotImplementedException();
    }
}
