using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.StreamEffects;
using VyralBot.Integrations.Lights;
using VyralBot.Integrations.StreamDeck;
using VyralBot.UI.Services;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Pins the StreamEffectSubscriber payload-to-call contract (the subscriber
/// turns <see cref="StreamEffectEvent"/>s into ILightsClient /
/// IStreamDeckService calls):
///
///   1. SNAPSHOT DEFAULTS: when a LightFlash payload omits fields, the
///      configured Stream FX flash defaults (<see cref="StreamEffectsSnapshot"/>:
///      FlashColor / FlashTimes / FlashIntervalMs) apply — including the colour.
///   2. PAYLOAD WINS: fields present in the payload override the defaults;
///      the interval always comes from the snapshot.
///   3. INVALID-JSON TOLERANCE: a non-JSON payload is logged and the defaults
///      / effect defaults apply instead of throwing.
///   4. LIGHT SCENE: a missing state defaults to "on"; "off" is matched
///      case-insensitively (and trimmed); anything else is on.
///   5. STREAM DECK: an empty/whitespace action is skipped (no call); a
///      present action is trimmed before triggering.
///   6. UNKNOWN effect types are logged and dispatch nothing.
/// </summary>
public class StreamEffectSubscriberTests
{
    private const string SnapshotColor = "#AABBCC";
    private const int SnapshotTimes = 9;
    private const int SnapshotIntervalMs = 321;

    // ------------------------------------------------------------------
    // Rule 1+2: flash colour/times fallback and payload override
    // ------------------------------------------------------------------

    [Fact]
    public async Task LightFlash_WithoutColorInPayload_UsesSnapshotFlashColor()
    {
        var h = await MakeSubscriberAsync();

        await h.DispatchAsync(Evt("LightFlash", """{"times":3}"""));

        var flash = Assert.Single(h.Lights.Flashes);
        Assert.Equal(SnapshotColor, flash.Color);
        Assert.Equal(3, flash.Times);
        Assert.Equal(SnapshotIntervalMs, flash.IntervalMs);
    }

    [Fact]
    public async Task LightFlash_WithoutTimesInPayload_UsesSnapshotFlashTimes()
    {
        var h = await MakeSubscriberAsync();

        await h.DispatchAsync(Evt("LightFlash", """{"color":"#00FFAA"}"""));

        var flash = Assert.Single(h.Lights.Flashes);
        Assert.Equal("#00FFAA", flash.Color);
        Assert.Equal(SnapshotTimes, flash.Times);
        Assert.Equal(SnapshotIntervalMs, flash.IntervalMs);
    }

    [Fact]
    public async Task LightFlash_EmptyPayloadObject_UsesAllSnapshotDefaults()
    {
        var h = await MakeSubscriberAsync();

        await h.DispatchAsync(Evt("LightFlash", "{}"));

        var flash = Assert.Single(h.Lights.Flashes);
        Assert.Equal(SnapshotColor, flash.Color);
        Assert.Equal(SnapshotTimes, flash.Times);
        Assert.Equal(SnapshotIntervalMs, flash.IntervalMs);
    }

    [Theory]
    [InlineData("""{"color":null,"times":3}""")]
    [InlineData("""{"color":"","times":3}""")]
    [InlineData("""{"color":"   ","times":3}""")]
    public async Task LightFlash_BlankColorInPayload_UsesSnapshotFlashColor(string payload)
    {
        var h = await MakeSubscriberAsync();

        await h.DispatchAsync(Evt("LightFlash", payload));

        var flash = Assert.Single(h.Lights.Flashes);
        Assert.Equal(SnapshotColor, flash.Color);
        Assert.Equal(3, flash.Times);
    }

    [Fact]
    public async Task LightFlash_NoConfiguredDefaults_UsesBuiltInFlashDefaults()
    {
        var h = await MakeSubscriberAsync(seedSnapshot: false);

        await h.DispatchAsync(Evt("LightFlash", """{"color":null,"times":null}"""));

        var flash = Assert.Single(h.Lights.Flashes);
        Assert.Equal(StreamEffectsConfigService.DefaultFlashColor, flash.Color);
        Assert.Equal(StreamEffectsConfigService.DefaultFlashTimes, flash.Times);
        Assert.Equal(StreamEffectsConfigService.DefaultFlashIntervalMs, flash.IntervalMs);
    }

    [Fact]
    public async Task LightFlash_WithColorAndTimes_PayloadWinsOverSnapshot()
    {
        var h = await MakeSubscriberAsync();

        await h.DispatchAsync(Evt("LightFlash", """{"color":"#123456","times":2}"""));

        var flash = Assert.Single(h.Lights.Flashes);
        Assert.Equal("#123456", flash.Color);
        Assert.Equal(2, flash.Times);
        Assert.Equal(SnapshotIntervalMs, flash.IntervalMs);
    }

    // ------------------------------------------------------------------
    // Rule 3: invalid-JSON tolerance
    // ------------------------------------------------------------------

    [Fact]
    public async Task LightFlash_InvalidJsonPayload_FallsBackToSnapshotDefaults()
    {
        var h = await MakeSubscriberAsync();

        await h.DispatchAsync(Evt("LightFlash", "not json at all"));

        var flash = Assert.Single(h.Lights.Flashes);
        Assert.Equal(SnapshotColor, flash.Color);
        Assert.Equal(SnapshotTimes, flash.Times);
        Assert.Equal(SnapshotIntervalMs, flash.IntervalMs);
    }

    [Fact]
    public async Task LightScene_InvalidJsonPayload_DefaultsToOn()
    {
        var h = await MakeSubscriberAsync();

        await h.DispatchAsync(Evt("LightScene", "{broken"));

        Assert.Equal(new[] { true }, h.Lights.PowerCalls);
    }

    // ------------------------------------------------------------------
    // Rule 4: light-scene state handling
    // ------------------------------------------------------------------

    [Fact]
    public async Task LightScene_WithoutState_DefaultsToOn()
    {
        var h = await MakeSubscriberAsync();

        await h.DispatchAsync(Evt("LightScene", "{}"));

        Assert.Equal(new[] { true }, h.Lights.PowerCalls);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("OFF")]
    [InlineData("Off")]
    [InlineData("  off  ")]
    public async Task LightScene_StateOff_IsCaseInsensitiveAndTrimmed(string state)
    {
        var h = await MakeSubscriberAsync();

        await h.DispatchAsync(Evt("LightScene", $$"""{"state":"{{state}}"}"""));

        Assert.Equal(new[] { false }, h.Lights.PowerCalls);
    }

    [Theory]
    [InlineData("on")]
    [InlineData("ON")]
    [InlineData("anything-else")]
    public async Task LightScene_NonOffState_TurnsLightsOn(string state)
    {
        var h = await MakeSubscriberAsync();

        await h.DispatchAsync(Evt("LightScene", $$"""{"state":"{{state}}"}"""));

        Assert.Equal(new[] { true }, h.Lights.PowerCalls);
    }

    // ------------------------------------------------------------------
    // Rule 5: stream-deck action handling
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"action":""}""")]
    [InlineData("""{"action":"   "}""")]
    public async Task StreamDeckAction_EmptyAction_IsSkipped(string payload)
    {
        var h = await MakeSubscriberAsync();

        await h.DispatchAsync(Evt("StreamDeckAction", payload));

        Assert.Empty(h.Deck.Triggers);
        Assert.Empty(h.Lights.Flashes);
        Assert.Empty(h.Lights.PowerCalls);
    }

    [Fact]
    public async Task StreamDeckAction_WithAction_TriggersTrimmedAction()
    {
        var h = await MakeSubscriberAsync();

        await h.DispatchAsync(Evt("StreamDeckAction", """{"action":"  hype  "}"""));

        Assert.Equal(new[] { "hype" }, h.Deck.Triggers);
    }

    // ------------------------------------------------------------------
    // Rule 6: unknown effect types
    // ------------------------------------------------------------------

    [Fact]
    public async Task UnknownEffectType_DispatchesNothing()
    {
        var h = await MakeSubscriberAsync();

        await h.DispatchAsync(Evt("DiscoInferno", """{"color":"#FF0000","times":1}"""));

        Assert.Empty(h.Lights.Flashes);
        Assert.Empty(h.Lights.PowerCalls);
        Assert.Empty(h.Deck.Triggers);
    }

    // ------------------------------------------------------------------
    // helpers / fakes
    // ------------------------------------------------------------------

    private static StreamEffectEvent Evt(string effectType, string payload) => new()
    {
        Source = "Test",
        EffectType = effectType,
        Payload = payload,
        RequestedBy = "lamps",
        ChannelId = "555666777",
    };

    private static async Task<Harness> MakeSubscriberAsync(bool seedSnapshot = true)
    {
        var h = new Harness(seedSnapshot);
        await h.Subscriber.StartAsync();
        return h;
    }

    private sealed class Harness
    {
        public RecordingLightsClient Lights { get; } = new();
        public RecordingStreamDeckService Deck { get; } = new();
        public CapturingEventBus Bus { get; } = new();
        public StreamEffectSubscriber Subscriber { get; }

        public Harness(bool seedSnapshot = true)
        {
            var data = new Wave2TestDataService();
            if (seedSnapshot)
            {
                data.ConfigValues[StreamEffectsConfigService.FlashColorKey] = SnapshotColor;
                data.ConfigValues[StreamEffectsConfigService.FlashTimesKey] = SnapshotTimes.ToString();
                data.ConfigValues[StreamEffectsConfigService.FlashIntervalMsKey] = SnapshotIntervalMs.ToString();
            }

            var config = new StreamEffectsConfigService(data);
            Subscriber = new StreamEffectSubscriber(
                Bus, Lights, Deck, config, NullLogger<StreamEffectSubscriber>.Instance);
        }

        public Task DispatchAsync(StreamEffectEvent evt) => Bus.DispatchAsync(evt);
    }

    /// <summary>
    /// IEventBus that captures the StreamEffectEvent handler the subscriber
    /// registers in StartAsync and dispatches events straight to it (the real
    /// EventBus fans out through a background channel, which would make
    /// assertions racy).
    /// </summary>
    private sealed class CapturingEventBus : IEventBus
    {
        private Func<StreamEffectEvent, Task>? _handler;

        public Task<Guid> SubscribeAsync<TEvent>(
            Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            if (typeof(TEvent) == typeof(StreamEffectEvent))
            {
                _handler = handler as Func<StreamEffectEvent, Task>;
            }

            return Task.FromResult(Guid.NewGuid());
        }

        public Task DispatchAsync(StreamEffectEvent evt) =>
            _handler is null
                ? throw new InvalidOperationException("No StreamEffectEvent handler was registered (StartAsync not called?).")
                : _handler(evt);

        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
            => DispatchAsync((StreamEffectEvent)(object)@event!);

        public void Unsubscribe(Guid subscriptionId) { }

        public int SubscriptionCount => 0;
    }

    private sealed class RecordingLightsClient : ILightsClient
    {
        public List<(string? Color, int Times, int IntervalMs)> Flashes { get; } = new();
        public List<bool> PowerCalls { get; } = new();

        public Task<string> FlashAsync(string? hexColor, int times, int intervalMs, CancellationToken ct = default)
        {
            Flashes.Add((hexColor, times, intervalMs));
            return Task.FromResult("flash ok");
        }

        public Task<string> SetPowerAsync(bool on, CancellationToken ct = default)
        {
            PowerCalls.Add(on);
            return Task.FromResult("power ok");
        }

        public Task<List<LightInfo>> GetLightsAsync(CancellationToken ct = default)
            => Task.FromResult(new List<LightInfo>());
    }

    private sealed class RecordingStreamDeckService : IStreamDeckService
    {
        public List<string> Triggers { get; } = new();

        public Task<List<StreamDeckAction>> GetActionsAsync() =>
            Task.FromResult(new List<StreamDeckAction>());

        public Task<StreamDeckResult> SaveActionAsync(string name, string uri) =>
            Task.FromResult(new StreamDeckResult(true, "saved"));

        public Task DeleteActionAsync(string id) => Task.CompletedTask;

        public Task<string> TriggerAsync(string actionIdOrName)
        {
            Triggers.Add(actionIdOrName);
            return Task.FromResult("triggered");
        }
    }
}
