using System.Net;
using System.Net.Http;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Moderation;
using VyralBot.Core.Services.StreamEffects;
using VyralBot.Core.Services.StreamStatus;
using VyralBot.Data.Entities;
using VyralBot.Integrations.Lights;
using VyralBot.Integrations.StreamDeck;
using VyralBot.UI.Services;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #139 follow-ups from the PR #135 review:
///
///   1. MID-FLASH KILL: saving Provider=None while a Hue flash is already
///      running must abort the flash promptly — no further flash toggles —
///      and restore the pre-flash light state. (Today the LightsManager
///      gate is re-read only per NEW call: the in-flight Hue loop keeps
///      flashing to completion on the frozen snapshot.)
///   2. DISCORD REPLY HONESTY: when the guardrail gate would reject an
///      effect (here Provider=None), the Discord reply must say **blocked**
///      with the reason — not claim **triggered** — and no
///      audit-as-executed row may be written.
///
/// Test 2 wires the real production stack in miniature (router → synchronous
/// bus → StreamEffectSubscriber → real LightsManager over a counting HTTP
/// handler), mirroring LightsDeviceGuardrailTests.StartedSubscriberPathAsync.
/// </summary>
public class StreamEffectFollowUp139Tests
{
    private const string BotId = "bot-1";
    private const string ChannelId = "555666777";
    private const string ModSender = "222222";

    // ── 1a. flip Provider=None while the first flash PUT is in flight ────

    [Fact]
    public async Task LightsManager_Flash_ProviderFlippedToNoneMidFlash_AbortsAndRestores()
    {
        var handler = new GatedHueHandler(gateFirstFlashPut: true);
        var config = HueLiveConfig();
        var manager = new LightsManager(
            () => Task.FromResult(config),
            handler,
            liveRegistry: new FollowUpLiveRegistry(live: true));

        var flashTask = manager.FlashAsync("#FF00AA", times: 5, intervalMs: 50);

        // Wait until cycle 1's flash PUT is actually inside the handler,
        // then flip the provider to None (the kill switch) mid-flash and
        // release the gated PUT.
        await handler.FirstFlashPutStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        config = new LightsConfig("None");
        handler.ReleaseFirstFlashPut.TrySetResult();

        var result = await flashTask.WaitAsync(TimeSpan.FromSeconds(10));

        // No further toggles after the kill: exactly the one in-flight
        // flash PUT, then the restore PUT for the single light.
        Assert.Single(handler.Requests,
            r => r.Body != null && r.Body.Contains("\"alert\":\"select\"", StringComparison.Ordinal));
        var restore = Assert.Single(handler.Requests,
            r => r.Body != null && r.Body.Contains("\"alert\":\"none\"", StringComparison.Ordinal));
        Assert.EndsWith("/lights/1/state", restore.Url);
        Assert.Contains("\"on\":true", restore.Body);
        Assert.Contains("\"xy\":[0.3,0.3]", restore.Body);

        // The result must report the stop, not a completed 5x flash.
        Assert.StartsWith("⚠️", result);
        Assert.Contains("stopped", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Flashed", result, StringComparison.Ordinal);
    }

    // ── 1b. flip Provider=None during a long inter-cycle delay ───────────

    [Fact]
    public async Task LightsManager_Flash_ProviderFlippedDuringLongDelay_AbortsPromptly()
    {
        var handler = new GatedHueHandler(gateFirstFlashPut: false);
        var config = HueLiveConfig();
        var manager = new LightsManager(
            () => Task.FromResult(config),
            handler,
            liveRegistry: new FollowUpLiveRegistry(live: true));

        // Two cycles 5s apart: a prompt abort must not sit out the delay.
        var flashTask = manager.FlashAsync("#FF00AA", times: 2, intervalMs: 5000);

        await handler.FirstFlashPutCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        config = new LightsConfig("None");

        var result = await flashTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Single(handler.Requests,
            r => r.Body != null && r.Body.Contains("\"alert\":\"select\"", StringComparison.Ordinal));
        Assert.Contains(handler.Requests, r => r.Body != null && r.Body.Contains("\"alert\":\"none\"", StringComparison.Ordinal));
        Assert.StartsWith("⚠️", result);
        Assert.Contains("stopped", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Flashed", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HueClient_ShouldAbortFlippedMidFlash_StopsAndRestores()
    {
        // The loop mechanism itself, without the manager: the injected
        // abort probe flips while the first flash PUT is gated in flight.
        var handler = new GatedHueHandler(gateFirstFlashPut: true);
        var aborted = false;
        var client = new HueLightsClient(
            () => Task.FromResult<(string? BridgeIp, string? AppKey, IReadOnlyList<string> LightIds)>(
                ("192.168.1.2", "appkey", ["1"])),
            handler,
            shouldAbort: () => Task.FromResult(aborted));

        var flashTask = client.FlashAsync("#FF00AA", times: 4, intervalMs: 50);

        await handler.FirstFlashPutStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        aborted = true;
        handler.ReleaseFirstFlashPut.TrySetResult();

        var result = await flashTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Single(handler.Requests,
            r => r.Body != null && r.Body.Contains("\"alert\":\"select\"", StringComparison.Ordinal));
        Assert.Single(handler.Requests,
            r => r.Body != null && r.Body.Contains("\"alert\":\"none\"", StringComparison.Ordinal));
        Assert.StartsWith("⚠️", result);
        Assert.Contains("stopped", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Flashed", result, StringComparison.Ordinal);
    }

    private static LightsConfig HueLiveConfig() => new(
        "Hue", HueBridgeIp: "192.168.1.2", HueAppKey: "appkey", HueLightIds: ["1"],
        FlashCooldownSeconds: 0);

    // ── 2. Discord reply honesty when the gate blocks (Provider=None) ────

    [Fact]
    public async Task DiscordRouter_ProviderNone_RepliesBlockedNotTriggered_AndWritesNoAudit()
    {
        var h = await StartedDiscordHarnessAsync(provider: "None", live: true);
        h.Roles.Store[ModSender] = "Mod";

        var reply = await h.Router.TryHandleAsync(Ctx("!flashlights #00FFAA 3", senderId: ModSender, username: "lamps"));

        Assert.NotNull(reply);
        Assert.Contains("blocked", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not configured", reply, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("triggered", reply, StringComparison.OrdinalIgnoreCase);

        // No audit-as-executed: a blocked effect writes no streamfx row.
        Assert.Empty(h.Data.ModActions);

        // And nothing reached the lights provider.
        Assert.Empty(h.Handler.Requests);
    }

    // ── 2 (cont). pinned blocked reply per gate reason ────────────────────

    [Fact]
    public async Task DiscordRouter_Offline_RepliesBlockedWithOfflineReason_NoAuditNoPublish()
    {
        var h = await StartedDiscordHarnessAsync(live: false, provider: "Webhook");
        h.Roles.Store[ModSender] = "Mod";

        var reply = await h.Router.TryHandleAsync(Ctx("!flashlights #00FFAA 3"));

        Assert.Contains("blocked", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("offline", reply, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("triggered", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(h.Data.ModActions);
        Assert.Empty(h.Bus.Published);
        Assert.Empty(h.Handler.Requests);
    }

    [Fact]
    public async Task DiscordRouter_EmptyHueAllowList_RepliesBlockedWithNoLightsReason_NoAuditNoPublish()
    {
        var h = await StartedDiscordHarnessAsync(live: true, provider: "Hue", hueConfigured: true);
        h.Roles.Store[ModSender] = "Mod";

        var reply = await h.Router.TryHandleAsync(Ctx("!flashlights #00FFAA 3"));

        Assert.Contains("blocked", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("No lights selected", reply, StringComparison.Ordinal);
        Assert.DoesNotContain("triggered", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(h.Data.ModActions);
        Assert.Empty(h.Bus.Published);
        Assert.Empty(h.Handler.Requests);
    }

    [Fact]
    public async Task DiscordRouter_FlashCooldown_RepliesBlockedWithCooldownReason_NoAuditNoPublish()
    {
        var h = await StartedDiscordHarnessAsync(live: true, provider: "Webhook");
        h.Roles.Store[ModSender] = "Mod";

        // An admitted flash starts the cooldown window (default 3s).
        var admitted = await h.Manager.FlashAsync("#FF00AA", times: 1, intervalMs: 50);
        Assert.Contains("triggered", admitted, StringComparison.OrdinalIgnoreCase);
        Assert.Single(h.Handler.Requests);

        var reply = await h.Router.TryHandleAsync(Ctx("!flashlights #00FFAA 3"));

        Assert.Contains("blocked", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cooldown", reply, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("triggered", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(h.Data.ModActions);
        Assert.Empty(h.Bus.Published);
        Assert.Single(h.Handler.Requests); // still only the admitted flash
    }

    [Fact]
    public async Task DiscordRouter_PowerDebounce_RepliesBlockedWithDebouncedReason_NoAuditNoPublish()
    {
        var h = await StartedDiscordHarnessAsync(live: true, provider: "Webhook");
        h.Roles.Store[ModSender] = "SeniorMod";

        var admitted = await h.Manager.SetPowerAsync(true);
        Assert.Equal("💡 Lights on.", admitted);

        var reply = await h.Router.TryHandleAsync(
            Ctx("!lightsoff", senderId: ModSender, username: "lamps"));

        Assert.Contains("blocked", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("debounced", reply, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("triggered", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(h.Data.ModActions);
        Assert.Empty(h.Bus.Published);
        Assert.Single(h.Handler.Requests);
    }

    [Fact]
    public async Task DiscordRouter_LiveAndConfigured_StillTriggersAndAudits_PositiveControl()
    {
        var h = await StartedDiscordHarnessAsync(live: true, provider: "Webhook");
        h.Roles.Store[ModSender] = "Mod";

        var reply = await h.Router.TryHandleAsync(Ctx("!flashlights #00FFAA 3"));

        Assert.NotNull(reply);
        Assert.Contains("✨", reply);
        Assert.Contains("triggered", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Single(h.Bus.Published.OfType<StreamEffectEvent>());
        Assert.Equal("streamfx:flashlights", Assert.Single(h.Data.ModActions).Action);
        Assert.Single(h.Handler.Requests);
    }

    [Fact]
    public async Task DiscordRouter_StreamDeck_IsNeverGateBlocked_EvenWhenProviderNone()
    {
        // The lights gate governs lights only: streamdeck effects are
        // unchanged by Provider=None.
        var h = await StartedDiscordHarnessAsync(live: true, provider: "None");
        h.Roles.Store[ModSender] = "Admin";

        var reply = await h.Router.TryHandleAsync(
            Ctx("!streamdeck hype", senderId: ModSender, username: "boss"));

        Assert.NotNull(reply);
        Assert.Contains("triggered", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("streamfx:streamdeck", Assert.Single(h.Data.ModActions).Action);
    }

    [Fact]
    public async Task ModEngine_ProviderNone_RepliesBlockedNotTriggered_AndWritesNoAudit()
    {
        // The !mod entry point shares DispatchAsync, so the same honesty
        // applies there (pinned once, here, for the engine path).
        var h = await StartedEngineHarnessAsync(provider: "None", live: true);
        h.Roles.Store[ModSender] = "Mod";

        await h.Engine.HandleMessageAsync(
            new ModChannelMessage(ChannelId, ModSender, "lamps", "!mod flashlights #00FFAA 3", BotId));

        var reply = Assert.Single(h.Bot.SentMessages).Content;
        Assert.Contains("blocked", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not configured", reply, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("triggered", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(h.Data.ModActions);
        Assert.Empty(h.Bus.Published);
    }

    [Fact]
    public async Task DiscordRouter_GateCheckThrows_FailsClosedWithBlockedReply()
    {
        var data = new FakeDataService();
        var roles = new FakeModRoleService();
        roles.Store[ModSender] = "Mod";
        var bus = new FollowUpCapturingBus();
        var router = new StreamEffectCommandRouter(new ModTierResolver(roles, bot: null), bus, data)
        {
            LightsGateCheck = _ => throw new InvalidOperationException("config store down"),
        };

        var reply = await router.TryHandleAsync(Ctx("!flashlights #00FFAA 3"));

        Assert.Contains("blocked", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("gate check failed", reply, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("triggered", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(data.ModActions);
        Assert.Empty(bus.Published);
    }

    [Fact]
    public async Task LightsManager_CheckGate_PeeksWithoutConsumingCooldown()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Ok());
        var manager = new LightsManager(
            () => Task.FromResult(new LightsConfig(
                "Webhook", WebhookUrl: "http://example.com/lights",
                FlashCooldownSeconds: LightsManager.DefaultFlashCooldownSeconds)),
            handler,
            liveRegistry: new FollowUpLiveRegistry(live: true));

        // Repeated peeks pass and consume nothing...
        Assert.Null(await manager.CheckGateAsync(isFlash: true));
        Assert.Null(await manager.CheckGateAsync(isFlash: true));

        // ...the first admitted flash still fires (no cooldown debt from peeks),
        var admitted = await manager.FlashAsync("#FF00AA", times: 1, intervalMs: 50);
        Assert.Contains("triggered", admitted, StringComparison.OrdinalIgnoreCase);

        // and only now does the gate report the cooldown.
        var blocked = await manager.CheckGateAsync(isFlash: true);
        Assert.NotNull(blocked);
        Assert.Contains("cooldown", blocked, StringComparison.OrdinalIgnoreCase);
    }

    private static StreamEffectCommandContext Ctx(
        string message, string senderId = ModSender, string username = "lamps")
        => new(BotId, GuildId: null, ChannelId, senderId, username, message);

    private static async Task<DiscordHarness> StartedDiscordHarnessAsync(
        bool live, string provider, bool hueConfigured = false)
    {
        // Production wiring in miniature (App.xaml.cs): subscriber over the
        // real LightsManager whose config func re-reads the StreamEffects
        // snapshot per call, over a counting webhook handler.
        var configData = new Wave2TestDataService();
        configData.ConfigValues[StreamEffectsConfigService.LightsProviderKey] = provider;
        configData.ConfigValues[StreamEffectsConfigService.WebhookUrlKey] = "http://example.com/lights";
        if (hueConfigured)
        {
            configData.ConfigValues[StreamEffectsConfigService.HueBridgeIpKey] = "192.168.1.2";
            configData.ConfigValues[StreamEffectsConfigService.HueAppKeyKey] = "appkey";
            // LightIds deliberately unset: the empty allow-list case.
        }

        var config = new StreamEffectsConfigService(configData);
        var handler = new RecordingHandler((_, _) => RecordingHandler.Ok());
        var manager = new LightsManager(async () =>
        {
            var s = await config.GetSnapshotAsync();
            return new LightsConfig(s.Provider, s.BridgeIp, s.AppKey, s.LightIds, s.WebhookUrl, s.WebhookToken,
                FlashCooldownSeconds: s.FlashCooldownSeconds, PowerDebounceMs: s.PowerDebounceMs);
        }, handler, liveRegistry: new FollowUpLiveRegistry(live));

        var bus = new FollowUpCapturingBus();
        var subscriber = new StreamEffectSubscriber(
            bus, manager, new FollowUpDeckService(), config,
            NullLogger<StreamEffectSubscriber>.Instance);
        await subscriber.StartAsync();

        var data = new FakeDataService();
        var roles = new FakeModRoleService();
        var router = new StreamEffectCommandRouter(new ModTierResolver(roles, bot: null), bus, data);
        // Production wiring (App.xaml.cs): the lights guardrail preflight is
        // set on the router from the same LightsManager the subscriber uses.
        router.LightsGateCheck = verb => verb switch
        {
            "flashlights" => manager.CheckGateAsync(isFlash: true),
            "lightson" or "lightsoff" => manager.CheckGateAsync(isFlash: false),
            _ => Task.FromResult<string?>(null),
        };
        return new DiscordHarness(router, data, roles, handler, bus, manager);
    }

    private sealed record DiscordHarness(
        StreamEffectCommandRouter Router, FakeDataService Data, FakeModRoleService Roles,
        RecordingHandler Handler, FollowUpCapturingBus Bus, LightsManager Manager);

    private static async Task<EngineHarness> StartedEngineHarnessAsync(bool live, string provider)
    {
        // Same production stack as the router harness, driven through the
        // !mod engine (mirrors StreamEffectValidationTests' engine harness),
        // with the production gate wiring on the engine.
        var configData = new Wave2TestDataService();
        configData.ConfigValues[StreamEffectsConfigService.LightsProviderKey] = provider;
        configData.ConfigValues[StreamEffectsConfigService.WebhookUrlKey] = "http://example.com/lights";

        var config = new StreamEffectsConfigService(configData);
        var handler = new RecordingHandler((_, _) => RecordingHandler.Ok());
        var manager = new LightsManager(async () =>
        {
            var s = await config.GetSnapshotAsync();
            return new LightsConfig(s.Provider, s.BridgeIp, s.AppKey, s.LightIds, s.WebhookUrl, s.WebhookToken,
                FlashCooldownSeconds: s.FlashCooldownSeconds, PowerDebounceMs: s.PowerDebounceMs);
        }, handler, liveRegistry: new FollowUpLiveRegistry(live));

        var bus = new FollowUpCapturingBus();
        var subscriber = new StreamEffectSubscriber(
            bus, manager, new FollowUpDeckService(), config,
            NullLogger<StreamEffectSubscriber>.Instance);
        await subscriber.StartAsync();

        var data = new FakeDataService();
        var roles = new FakeModRoleService();
        var bot = new FakeDiscordBot();
        var giveaways = new GiveawayService(
            data, bus, new FakeLinkedAccounts(), new FakeViewerStatus(),
            NullLogger<GiveawayService>.Instance);
        var polls = new PollService(data, NullLogger<PollService>.Instance);
        var engine = new ModCommandEngine(
            roles, new ModTierResolver(roles, bot), data, new FakeCurrencyService(),
            giveaways, polls, bus, NullLogger<ModCommandEngine>.Instance)
        {
            ModChannelIdProvider = _ => Task.FromResult<string?>(ChannelId),
            BotResolver = _ => bot,
            LightsGateCheck = verb => verb switch
            {
                "flashlights" => manager.CheckGateAsync(isFlash: true),
                "lightson" or "lightsoff" => manager.CheckGateAsync(isFlash: false),
                _ => Task.FromResult<string?>(null),
            },
        };
        return new EngineHarness(engine, data, roles, bot, bus);
    }

    private sealed record EngineHarness(
        ModCommandEngine Engine, FakeDataService Data, FakeModRoleService Roles,
        FakeDiscordBot Bot, FollowUpCapturingBus Bus);

    /// <summary>In-memory live registry: Twitch live when <paramref name="live"/>.</summary>
    private sealed class FollowUpLiveRegistry(bool live) : IStreamLiveRegistry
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

    /// <summary>Synchronous bus: PublishAsync invokes the subscriber inline.</summary>
    private sealed class FollowUpCapturingBus : IEventBus
    {
        private Func<StreamEffectEvent, Task>? _handler;

        public List<object> Published { get; } = new();

        public async Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            Published.Add(@event!);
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

    private sealed class FollowUpDeckService : IStreamDeckService
    {
        public Task<List<StreamDeckAction>> GetActionsAsync() => Task.FromResult(new List<StreamDeckAction>());

        public Task<StreamDeckResult> SaveActionAsync(string name, string uri)
            => Task.FromResult(new StreamDeckResult(true, "ok"));

        public Task DeleteActionAsync(string id) => Task.CompletedTask;

        public Task<string> TriggerAsync(string actionIdOrName) => Task.FromResult("ok deck");
    }

    /// <summary>
    /// Hue bridge fake whose first flash PUT can be held open on a gate, so a
    /// test can flip the provider truly mid-flash. Records every request.
    /// </summary>
    private sealed class GatedHueHandler(bool gateFirstFlashPut) : HttpMessageHandler
    {
        public List<(string Url, string Method, string? Body)> Requests { get; } = new();
        public TaskCompletionSource FirstFlashPutStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstFlashPutCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstFlashPut { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _flashPuts;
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
                    Content = new StringContent("""{"state":{"on":true,"xy":[0.3,0.3],"bri":200}}"""),
                };
            }

            if (body != null && body.Contains("\"alert\":\"select\"", StringComparison.Ordinal))
            {
                var n = ++_flashPuts;
                if (n == 1)
                {
                    FirstFlashPutStarted.TrySetResult();
                    if (gateFirstFlashPut)
                        await ReleaseFirstFlashPut.Task.ConfigureAwait(false);
                    FirstFlashPutCompleted.TrySetResult();
                }
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]"),
            };
        }
    }
}
