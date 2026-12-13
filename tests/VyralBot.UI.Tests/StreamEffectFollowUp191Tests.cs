using System.Net;
using System.Net.Http;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.StreamEffects;
using VyralBot.Core.Services.StreamStatus;
using VyralBot.Integrations.Lights;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #191 — held follow-ups from the PR #183 review:
///
///   1. CHEAPER ABORT PROBE: during a long inter-cycle flash delay the
///      mid-flash abort check must NOT re-read the full lights snapshot
///      every ≤50ms slice. The hot path probes the provider only
///      (lightweight single-key read); the full snapshot is read only at
///      start/abort/complete. Prompt abort (≤50ms slices) is preserved.
///   2. MID-SETPOWER PARTIAL STATE: when Provider=None lands mid-SetPower
///      batch, lights already toggled are restored to their pre-batch
///      power state, untouched lights are never attempted, and the result
///      text counts switched/restored/not-attempted honestly (never a
///      false "Lights on."). Since issue #403 the batch PUTs run
///      bounded-parallel (4): the in-flight wave completes and is
///      restored, lights still queued behind the semaphore re-probe the
///      abort check and are never attempted, and the counts reflect the
///      lights actually switched.
///   3. GATE EXCEPTION SANITIZATION: a throwing lights gate must not echo
///      the raw exception message into the Discord blocked reply — it may
///      embed credential/path/URL material. Only the generic reason goes
///      to chat.
/// </summary>
public class StreamEffectFollowUp191Tests
{
    // ── 1. provider-only abort probe on the delay hot path ──────────────

    [Fact]
    public async Task LightsManager_Flash_DelayWait_UsesProviderProbeOnly_NoSnapshotReads_AndStillAbortsPromptly()
    {
        var handler = new GatedHueHandler(gateFirstPut: false, priorOn: true);
        var snapshotReads = 0;
        var probeReads = 0;
        var provider = "Hue";
        // Counting full-snapshot config func: every call is one full
        // lights snapshot re-read (production: 12 KV reads incl. DPAPI
        // secret unwraps). The delay hot path must not call this — it
        // polls the provider-only probe instead (counted separately).
        Task<LightsConfig> Config() =>
            Task.FromResult(
                Interlocked.Increment(ref snapshotReads) >= 0 && provider == "Hue"
                    ? new LightsConfig("Hue", HueBridgeIp: "192.168.1.2", HueAppKey: "appkey",
                        HueLightIds: ["1"], FlashCooldownSeconds: 0)
                    : new LightsConfig("None"));
        Task<string> ProviderProbe()
        {
            Interlocked.Increment(ref probeReads);
            return Task.FromResult(provider);
        }

        var manager = new LightsManager(
            Config,
            handler,
            liveRegistry: new FollowUp191LiveRegistry(live: true),
            providerProbe: ProviderProbe);

        // Two cycles 5s apart: the flash sits in the inter-cycle delay.
        var flashTask = manager.FlashAsync("#FF00AA", times: 2, intervalMs: 5000);

        await handler.FirstPutCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var readsAfterFirstPut = Volatile.Read(ref snapshotReads);
        var probesAfterFirstPut = Volatile.Read(ref probeReads);
        Assert.True(readsAfterFirstPut >= 1, "expected the start-of-flash snapshot read");

        // Poll until several ≤50ms delay slices have demonstrably elapsed
        // with the provider unchanged (#228: the probe counter is the
        // signal — each slice probes once): the provider-only probe keeps
        // polling (prompt abort preserved), but the full snapshot is not
        // re-read across those slices.
        await WaitUntilAsync(
            () => Volatile.Read(ref probeReads) >= probesAfterFirstPut + 3, timeoutMs: 10000);
        Assert.True(Volatile.Read(ref probeReads) >= probesAfterFirstPut + 3,
            $"expected several probe polls during the delay wait, got {Volatile.Read(ref probeReads)} (baseline {probesAfterFirstPut})");
        Assert.Equal(readsAfterFirstPut, Volatile.Read(ref snapshotReads));
        Assert.True(Volatile.Read(ref probeReads) > probesAfterFirstPut,
            "expected the provider-only probe to poll during the delay wait");

        // Kill switch mid-delay: abort must still land promptly.
        provider = "None";
        var result = await flashTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.StartsWith("⚠️", result);
        Assert.Contains("stopped", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Flashed", result, StringComparison.Ordinal);
        Assert.Single(handler.Requests,
            r => r.Body != null && r.Body.Contains("\"alert\":\"select\"", StringComparison.Ordinal));
        Assert.Contains(handler.Requests,
            r => r.Body != null && r.Body.Contains("\"alert\":\"none\"", StringComparison.Ordinal));
    }

    // ── 2. mid-SetPower abort: restore toggled, skip the rest, count honestly ──

    [Fact]
    public async Task LightsManager_SetPower_ProviderFlippedMidBatch_RestoresSwitchedLights_SkipsRest_CountsHonestly()
    {
        // Six lights start OFF (priors served by the fake's GETs); the
        // batch asks for ON. Since issue #403 the batch PUTs run
        // bounded-parallel (4), so the first wave of 4 switch PUTs is
        // held genuinely in flight while the provider flips to None. The
        // in-flight wave completes and is restored to OFF; the two queued
        // lights re-probe the abort check after acquiring their slots and
        // are never attempted.
        var handler = new GatedHueHandler(gateFirstPut: false, priorOn: false, gateAllSwitchPuts: true);
        var config = new LightsConfig(
            "Hue", HueBridgeIp: "192.168.1.2", HueAppKey: "appkey",
            HueLightIds: ["1", "2", "3", "4", "5", "6"], PowerDebounceMs: 0);
        var manager = new LightsManager(
            () => Task.FromResult(config),
            handler,
            liveRegistry: new FollowUp191LiveRegistry(live: true));

        var powerTask = manager.SetPowerAsync(true);

        await handler.FourthPutStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        config = new LightsConfig("None"); // the kill switch, mid-batch
        handler.ReleaseFirstPut.TrySetResult();

        var result = await powerTask.WaitAsync(TimeSpan.FromSeconds(10));

        // Exactly eight PUTs: the in-flight wave of 4 switch-ons, then the
        // 4 restores back to OFF. Lights 5 and 6 are never attempted.
        var puts = handler.Requests.Where(r => r.Method == "PUT").ToList();
        var switchPuts = puts.Where(r => r.Body != null && r.Body.Contains("\"on\":true", StringComparison.Ordinal)).ToList();
        var restorePuts = puts.Where(r => r.Body != null && r.Body.Contains("\"on\":false", StringComparison.Ordinal)).ToList();
        Assert.Equal(8, puts.Count);
        Assert.Equal(4, switchPuts.Count);
        Assert.Equal(4, restorePuts.Count);
        Assert.All(restorePuts, r => Assert.Equal("{\"on\":false}", r.Body));
        Assert.DoesNotContain(puts, r => r.Url.Contains("/lights/5/", StringComparison.Ordinal)
            || r.Url.Contains("/lights/6/", StringComparison.Ordinal));
        // The restores went to exactly the lights that were switched.
        Assert.Equal(
            switchPuts.Select(r => r.Url).OrderBy(u => u, StringComparer.Ordinal).ToArray(),
            restorePuts.Select(r => r.Url).OrderBy(u => u, StringComparer.Ordinal).ToArray());

        // Honest partial-state reporting: stopped, counts, no false success.
        Assert.StartsWith("⚠️", result);
        Assert.Contains("stopped", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("4 of 6", result, StringComparison.Ordinal);
        Assert.Contains("4 restored", result, StringComparison.Ordinal);
        Assert.Contains("2 not attempted", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Lights on.", result, StringComparison.Ordinal);
    }

    // ── 3. gate exception text never reaches Discord unsanitized ────────

    [Fact]
    public async Task Dispatch_GateCheckThrowsWithSecretMaterial_RepliesGenericReasonOnly()
    {
        var data = new FakeDataService();
        var bus = new CapturingBus();
        const string secretMessage =
            "gate blew up opening C:\\Users\\streamer\\AppData\\Roaming\\VyralBot\\profiles\\stream.db " +
            "for https://user:s3cr3tpass@example.com:8443/lights?token=TOPSECRET&apikey=HUEAPPKEY99#frag " +
            "with Bearer BEARERTOKEN123 password=hunter2 " +
            "via http://192.168.1.2/api/HUEAPPKEY99/lights/1/state";

        var result = await StreamEffectPayloads.DispatchAsync(
            bus, data, "flashlights", ["flashlights", "#FF00AA", "3"],
            "discord", "lamps", "222222", "555666777",
            lightsGateCheck: _ => throw new InvalidOperationException(secretMessage));

        Assert.False(result.Executed);
        Assert.Contains("blocked", result.Reply, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("gate check failed", result.Reply, StringComparison.OrdinalIgnoreCase);

        // No credential, path or URL material from the exception may
        // reach the chat reply in any form.
        Assert.DoesNotContain("s3cr3tpass", result.Reply, StringComparison.Ordinal);
        Assert.DoesNotContain("TOPSECRET", result.Reply, StringComparison.Ordinal);
        Assert.DoesNotContain("HUEAPPKEY99", result.Reply, StringComparison.Ordinal);
        Assert.DoesNotContain("BEARERTOKEN123", result.Reply, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", result.Reply, StringComparison.Ordinal);
        Assert.DoesNotContain("Users", result.Reply, StringComparison.Ordinal);
        Assert.DoesNotContain("streamer", result.Reply, StringComparison.Ordinal);
        Assert.DoesNotContain("profiles", result.Reply, StringComparison.Ordinal);
        Assert.DoesNotContain("example.com", result.Reply, StringComparison.Ordinal);
        Assert.DoesNotContain("192.168.1.2", result.Reply, StringComparison.Ordinal);
        Assert.DoesNotContain("://", result.Reply, StringComparison.Ordinal);

        Assert.Empty(bus.Published);
        Assert.Empty(data.ModActions);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
    }

    // ── fakes ────────────────────────────────────────────────────────────

    /// <summary>In-memory live registry: Twitch live when <paramref name="live"/>.</summary>
    private sealed class FollowUp191LiveRegistry(bool live) : IStreamLiveRegistry
    {
        private readonly HashSet<string> _live = live
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Twitch" }
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public bool IsLive(string platform) => platform is not null && _live.Contains(platform);

        public void SetLive(string platform, bool isLive)
        {
            if (string.IsNullOrWhiteSpace(platform)) return;
            if (isLive) _live.Add(platform); else _live.Remove(platform);
        }

        public event EventHandler<string>? StreamLiveChanged { add { } remove { } }
    }

    /// <summary>Capturing bus that never dispatches (gate blocked before publish).</summary>
    private sealed class CapturingBus : IEventBus
    {
        public List<object> Published { get; } = new();

        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            Published.Add(@event!);
            return Task.CompletedTask;
        }

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
            => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }

        public int SubscriptionCount => 0;
    }

    /// <summary>
    /// Hue bridge fake: serves a fixed per-light prior state on GETs and
    /// can hold PUTs open on a gate so a test can flip the provider truly
    /// mid-effect — either just the first PUT (<paramref name="gateFirstPut"/>)
    /// or every switch-on PUT (<paramref name="gateAllSwitchPuts"/>, which
    /// stages a whole bounded parallel wave in flight, issue #403).
    /// Records every request.
    /// </summary>
    private sealed class GatedHueHandler(bool gateFirstPut, bool priorOn, bool gateAllSwitchPuts = false) : HttpMessageHandler
    {
        public List<(string Url, string Method, string? Body)> Requests { get; } = new();
        public TaskCompletionSource FirstPutStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FourthPutStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstPutCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstPut { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _puts;
        // Concurrent prior GETs (#216) may record at the same time.
        private readonly object _recordGate = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            lock (_recordGate)
                Requests.Add((request.RequestUri!.ToString(), request.Method.ToString(), body));

            if (request.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        priorOn
                            ? """{"state":{"on":true,"xy":[0.3,0.3],"bri":200}}"""
                            : """{"state":{"on":false,"xy":[0.3,0.3],"bri":200}}"""),
                };
            }

            var putNo = Interlocked.Increment(ref _puts);
            if (putNo == 1)
                FirstPutStarted.TrySetResult();
            if (putNo == 4)
                FourthPutStarted.TrySetResult();

            var gated = gateAllSwitchPuts
                ? body != null && body.Contains("\"on\":true", StringComparison.Ordinal)
                : gateFirstPut && putNo == 1;
            if (gated)
                await ReleaseFirstPut.Task.ConfigureAwait(false);
            if (putNo == 1)
                FirstPutCompleted.TrySetResult();

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]"),
            };
        }
    }
}
