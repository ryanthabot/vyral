using System.Net.Http;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.StreamEffects;
using VyralBot.Core.Services.StreamStatus;
using VyralBot.Integrations.Lights;
using VyralBot.Integrations.StreamDeck;
using VyralBot.UI.Services;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #89 guardrail contract (PM defaults, 2026-12-12) for chat- and
/// workflow-triggered physical lights (vision.md "Chat control of physical
/// devices"): Provider=None is the kill switch on every path; chat /
/// workflow / deck effects are blocked while offline, require an explicit
/// non-empty Hue LightIds selection, respect a per-verb flash cooldown
/// (default 3s, streamer-editable) and a 1s SetPower debounce; the
/// Settings-page manual test is exempt from the offline/selection gates.
/// No currency is charged (tier gating is the chat cost).
///
/// These tests pin the gate at LightsManager — the one seam behind the
/// Discord subscriber, the workflow ILightsService adapter and the deck —
/// exercising the real manager (and the real subscriber/adapter over it),
/// never a fake that bypasses the gate. Against the pre-fix code the
/// gated cases failed: empty LightIds meant EVERY reachable light,
/// SetPower had no debounce, a completed flash imposed no cooldown, and
/// neither provider state nor live state was consulted on the path.
/// </summary>
public class LightsDeviceGuardrailTests
{
    private static Task<(string? BridgeIp, string? AppKey, IReadOnlyList<string> LightIds)> HueConfig(
        IReadOnlyList<string>? ids = null) =>
        Task.FromResult<(string? BridgeIp, string? AppKey, IReadOnlyList<string> LightIds)>(
            ("192.168.1.2", "appkey", ids ?? (IReadOnlyList<string>)[]));

    private static RecordingHandler HueHandler() => new((req, _) =>
    {
        if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/lights", StringComparison.Ordinal))
            return RecordingHandler.Json(
                """{"1":{"name":"Desk","state":{"on":true,"reachable":true}},"2":{"name":"Ambient","state":{"on":false,"reachable":true}}}""");
        if (req.Method == HttpMethod.Get)
            return RecordingHandler.Json("""{"state":{"on":true,"xy":[0.3,0.3],"bri":200}}""");
        return RecordingHandler.Ok();
    });

    // ── allow-list: empty LightIds must NOT mean "every light" (gated) ──

    [Fact]
    public async Task Hue_Flash_EmptyLightIds_MustNotFlashEveryReachableLight()
    {
        var handler = HueHandler();
        var client = new HueLightsClient(() => HueConfig(), handler);

        var result = await client.FlashAsync("#FF00AA", times: 2, intervalMs: 50);

        Assert.StartsWith("⚠️", result);
        Assert.DoesNotContain("Flashed", result, StringComparison.Ordinal);
        Assert.DoesNotContain(handler.Requests, r => r.Method == "PUT");
    }

    [Fact]
    public async Task Hue_SetPower_EmptyLightIds_MustNotControlEveryReachableLight()
    {
        var handler = HueHandler();
        var client = new HueLightsClient(() => HueConfig(), handler);

        var result = await client.SetPowerAsync(false);

        Assert.StartsWith("⚠️", result);
        Assert.DoesNotContain("Lights off.", result, StringComparison.Ordinal);
        Assert.DoesNotContain(handler.Requests, r => r.Method == "PUT");
    }

    [Fact]
    public async Task HueManager_GatedFlash_EmptyLightIds_FailsClosedEvenWhenLive()
    {
        var handler = HueHandler();
        var manager = new LightsManager(
            () => Task.FromResult(new LightsConfig(
                "Hue", HueBridgeIp: "192.168.1.2", HueAppKey: "appkey", HueLightIds: [])),
            handler, liveRegistry: new GuardrailLiveRegistry(live: true));

        var result = await manager.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.StartsWith("⚠️", result);
        Assert.Contains("No lights selected", result, StringComparison.Ordinal);
        Assert.DoesNotContain(handler.Requests, r => r.Method == "PUT");
    }

    // ── Settings manual test exemption (PM) ─────────────────────────────

    [Fact]
    public async Task SettingsManualTest_Offline_FlashStillFires()
    {
        var (manager, handler) = WebhookManager(live: false);

        var result = await manager.FlashAsync("#FF00AA", times: 1, intervalMs: 50, settingsManualTest: true);

        Assert.Contains("triggered", result, StringComparison.OrdinalIgnoreCase);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task SettingsManualTest_EmptyLightIds_UsesConfiguredSelectionAsToday()
    {
        // Offline + empty selection: the gated path refuses both ways, the
        // streamer's local test button uses the selection as today
        // (empty = every reachable light, Hue fallback).
        var handler = HueHandler();
        var manager = new LightsManager(
            () => Task.FromResult(new LightsConfig(
                "Hue", HueBridgeIp: "192.168.1.2", HueAppKey: "appkey", HueLightIds: [])),
            handler, liveRegistry: new GuardrailLiveRegistry(live: false));

        var result = await manager.FlashAsync("#FF00AA", times: 1, intervalMs: 50, settingsManualTest: true);

        Assert.Contains("Flashed 2 light", result, StringComparison.Ordinal);
        Assert.Contains(handler.Requests, r => r.Method == "PUT");
    }

    [Fact]
    public async Task SettingsManualTest_ProviderNone_StillBlocked()
    {
        // The provider opt-in is the kill switch — even the exempt local
        // test button gets nothing when no provider is configured.
        var handler = new RecordingHandler((_, _) => RecordingHandler.Ok());
        var manager = new LightsManager(
            () => Task.FromResult(new LightsConfig("None")),
            handler, liveRegistry: new GuardrailLiveRegistry(live: true));

        var result = await manager.FlashAsync("#FF00AA", times: 1, intervalMs: 50, settingsManualTest: true);

        Assert.StartsWith("⚠️", result);
        Assert.Contains("not configured", result, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(handler.Requests);
    }

    // ── LightsManager debounce / cooldown (shared seam) ─────────────────

    private static (LightsManager Manager, RecordingHandler Handler) WebhookManager(
        bool live = true, int flashCooldownSeconds = LightsManager.DefaultFlashCooldownSeconds)
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Ok());
        var manager = new LightsManager(
            () => Task.FromResult(new LightsConfig(
                "Webhook", WebhookUrl: "http://example.com/lights",
                FlashCooldownSeconds: flashCooldownSeconds)),
            handler,
            liveRegistry: new GuardrailLiveRegistry(live));
        return (manager, handler);
    }

    [Fact]
    public async Task LightsManager_SetPower_RapidRepeat_MustBeDebounced()
    {
        var (manager, handler) = WebhookManager();

        var first = await manager.SetPowerAsync(true);
        var second = await manager.SetPowerAsync(false);

        Assert.Equal("💡 Lights on.", first);
        Assert.StartsWith("⚠️", second);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task LightsManager_Flash_ImmediateRepeatAfterCompletion_MustBeCooldownBlocked()
    {
        var (manager, handler) = WebhookManager();

        var first = await manager.FlashAsync("#FF00AA", times: 1, intervalMs: 50);
        var second = await manager.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.Contains("triggered", first, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("⚠️", second);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task LightsManager_FlashCooldownZero_SecondFlashAllowed_ConfigIsStreamerEditable()
    {
        // The cooldown comes from config: a streamer-set 0 disables it.
        var (manager, handler) = WebhookManager(flashCooldownSeconds: 0);

        var first = await manager.FlashAsync("#FF00AA", times: 1, intervalMs: 50);
        var second = await manager.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.Contains("triggered", first, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("triggered", second, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task LightsManager_Offline_BlocksFlashAndPower()
    {
        var (manager, handler) = WebhookManager(live: false);

        var flash = await manager.FlashAsync("#FF00AA", times: 1, intervalMs: 50);
        var power = await manager.SetPowerAsync(true);

        Assert.StartsWith("⚠️", flash);
        Assert.Contains("offline", flash, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("⚠️", power);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task WorkflowPath_SetPower_RapidRepeat_MustBeDebouncedViaAdapter()
    {
        // The workflow lights nodes reach the lights through
        // LightsServiceAdapter over the same LightsManager singleton the
        // Discord subscriber uses — the gate must apply there too, not
        // only on the chat path.
        var (manager, handler) = WebhookManager();
        ILightsService adapter = new LightsServiceAdapter(manager);

        var first = await adapter.SetPowerAsync(true);
        var second = await adapter.SetPowerAsync(true);

        Assert.True(first.Success, first.Message);
        Assert.False(second.Success, second.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task WorkflowPath_ProviderNone_BlocksViaAdapter()
    {
        // Provider=None is the kill switch: the workflow path fails too.
        var handler = new RecordingHandler((_, _) => RecordingHandler.Ok());
        var manager = new LightsManager(
            () => Task.FromResult(new LightsConfig("None")),
            handler, liveRegistry: new GuardrailLiveRegistry(live: true));
        ILightsService adapter = new LightsServiceAdapter(manager);

        var flash = await adapter.FlashAsync("#FF00AA", 1, 50);
        var power = await adapter.SetPowerAsync(true);

        Assert.False(flash.Success);
        Assert.Contains("not configured", flash.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(power.Success);
        Assert.Empty(handler.Requests);
    }

    // ── Discord subscriber path: Provider=None kill + offline gate ─────

    [Fact]
    public async Task StreamEffectSubscriber_ProviderNone_MustNotFireLights()
    {
        var h = await StartedSubscriberPathAsync(live: true, provider: "None");

        await h.Bus.PublishAsync(Effect("LightFlash", "{}"));
        await h.Bus.PublishAsync(Effect("LightScene", "{\"state\":\"off\"}"));

        Assert.Empty(h.Handler.Requests);
    }

    [Fact]
    public async Task StreamEffectSubscriber_NoLivePlatform_MustNotFireLightsWhileOffline()
    {
        // Every stream platform offline (the 24/7 Discord bot still
        // receives the command). Vision: nothing fires from chat while
        // the stream is offline on every connected platform.
        var h = await StartedSubscriberPathAsync(live: false, provider: "Webhook");

        await h.Bus.PublishAsync(Effect("LightFlash", "{}"));

        Assert.Empty(h.Handler.Requests);
    }

    [Fact]
    public async Task StreamEffectSubscriber_LiveAndProviderConfigured_FiresLights()
    {
        // Positive control: the gate must not become always-block. Live +
        // provider configured → the flash goes out.
        var h = await StartedSubscriberPathAsync(live: true, provider: "Webhook");

        await h.Bus.PublishAsync(Effect("LightFlash", "{}"));

        Assert.Single(h.Handler.Requests);
    }

    // ── config defaults (PM values, streamer-editable) ──────────────────

    [Fact]
    public async Task Snapshot_MissingCooldownKeys_UsesPmDefaults_3sAnd1000ms()
    {
        var config = new StreamEffectsConfigService(new Wave2TestDataService());

        var snapshot = await config.GetSnapshotAsync();

        Assert.Equal(3, snapshot.FlashCooldownSeconds);
        Assert.Equal(1000, snapshot.PowerDebounceMs);
    }

    [Fact]
    public async Task Snapshot_ConfiguredCooldownKeys_AreParsed_AndGarbageFallsBack()
    {
        var data = new Wave2TestDataService();
        data.ConfigValues[StreamEffectsConfigService.FlashCooldownSecondsKey] = "9";
        data.ConfigValues[StreamEffectsConfigService.PowerDebounceMsKey] = "250";
        var config = new StreamEffectsConfigService(data);

        var snapshot = await config.GetSnapshotAsync();

        Assert.Equal(9, snapshot.FlashCooldownSeconds);
        Assert.Equal(250, snapshot.PowerDebounceMs);

        data.ConfigValues[StreamEffectsConfigService.FlashCooldownSecondsKey] = "soon";
        data.ConfigValues[StreamEffectsConfigService.PowerDebounceMsKey] = "lots";
        var fallback = await config.GetSnapshotAsync();

        Assert.Equal(StreamEffectsConfigService.DefaultFlashCooldownSeconds, fallback.FlashCooldownSeconds);
        Assert.Equal(StreamEffectsConfigService.DefaultPowerDebounceMs, fallback.PowerDebounceMs);
    }

    private static StreamEffectEvent Effect(string effectType, string payload) => new()
    {
        Source = "test",
        EffectType = effectType,
        Payload = payload,
        RequestedBy = "mod",
        ChannelId = "chan-1",
    };

    /// <summary>
    /// The production wiring in miniature: StreamEffectSubscriber over the
    /// real LightsManager whose config func re-reads the StreamEffects
    /// snapshot per call (exactly as App.xaml.cs registers it), backed by a
    /// counting webhook handler instead of the network.
    /// </summary>
    private static async Task<SubscriberHarness> StartedSubscriberPathAsync(bool live, string provider)
    {
        var data = new Wave2TestDataService();
        data.ConfigValues[StreamEffectsConfigService.LightsProviderKey] = provider;
        data.ConfigValues[StreamEffectsConfigService.WebhookUrlKey] = "http://example.com/lights";

        var config = new StreamEffectsConfigService(data);
        var handler = new RecordingHandler((_, _) => RecordingHandler.Ok());
        var manager = new LightsManager(async () =>
        {
            var s = await config.GetSnapshotAsync();
            return new LightsConfig(s.Provider, s.BridgeIp, s.AppKey, s.LightIds, s.WebhookUrl, s.WebhookToken,
                FlashCooldownSeconds: s.FlashCooldownSeconds, PowerDebounceMs: s.PowerDebounceMs);
        }, handler, liveRegistry: new GuardrailLiveRegistry(live));

        var bus = new GuardrailCapturingBus();
        var subscriber = new StreamEffectSubscriber(
            bus, manager, new GuardrailDeckService(), config,
            NullLogger<StreamEffectSubscriber>.Instance);
        await subscriber.StartAsync();
        return new SubscriberHarness(bus, handler);
    }

    private sealed record SubscriberHarness(GuardrailCapturingBus Bus, RecordingHandler Handler);

    /// <summary>In-memory live registry: Twitch live when <paramref name="live"/>, nothing live otherwise.</summary>
    private sealed class GuardrailLiveRegistry(bool live) : IStreamLiveRegistry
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

    private sealed class GuardrailCapturingBus : IEventBus
    {
        private Func<StreamEffectEvent, Task>? _handler;

        public async Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            if (@event is StreamEffectEvent effect && _handler is not null)
                await _handler(effect);
        }

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            if (typeof(TEvent) == typeof(StreamEffectEvent))
                _handler = (Func<StreamEffectEvent, Task>)(object)handler;
            return Task.FromResult(Guid.NewGuid());
        }

        public void Unsubscribe(Guid subscriptionId) { }

        public int SubscriptionCount => _handler is null ? 0 : 1;
    }

    private sealed class GuardrailDeckService : IStreamDeckService
    {
        public Task<List<StreamDeckAction>> GetActionsAsync()
            => Task.FromResult(new List<StreamDeckAction>());

        public Task<StreamDeckResult> SaveActionAsync(string name, string uri)
            => Task.FromResult(new StreamDeckResult(true, "ok"));

        public Task DeleteActionAsync(string id) => Task.CompletedTask;

        public Task<string> TriggerAsync(string actionIdOrName)
            => Task.FromResult("ok deck");
    }
}
