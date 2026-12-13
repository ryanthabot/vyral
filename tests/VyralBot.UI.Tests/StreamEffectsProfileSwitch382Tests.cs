using VyralBot.Core.Services.EventBus;
using VyralBot.UI.Services;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #382 (follow-up from PR #378 review of #368): the TTL-cached
/// provider probe in <see cref="StreamEffectsConfigService"/> must be
/// invalidated on a profile switch. Profile databases are per-profile
/// (<c>ProfileAwareDataService</c> re-points on switch), but the 250ms
/// provider cache has no profile dimension: seeded under profile A, a
/// poll after switching to profile B still returned profile A's provider
/// until the TTL expired — wrong provider, stale allow-list/keys for
/// lights effects. The snapshot read itself is a single uncached category
/// query (#368), so it already re-reads; the provider probe was the stale
/// surface.
///
/// The fix hooks the same <see cref="ProfileSwitchedEvent"/> subscription
/// CurrencyService / WatchtimeService / ChatEventSettingsService already
/// use (the shared IEventBus singleton is resolved into this service by
/// DI in App.xaml.cs): the handler drops the provider cache (via
/// <see cref="StreamEffectsConfigService.InvalidateCaches"/>) and bumps
/// the cache generation, so a probe read that started before the switch
/// also cannot re-cache the previous profile's value. Within a single
/// profile the #368 TTL contract is untouched.
///
/// The 382 reproducer originally constructed the service via its then
/// only (bus-less) ctors and published on an unwired bus: it failed with
/// Expected "Webhook" / Actual "Hue". It now constructs with the bus,
/// production-style, and passes.
/// </summary>
public class StreamEffectsProfileSwitch382Tests
{
    [Fact]
    public async Task ProfileSwitch_ProviderProbe_MustNotServePreviousProfileCachedValue()
    {
        var bus = new Wave15DispatchingEventBus();
        var data = new CountingDataService382();

        // ── Profile A ──────────────────────────────────────────────────
        data.ConfigValues[StreamEffectsConfigService.LightsProviderKey] = "Hue";
        data.ConfigValues[StreamEffectsConfigService.HueBridgeIpKey] = "192.168.1.2";
        data.ConfigValues[StreamEffectsConfigService.HueLightIdsKey] = "1,2";
        data.ConfigValues[StreamEffectsConfigService.WebhookUrlKey] = "http://profile-a.example/lights";

        var now = DateTimeOffset.UtcNow; // frozen: TTL can never save us
        var config = new StreamEffectsConfigService(data, () => now, bus);

        // Seed the provider TTL cache under profile A.
        Assert.Equal("Hue", await config.GetProviderAsync());
        Assert.Equal(1, data.SingleKeyReads);
        var snapshotA = await config.GetSnapshotAsync();
        Assert.Equal("Hue", snapshotA.Provider);

        // ── Switch to profile B (new per-profile DB behind the same
        // IDataService, ProfileSwitchedEvent published on the bus) ────
        data.ConfigValues[StreamEffectsConfigService.LightsProviderKey] = "Webhook";
        data.ConfigValues[StreamEffectsConfigService.HueBridgeIpKey] = "10.0.0.9";
        data.ConfigValues[StreamEffectsConfigService.HueLightIdsKey] = "7,8";
        data.ConfigValues[StreamEffectsConfigService.WebhookUrlKey] = "http://profile-b.example/lights";

        await bus.PublishAsync(new ProfileSwitchedEvent
        {
            Source = "System",
            OldProfileName = "profile-a",
            NewProfileName = "profile-b",
        });

        // The very next probe (still inside the frozen TTL window) must
        // re-read profile B — never serve profile A's cached provider.
        Assert.Equal("Webhook", await config.GetProviderAsync());
        Assert.Equal(2, data.SingleKeyReads);

        // And the snapshot must likewise describe profile B, not A.
        var snapshotB = await config.GetSnapshotAsync();
        Assert.Equal("Webhook", snapshotB.Provider);
        Assert.Equal("10.0.0.9", snapshotB.BridgeIp);
        Assert.Equal(["7", "8"], snapshotB.LightIds);
        Assert.Equal("http://profile-b.example/lights", snapshotB.WebhookUrl);
    }

    [Fact]
    public async Task ProfileSwitch_ReadRacingSwitch_MustNotCachePreviousProfileValue()
    {
        // Same generation race as the #368 kill-write pin, for the switch:
        // a probe read that started under profile A and completes after
        // the switch invalidation must not store its pre-switch value.
        var bus = new Wave15DispatchingEventBus();
        var data = new CountingDataService382();
        data.ConfigValues[StreamEffectsConfigService.LightsProviderKey] = "Hue";
        var config = new StreamEffectsConfigService(data, () => DateTimeOffset.UtcNow, bus);

        var gate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        data.GatedProviderRead = gate;
        var pollTask = config.GetProviderAsync();

        // Profile B lands and the switch invalidates while the read is
        // still in flight with its profile-A value.
        data.ConfigValues[StreamEffectsConfigService.LightsProviderKey] = "Webhook";
        await bus.PublishAsync(new ProfileSwitchedEvent
        {
            Source = "System",
            OldProfileName = "profile-a",
            NewProfileName = "profile-b",
        });
        gate.SetResult("Hue"); // the in-flight read's stale snapshot
        data.GatedProviderRead = null;

        // The raced poll returns its (pre-switch) value once...
        Assert.Equal("Hue", await pollTask);
        // ...but it must not have cached profile A past the switch.
        Assert.Equal("Webhook", await config.GetProviderAsync());
    }

    [Fact]
    public async Task InvalidateCaches_DirectCall_ForcesNextProbeToReRead()
    {
        // The public seam the profile-switch handler funnels through.
        var data = new CountingDataService382();
        data.ConfigValues[StreamEffectsConfigService.LightsProviderKey] = "Hue";
        var now = DateTimeOffset.UtcNow;
        var config = new StreamEffectsConfigService(data, () => now);

        Assert.Equal("Hue", await config.GetProviderAsync());
        Assert.Equal("Hue", await config.GetProviderAsync());
        Assert.Equal(1, data.SingleKeyReads);

        data.ConfigValues[StreamEffectsConfigService.LightsProviderKey] = "None";
        config.InvalidateCaches();

        Assert.Equal("None", await config.GetProviderAsync());
        Assert.Equal(2, data.SingleKeyReads);
    }

    [Fact]
    public async Task WithinSingleProfile_RepeatedPolls_StillServeFromTtlCache()
    {
        // Preservation pin: within a single profile the #368 TTL contract
        // is untouched — back-to-back polls inside the window cost one
        // store read (only a provider write through SetAsync, a profile
        // switch, or TTL expiry re-reads).
        var data = new CountingDataService382();
        data.ConfigValues[StreamEffectsConfigService.LightsProviderKey] = "Hue";
        var now = DateTimeOffset.UtcNow;
        var config = new StreamEffectsConfigService(data, () => now);

        Assert.Equal("Hue", await config.GetProviderAsync());
        Assert.Equal("Hue", await config.GetProviderAsync());
        Assert.Equal("Hue", await config.GetProviderAsync());

        Assert.Equal(1, data.SingleKeyReads);
    }

    /// <summary>Counting Wave2TestDataService (same shape as the #368 fake).</summary>
    private sealed class CountingDataService382 : Wave2TestDataService
    {
        public int SingleKeyReads;
        public TaskCompletionSource<string?>? GatedProviderRead;

        public override Task<string?> GetConfigValueAsync(string key)
        {
            Interlocked.Increment(ref SingleKeyReads);
            if (key == StreamEffectsConfigService.LightsProviderKey && GatedProviderRead is { } gate)
                return gate.Task;
            return base.GetConfigValueAsync(key);
        }
    }
}
