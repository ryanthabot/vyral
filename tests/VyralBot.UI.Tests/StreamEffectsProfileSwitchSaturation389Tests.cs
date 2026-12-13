using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services;
using VyralBot.Core.Services.Currency;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Profiles;
using VyralBot.Data.Entities;
using VyralBot.UI.Services;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #389 (follow-up from PR #387 review of #382): the #382 fix drops
/// StreamEffectsConfigService's 250ms provider TTL cache from a
/// ProfileSwitchedEvent handler on the shared EventBus. In production that
/// bus dispatches through a bounded channel (capacity 500, DropOldest, a
/// single reader capped at 16 in-flight dispatches behind a global
/// 4-handler semaphore), and PublishAsync only enqueues — so under bus
/// saturation the invalidation handler may not run until long after
/// ProfileService.SwitchProfileAsync has already rewritten
/// current_profile.txt (the instant ProfileAwareDataService re-points
/// every data read at the new profile). Until the handler runs (or the
/// 250ms TTL expires), GetProviderAsync keeps serving the PREVIOUS
/// profile's provider to the new profile's effects — the #382 defect,
/// narrowed to the saturation window.
///
/// The fix registers the same pure-clear callbacks on the synchronous
/// IProfileSwitchCacheRegistry, which ProfileService.SwitchProfileAsync
/// invokes after the current_profile.txt rewrite and BEFORE publishing
/// the event; the EventBus subscription remains as belt-and-braces.
///
/// The saturation test reproduces the lag against the PRODUCTION EventBus
/// (the #382 tests use Wave15DispatchingEventBus, which dispatches inline
/// on publish and therefore cannot observe queue lag), driven through the
/// real ProfileService.SwitchProfileAsync. Saturation is staged
/// deterministically: four gated filler handlers hold every handler
/// semaphore slot, so the profile-switch bus handler provably cannot
/// execute while the gate is shut (same pattern as
/// EventBusFloodAndDisposeTests, issue #114). The clock is frozen so the
/// TTL can never rescue the poll — only the synchronous invalidation
/// path can. Against the pre-fix code this test failed with
/// Expected "Webhook" / Actual "Hue".
///
/// The remaining tests pin the shared seam's contract (callback
/// isolation, duplicate registration, null guard) and the audited
/// same-pattern subscribers (CurrencyService, WatchtimeService), which
/// registered their existing profile-scoped clears on the same registry.
/// </summary>
public class StreamEffectsProfileSwitchSaturation389Tests : IDisposable
{
    private sealed record SaturationFillerEvent : EventBase;

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "vyral-profile-switch389-" + Guid.NewGuid().ToString("N"));
    private readonly string _profilesRoot;
    private readonly string _currentProfilePath;

    public StreamEffectsProfileSwitchSaturation389Tests()
    {
        _profilesRoot = Path.Combine(_root, "profiles");
        _currentProfilePath = Path.Combine(_root, "current_profile.txt");
        Directory.CreateDirectory(Path.Combine(_profilesRoot, "profile-a"));
        Directory.CreateDirectory(Path.Combine(_profilesRoot, "profile-b"));
        File.WriteAllText(_currentProfilePath, "profile-a");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task ProfileSwitch_UnderBusSaturation_ProbeMustNotServePreviousProfile()
    {
        var bus = new EventBus(NullLogger<EventBus>.Instance);
        var registry = new ProfileSwitchCacheRegistry();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            // ── Saturate the production bus: 4 gated handlers hold every
            // semaphore slot; further dispatches (incl. the switch event)
            // can only wait. ──────────────────────────────────────────
            var entered = 0;
            await bus.SubscribeAsync<SaturationFillerEvent>(async _ =>
            {
                Interlocked.Increment(ref entered);
                await gate.Task;
            });
            for (var i = 0; i < 8; i++)
                await bus.PublishAsync(new SaturationFillerEvent { Source = "test" });

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (Volatile.Read(ref entered) < 4 && DateTime.UtcNow < deadline)
                await Task.Delay(20);
            Assert.Equal(4, Volatile.Read(ref entered)); // precondition: semaphore exhausted

            // ── Profile A: seed the provider TTL cache. ───────────────
            var data = new Profile389DataService();
            data.ConfigValues[StreamEffectsConfigService.LightsProviderKey] = "Hue";
            var now = DateTimeOffset.UtcNow; // frozen: TTL expiry can never rescue the poll
            var config = new StreamEffectsConfigService(data, () => now, bus, registry);
            Assert.Equal("Hue", await config.GetProviderAsync());
            Assert.Equal(1, data.SingleKeyReads);

            // ── Switch to profile B through the real ProfileService.
            // The store flip stands in for ProfileAwareDataService
            // re-pointing at the new profile's DB the instant
            // current_profile.txt is rewritten (inside SwitchProfileAsync,
            // before the event is published). ────────────────────────
            data.ConfigValues[StreamEffectsConfigService.LightsProviderKey] = "Webhook";
            var profileService = CreateIsolatedProfileService(bus, registry);
            await profileService.SwitchProfileAsync("profile-b");

            // The switch has completed and the bus is STILL saturated
            // (gate shut), so the queued ProfileSwitchedEvent handler
            // provably has not run. The synchronous registry seam must
            // already have dropped the cache: the very next probe serves
            // profile B. (Pre-fix this asserted "Webhook" and got the
            // previous profile's cached "Hue".)
            Assert.Equal("Webhook", await config.GetProviderAsync());
            Assert.Equal(2, data.SingleKeyReads);

            // Belt-and-braces: once the bus drains, the event handler
            // still runs and invalidates (a harmless second clear).
            gate.TrySetResult();
            deadline = DateTime.UtcNow.AddSeconds(10);
            string? drained = null;
            while (DateTime.UtcNow < deadline)
            {
                drained = await config.GetProviderAsync();
                if (drained == "Webhook")
                    break;
                await Task.Delay(20);
            }
            Assert.Equal("Webhook", drained);
        }
        finally
        {
            gate.TrySetResult();
            bus.Dispose();
        }
    }

    // ── Registry seam contract ────────────────────────────────────────

    [Fact]
    public void Registry_ThrowingCallback_DoesNotThrowAndDoesNotBlockOthers()
    {
        var registry = new ProfileSwitchCacheRegistry();
        var ran = 0;
        registry.Register(() => throw new InvalidOperationException("boom"));
        registry.Register(() => Interlocked.Increment(ref ran));

        registry.InvalidateAll(); // must not throw: a bad callback never breaks the switch

        Assert.Equal(1, ran);
    }

    [Fact]
    public void Registry_DuplicateRegistration_InvokedOnce()
    {
        var registry = new ProfileSwitchCacheRegistry();
        var calls = 0;
        Action callback = () => calls++;

        registry.Register(callback);
        registry.Register(callback);
        registry.InvalidateAll();

        Assert.Equal(1, calls);
    }

    [Fact]
    public void Registry_RegisterNull_Throws()
    {
        Assert.Throws<ArgumentNullException>(
            () => new ProfileSwitchCacheRegistry().Register(null!));
    }

    // ── Audited same-pattern subscribers on the shared seam ───────────

    [Fact]
    public async Task Currency_RegistryInvalidation_DropsCachedSettingsSynchronously()
    {
        var registry = new ProfileSwitchCacheRegistry();
        var data = new Profile389DataService();
        data.StoredCurrencySettings = new CurrencySetting { CurrencyName = "ProfileAPoints", CurrencySymbol = "A" };
        var currency = new CurrencyService(
            NullLogger<CurrencyService>.Instance, data,
            new StubBoost389(), new StubLoyalty389(),
            switchCacheRegistry: registry);

        Assert.Equal("ProfileAPoints", (await currency.GetSettingsAsync())!.CurrencyName);
        Assert.Equal("ProfileAPoints", (await currency.GetSettingsAsync())!.CurrencyName);
        Assert.Equal(1, data.CurrencySettingsReads); // second call served from cache

        // Profile B's DB behind the same IDataService; the synchronous
        // seam alone (no bus event) must drop profile A's cached settings.
        data.StoredCurrencySettings = new CurrencySetting { CurrencyName = "ProfileBPoints", CurrencySymbol = "B" };
        registry.InvalidateAll();

        Assert.Equal("ProfileBPoints", (await currency.GetSettingsAsync())!.CurrencyName);
        Assert.Equal(2, data.CurrencySettingsReads);
    }

    [Fact]
    public async Task Watchtime_RegistryInvalidation_DropsStampsSynchronously()
    {
        var registry = new ProfileSwitchCacheRegistry();
        var data = new Profile389DataService();
        var watchtime = new WatchtimeService(
            data, NullLogger<WatchtimeService>.Instance,
            switchCacheRegistry: registry);

        await watchtime.RecordUserActivityAsync("viewer", "Twitch");
        Assert.Equal(1, data.WatchtimeSaves);
        await watchtime.RecordUserActivityAsync("viewer", "Twitch");
        Assert.Equal(1, data.WatchtimeSaves); // throttled by the activity stamp

        registry.InvalidateAll(); // synchronous seam: stamps drop now, no bus event

        await watchtime.RecordUserActivityAsync("viewer", "Twitch");
        Assert.Equal(2, data.WatchtimeSaves);
    }

    /// <summary>
    /// ProfileService with its storage root pointed at this test's temp
    /// dir (the public ctor hard-wires the real AppDataRoot). Same
    /// isolated-construction pattern as ProfileOnDiskNameValidationTests;
    /// additionally wires the production bus and the registry under test.
    /// </summary>
    private ProfileService CreateIsolatedProfileService(IEventBus bus, IProfileSwitchCacheRegistry registry)
    {
        var svc = (ProfileService)RuntimeHelpers.GetUninitializedObject(typeof(ProfileService));
        SetField(svc, "_logger", NullLogger<ProfileService>.Instance);
        SetField(svc, "_profilesRootPath", _profilesRoot);
        SetField(svc, "_currentProfilePath", _currentProfilePath);
        SetField(svc, "_eventBus", bus);
        SetField(svc, "_switchCacheRegistry", registry);
        return svc;
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = typeof(ProfileService).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"ProfileService.{name} moved — update the #389 tests");
        field.SetValue(target, value);
    }

    /// <summary>
    /// Counting Wave2TestDataService with real currency-settings and
    /// watchtime behavior for the audited-subscriber pins (same shape as
    /// the #382 counting fake, extended).
    /// </summary>
    private sealed class Profile389DataService : Wave2TestDataService
    {
        public int SingleKeyReads;
        public int CurrencySettingsReads;
        public CurrencySetting? StoredCurrencySettings;
        public int WatchtimeSaves;
        private UserWatchtime? _watchtime;

        public override Task<string?> GetConfigValueAsync(string key)
        {
            Interlocked.Increment(ref SingleKeyReads);
            return base.GetConfigValueAsync(key);
        }

        public override Task<CurrencySetting?> GetCurrencySettingsAsync()
        {
            Interlocked.Increment(ref CurrencySettingsReads);
            return Task.FromResult(StoredCurrencySettings);
        }

        public override Task SaveCurrencySettingsAsync(CurrencySetting settings)
        {
            StoredCurrencySettings = settings;
            return Task.CompletedTask;
        }

        public override Task<UserWatchtime?> GetUserWatchtimeAsync(string username, string platform)
            => Task.FromResult(_watchtime ??= new UserWatchtime
            {
                Username = username,
                Platform = platform,
                TotalMinutes = 0,
                LastSeenAt = DateTime.UtcNow,
                FirstSeenAt = DateTime.UtcNow,
                StreamSessionMinutes = 0,
                LastStreamId = null,
                IsActive = true,
            });

        public override Task SaveUserWatchtimeAsync(UserWatchtime watchtime)
        {
            _watchtime = watchtime;
            Interlocked.Increment(ref WatchtimeSaves);
            return Task.CompletedTask;
        }
    }

    // Minimal boost/loyalty stubs (same shape as CurrencyRefundFaultTests):
    // the settings/activity paths under test never consult them.
    private sealed class StubBoost389 : ICurrencyBoostService
    {
        public Task<double> GetActiveMultiplierAsync(string? platform = null) => Task.FromResult(1.0);
        public Task<CurrencyBoost> StartBoostAsync(double multiplier, int durationMinutes, string reason, string source = "Manual", string? platform = null) => throw new NotImplementedException();
        public Task<bool> EndBoostAsync(string boostId) => throw new NotImplementedException();
        public Task<IEnumerable<CurrencyBoost>> GetActiveBoostsAsync(string? platform = null) => throw new NotImplementedException();
        public Task<IEnumerable<CurrencyBoost>> GetBoostHistoryAsync(int limit = 50) => throw new NotImplementedException();
        public Task ExpireBoostsAsync() => throw new NotImplementedException();
        public Task<CurrencyBoost?> TriggerHypeTrainBoostAsync(string platform, int level) => throw new NotImplementedException();
    }

    private sealed class StubLoyalty389 : ILoyaltyTierService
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
