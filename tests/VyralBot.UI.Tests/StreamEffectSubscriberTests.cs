using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.StreamEffects;
using VyralBot.Integrations.Lights;
using VyralBot.Integrations.StreamDeck;
using VyralBot.UI.Services;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// StreamEffectSubscriber payload-to-call contract:
///
///   1. LightFlash: payload colour/times win when present; when they are
///      absent (or JSON null, which is what the router emits for
///      "!flashlights" with no #hex argument) the configured snapshot
///      defaults (FlashColor / FlashTimes) apply, and the interval always
///      comes from the snapshot.
///   2. Invalid JSON is tolerated: defaults apply instead of throwing.
///   3. LightScene: a missing state defaults to "on"; "off" is matched
///      case-insensitively (and trimmed).
///   4. StreamDeckAction: an empty/whitespace action is skipped; a real
///      action is trimmed before triggering.
/// </summary>
public class StreamEffectSubscriberTests
{
    // Deliberately distinct from StreamEffectsConfigService.DefaultFlashColor
    // ("#FF00AA") so a test can tell "snapshot value was used" apart from
    // "hardcoded/default value was used".
    private const string SnapshotColor = "#112233";
    private const int SnapshotTimes = 9;
    private const int SnapshotIntervalMs = 333;

    [Theory]
    [InlineData("{\"color\":null,\"times\":null}")] // router output for "!flashlights"
    [InlineData("{}")]
    [InlineData("{\"color\":\"\",\"times\":null}")]
    public async Task LightFlash_WithoutPayloadColor_UsesSnapshotDefaults(string payload)
    {
        var h = await StartedHarnessAsync();

        await h.Bus.PublishAsync(Effect("LightFlash", payload));

        var flash = Assert.Single(h.Lights.Flashes);
        Assert.Equal(SnapshotColor, flash.Color);
        Assert.Equal(SnapshotTimes, flash.Times);
        Assert.Equal(SnapshotIntervalMs, flash.IntervalMs);
    }

    [Fact]
    public async Task LightFlash_BlankStoredColour_FallsBackToDefaultFlashColor()
    {
        // The config facade already substitutes DefaultFlashColor for a
        // blank stored value; through the subscriber the observable
        // contract is the same: never flash colourless.
        var h = await StartedHarnessAsync(snapshotColor: "   ");

        await h.Bus.PublishAsync(Effect("LightFlash", "{}"));

        var flash = Assert.Single(h.Lights.Flashes);
        Assert.Equal(StreamEffectsConfigService.DefaultFlashColor, flash.Color);
        Assert.Equal(SnapshotTimes, flash.Times);
        Assert.Equal(SnapshotIntervalMs, flash.IntervalMs);
    }

    [Fact]
    public async Task LightFlash_PayloadColorAndTimesOverrideSnapshotDefaults()
    {
        var h = await StartedHarnessAsync();

        await h.Bus.PublishAsync(Effect("LightFlash", "{\"color\":\"#00FFAA\",\"times\":7}"));

        var flash = Assert.Single(h.Lights.Flashes);
        Assert.Equal("#00FFAA", flash.Color);
        Assert.Equal(7, flash.Times);
        // No payload interval exists: the snapshot interval always applies.
        Assert.Equal(SnapshotIntervalMs, flash.IntervalMs);
    }

    [Fact]
    public async Task LightFlash_InvalidJson_UsesSnapshotDefaults()
    {
        var h = await StartedHarnessAsync();

        await h.Bus.PublishAsync(Effect("LightFlash", "not json {"));

        var flash = Assert.Single(h.Lights.Flashes);
        Assert.Equal(SnapshotColor, flash.Color);
        Assert.Equal(SnapshotTimes, flash.Times);
        Assert.Equal(SnapshotIntervalMs, flash.IntervalMs);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"state\":\"on\"}")]
    [InlineData("not json {")]
    public async Task LightScene_DefaultStateIsOn(string payload)
    {
        var h = await StartedHarnessAsync();

        await h.Bus.PublishAsync(Effect("LightScene", payload));

        Assert.Equal(new[] { true }, h.Lights.Powers);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("OFF")]
    [InlineData("Off")]
    [InlineData(" off ")]
    public async Task LightScene_Off_IsCaseInsensitive(string state)
    {
        var h = await StartedHarnessAsync();

        await h.Bus.PublishAsync(Effect("LightScene", $"{{\"state\":\"{state}\"}}"));

        Assert.Equal(new[] { false }, h.Lights.Powers);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"action\":\"\"}")]
    [InlineData("{\"action\":\"   \"}")]
    [InlineData("not json {")]
    public async Task StreamDeckAction_WithoutAction_IsSkipped(string payload)
    {
        var h = await StartedHarnessAsync();

        await h.Bus.PublishAsync(Effect("StreamDeckAction", payload));

        Assert.Empty(h.Deck.Triggered);
        Assert.Empty(h.Lights.Flashes);
        Assert.Empty(h.Lights.Powers);
    }

    [Fact]
    public async Task StreamDeckAction_TriggersTrimmedAction()
    {
        var h = await StartedHarnessAsync();

        await h.Bus.PublishAsync(Effect("StreamDeckAction", "{\"action\":\" hype \"}"));

        Assert.Equal(new[] { "hype" }, h.Deck.Triggered);
    }

    [Fact]
    public async Task UnknownEffect_IsIgnored()
    {
        var h = await StartedHarnessAsync();

        await h.Bus.PublishAsync(Effect("SomethingElse", "{}"));

        Assert.Empty(h.Lights.Flashes);
        Assert.Empty(h.Lights.Powers);
        Assert.Empty(h.Deck.Triggered);
    }

    private static StreamEffectEvent Effect(string effectType, string payload) => new()
    {
        Source = "test",
        EffectType = effectType,
        Payload = payload,
        RequestedBy = "mod",
        ChannelId = "chan-1",
    };

    private static async Task<Harness> StartedHarnessAsync(string snapshotColor = SnapshotColor)
    {
        var h = new Harness(snapshotColor);
        await h.Subscriber.StartAsync();
        return h;
    }

    private sealed class Harness
    {
        public CapturingEventBus Bus { get; } = new();
        public RecordingLightsClient Lights { get; } = new();
        public RecordingStreamDeckService Deck { get; } = new();
        public StreamEffectSubscriber Subscriber { get; }

        public Harness(string snapshotColor = SnapshotColor)
        {
            var data = new Wave2TestDataService();
            data.ConfigValues[StreamEffectsConfigService.FlashColorKey] = snapshotColor;
            data.ConfigValues[StreamEffectsConfigService.FlashTimesKey] = SnapshotTimes.ToString();
            data.ConfigValues[StreamEffectsConfigService.FlashIntervalMsKey] = SnapshotIntervalMs.ToString();

            var config = new StreamEffectsConfigService(data);
            Subscriber = new StreamEffectSubscriber(
                Bus, Lights, Deck, config, NullLogger<StreamEffectSubscriber>.Instance);
        }
    }

    /// <summary>
    /// IEventBus that captures the subscriber's handler at StartAsync time
    /// and invokes it synchronously on PublishAsync, so each test's
    /// assertions run after OnEffectAsync has fully completed.
    /// </summary>
    private sealed class CapturingEventBus : IEventBus
    {
        private Func<StreamEffectEvent, Task>? _handler;

        public async Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            if (@event is StreamEffectEvent effect && _handler is not null)
            {
                await _handler(effect);
            }
        }

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            if (typeof(TEvent) == typeof(StreamEffectEvent))
            {
                _handler = (Func<StreamEffectEvent, Task>)(object)handler;
            }

            return Task.FromResult(Guid.NewGuid());
        }

        public void Unsubscribe(Guid subscriptionId) { }

        public int SubscriptionCount => _handler is null ? 0 : 1;
    }

    private sealed class RecordingLightsClient : ILightsClient
    {
        public List<(string? Color, int Times, int IntervalMs)> Flashes { get; } = new();
        public List<bool> Powers { get; } = new();

        public Task<string> FlashAsync(string? hexColor, int times, int intervalMs, CancellationToken ct = default, bool settingsManualTest = false)
        {
            Flashes.Add((hexColor, times, intervalMs));
            return Task.FromResult("ok flash");
        }

        public Task<string> SetPowerAsync(bool on, CancellationToken ct = default, bool settingsManualTest = false)
        {
            Powers.Add(on);
            return Task.FromResult("ok power");
        }

        public Task<List<LightInfo>> GetLightsAsync(CancellationToken ct = default)
            => Task.FromResult(new List<LightInfo>());
    }

    private sealed class RecordingStreamDeckService : IStreamDeckService
    {
        public List<string> Triggered { get; } = new();

        public Task<List<StreamDeckAction>> GetActionsAsync()
            => Task.FromResult(new List<StreamDeckAction>());

        public Task<StreamDeckResult> SaveActionAsync(string name, string uri)
            => Task.FromResult(new StreamDeckResult(true, "ok"));

        public Task DeleteActionAsync(string id) => Task.CompletedTask;

        public Task<string> TriggerAsync(string actionIdOrName)
        {
            Triggered.Add(actionIdOrName);
            return Task.FromResult("ok deck");
        }
    }
}
