using VyralBot.Data;
using VyralBot.Data.Entities;
using VyralBot.UI.Services;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #368 — StreamEffectsConfigService read-path amplification:
///
///   1. SNAPSHOT FAN-OUT: GetSnapshotAsync awaited 12 single-key
///      GetConfigValueAsync calls strictly sequentially (each its own
///      SQLite connection in DapperDataService), including 2 DPAPI
///      secret unwraps. One Discord light command pays this up to three
///      times (subscriber snapshot, LightsManager gate preflight,
///      execution re-read). The snapshot must read the whole
///      "StreamEffects" category in ONE GetConfigsByCategoryAsync query
///      and map keys in memory — at most one single-key read per snapshot.
///   2. PROBE-PER-POLL: GetProviderAsync (the #191 mid-flash kill probe)
///      opened a fresh SQLite connection on EVERY poll — every ≤50ms
///      delay slice, per flash cycle and per PUT, and every 50ms through
///      the 5s flash-snapshot poll: hundreds of connection opens for one
///      long flash. Repeated polls inside a short TTL must be served from
///      a single-key cache (at most one store read per TTL window);
///      SetAsync(LightsProviderKey, ...) invalidates immediately so the
///      kill switch still bites without waiting out the TTL; a faulting
///      read must never be cached as a successful value (fail-closed
///      semantics of #139/#191 preserved).
///
/// Tests 1-2 are the reproducers (they fail against the pre-fix code:
/// 12 single-key reads per snapshot, one store read per provider poll).
/// The remaining tests pin today's semantics the fix must preserve:
/// missing/garbage keys keep their defaults, secret keys still unwrap
/// exactly once, a SetAsync provider change is seen immediately, and a
/// faulting probe read propagates and is not cached.
/// </summary>
public class StreamEffectsConfigReadPath368Tests
{
    // ── 1. snapshot fan-out ─────────────────────────────────────────────

    [Fact]
    public async Task GetSnapshot_MustNotFanOutToTwelveSingleKeyReads()
    {
        var data = new CountingDataService();
        SeedAllKeys(data);

        var config = new StreamEffectsConfigService(data);
        var snapshot = await config.GetSnapshotAsync();

        // Exactly ONE category query total — never 12 sequential
        // single-key reads (issue #368 acceptance 1).
        Assert.Equal(1, data.CategoryReads);
        Assert.Equal(0, data.SingleKeyReads);

        // Mapping preservation: every seeded value lands on the snapshot.
        Assert.Equal("Hue", snapshot.Provider);
        Assert.Equal("192.168.1.2", snapshot.BridgeIp);
        Assert.Equal("appkey", snapshot.AppKey);
        Assert.Equal(["1", "2"], snapshot.LightIds);
        Assert.Equal("http://example.com/lights", snapshot.WebhookUrl);
        Assert.Equal("whtok", snapshot.WebhookToken);
        Assert.Equal(7, snapshot.FlashTimes);
        Assert.Equal(300, snapshot.FlashIntervalMs);
        Assert.Equal("#00FFAA", snapshot.FlashColor);
        Assert.Equal("[{\"Name\":\"hype\"}]", snapshot.DeckActionsJson);
        Assert.Equal(9, snapshot.FlashCooldownSeconds);
        Assert.Equal(250, snapshot.PowerDebounceMs);
    }

    // ── 2. probe-per-poll ───────────────────────────────────────────────

    [Fact]
    public async Task GetProvider_RepeatedPolls_MustServeFromCache_NotOneStoreReadPerPoll()
    {
        var data = new CountingDataService();
        data.ConfigValues[StreamEffectsConfigService.LightsProviderKey] = "Hue";
        var config = new StreamEffectsConfigService(data);

        // 20 back-to-back polls at hot-path cadence (production: every
        // ≤50ms delay slice for the whole flash).
        for (var i = 0; i < 20; i++)
            Assert.Equal("Hue", await config.GetProviderAsync());

        Assert.True(data.SingleKeyReads <= 1,
            $"20 GetProviderAsync polls performed {data.SingleKeyReads} single-key store reads (expected at most 1 inside the TTL window)");
    }

    // ── preservation pins (pass before and after the fix) ───────────────

    [Fact]
    public async Task GetSnapshot_MissingKeys_KeepTodayDefaults()
    {
        var config = new StreamEffectsConfigService(new CountingDataService());

        var snapshot = await config.GetSnapshotAsync();

        Assert.Equal(StreamEffectsConfigService.DefaultProvider, snapshot.Provider);
        Assert.Null(snapshot.BridgeIp);
        Assert.Null(snapshot.AppKey);
        Assert.Empty(snapshot.LightIds);
        Assert.Equal(string.Empty, snapshot.WebhookUrl);
        Assert.Null(snapshot.WebhookToken);
        Assert.Equal(StreamEffectsConfigService.DefaultFlashTimes, snapshot.FlashTimes);
        Assert.Equal(StreamEffectsConfigService.DefaultFlashIntervalMs, snapshot.FlashIntervalMs);
        Assert.Equal(StreamEffectsConfigService.DefaultFlashColor, snapshot.FlashColor);
        Assert.Equal("[]", snapshot.DeckActionsJson);
        Assert.Equal(StreamEffectsConfigService.DefaultFlashCooldownSeconds, snapshot.FlashCooldownSeconds);
        Assert.Equal(StreamEffectsConfigService.DefaultPowerDebounceMs, snapshot.PowerDebounceMs);
    }

    [Fact]
    public async Task GetSnapshot_SecretKeys_UnwrapExactlyOnce_LegacyPlaintextStillReads()
    {
        var data = new CountingDataService();
        // DPAPI-wrapped at rest (as SetAsync writes) …
        data.ConfigValues[StreamEffectsConfigService.HueAppKeyKey] = SecretProtector.Protect("wrapped-key")!;
        // … and a legacy pre-seam plaintext row.
        data.ConfigValues[StreamEffectsConfigService.WebhookTokenKey] = "legacy-token";
        var config = new StreamEffectsConfigService(data);

        var snapshot = await config.GetSnapshotAsync();

        Assert.Equal("wrapped-key", snapshot.AppKey);
        Assert.Equal("legacy-token", snapshot.WebhookToken);
    }

    [Fact]
    public async Task GetProvider_AfterSetAsyncProviderChange_SeesNewValueImmediately()
    {
        var data = new CountingDataService();
        data.ConfigValues[StreamEffectsConfigService.LightsProviderKey] = "Hue";
        var config = new StreamEffectsConfigService(data);

        Assert.Equal("Hue", await config.GetProviderAsync());

        // The production kill-switch write path (Settings save funnels
        // through this service): the very next poll must see None — the
        // probe cache must not make the streamer wait out the TTL.
        await config.SetAsync(StreamEffectsConfigService.LightsProviderKey, "None");

        Assert.Equal("None", await config.GetProviderAsync());
    }

    [Fact]
    public async Task GetProvider_FaultingRead_PropagatesAndIsNotCachedAsSuccess()
    {
        var data = new CountingDataService();
        var config = new StreamEffectsConfigService(data);
        data.FaultProviderReads = true;

        // Fail-closed (#139/#191): a faulting probe faults the caller —
        // it must not be swallowed into a cached default/provider value.
        await Assert.ThrowsAsync<InvalidOperationException>(() => config.GetProviderAsync());

        // Once the store heals, the next poll re-reads and returns the
        // real value — the fault was not cached as a successful read.
        data.FaultProviderReads = false;
        data.ConfigValues[StreamEffectsConfigService.LightsProviderKey] = "Hue";

        Assert.Equal("Hue", await config.GetProviderAsync());
    }

    private static void SeedAllKeys(CountingDataService data)
    {
        data.ConfigValues[StreamEffectsConfigService.LightsProviderKey] = "Hue";
        data.ConfigValues[StreamEffectsConfigService.HueBridgeIpKey] = "192.168.1.2";
        data.ConfigValues[StreamEffectsConfigService.HueAppKeyKey] = "appkey";
        data.ConfigValues[StreamEffectsConfigService.HueLightIdsKey] = "1, 2";
        data.ConfigValues[StreamEffectsConfigService.WebhookUrlKey] = "http://example.com/lights";
        data.ConfigValues[StreamEffectsConfigService.WebhookTokenKey] = "whtok";
        data.ConfigValues[StreamEffectsConfigService.FlashTimesKey] = "7";
        data.ConfigValues[StreamEffectsConfigService.FlashIntervalMsKey] = "300";
        data.ConfigValues[StreamEffectsConfigService.FlashColorKey] = "#00FFAA";
        data.ConfigValues[StreamEffectsConfigService.DeckActionsKey] = "[{\"Name\":\"hype\"}]";
        data.ConfigValues[StreamEffectsConfigService.FlashCooldownSecondsKey] = "9";
        data.ConfigValues[StreamEffectsConfigService.PowerDebounceMsKey] = "250";
    }

    [Fact]
    public async Task GetProvider_FirstCallAfterTtlExpiry_ReReadsStore()
    {
        var data = new CountingDataService();
        data.ConfigValues[StreamEffectsConfigService.LightsProviderKey] = "Hue";
        var now = DateTimeOffset.UtcNow;
        var config = new StreamEffectsConfigService(data, () => now);

        Assert.Equal("Hue", await config.GetProviderAsync());
        Assert.Equal(1, data.SingleKeyReads);

        // Inside the TTL window: cached, no new store read — even though
        // the store changed behind the service's back (only SetAsync
        // invalidates immediately; this is the short-TTL contract).
        data.ConfigValues[StreamEffectsConfigService.LightsProviderKey] = "None";
        Assert.Equal("Hue", await config.GetProviderAsync());
        Assert.Equal(1, data.SingleKeyReads);

        // First call after expiry re-reads and sees the new value.
        now = now.AddMinutes(1);
        Assert.Equal("None", await config.GetProviderAsync());
        Assert.Equal(2, data.SingleKeyReads);
    }

    [Fact]
    public async Task GetProvider_ReadRacingKillWrite_MustNotCachePreWriteValue()
    {
        var data = new CountingDataService();
        data.ConfigValues[StreamEffectsConfigService.LightsProviderKey] = "Hue";
        var config = new StreamEffectsConfigService(data);

        // Stage the race deterministically: a probe read starts and is
        // held in flight; the kill-switch write (SetAsync) commits and
        // invalidates while it is outstanding; the read then completes
        // with its pre-write value.
        var gate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        data.GatedProviderRead = gate;
        var pollTask = config.GetProviderAsync();

        await config.SetAsync(StreamEffectsConfigService.LightsProviderKey, "None");
        gate.SetResult("Hue"); // the in-flight read's stale snapshot
        data.GatedProviderRead = null; // subsequent polls read the store for real

        // The raced poll itself returns its (pre-write) value once...
        Assert.Equal("Hue", await pollTask);
        // ...but it must not have cached that value past the invalidation:
        // the next poll re-reads and the kill bites immediately.
        Assert.Equal("None", await config.GetProviderAsync());
    }

    /// <summary>
    /// Wave2TestDataService counting single-key and category reads
    /// (optionally faulting/gating provider reads). Both config reads
    /// are virtual on the fake.
    /// </summary>
    private sealed class CountingDataService : Wave2TestDataService
    {
        public int SingleKeyReads;
        public int CategoryReads;
        public bool FaultProviderReads;
        public TaskCompletionSource<string?>? GatedProviderRead;

        public override Task<string?> GetConfigValueAsync(string key)
        {
            Interlocked.Increment(ref SingleKeyReads);
            if (key == StreamEffectsConfigService.LightsProviderKey)
            {
                if (FaultProviderReads)
                    return Task.FromException<string?>(new InvalidOperationException("config store down"));
                if (GatedProviderRead is { } gate)
                    return gate.Task;
            }
            return base.GetConfigValueAsync(key);
        }

        public override Task<IEnumerable<Config>> GetConfigsByCategoryAsync(string category)
        {
            Interlocked.Increment(ref CategoryReads);
            return base.GetConfigsByCategoryAsync(category);
        }
    }
}
