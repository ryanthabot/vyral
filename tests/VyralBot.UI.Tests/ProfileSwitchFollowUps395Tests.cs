using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.Chat;
using VyralBot.Core.Services.Currency;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Profiles;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #395 (#391 follow-ups): three profile-switch cache seams.
/// 1. ChatEventSettingsService's registry clear must not block the switch
///    thread while a cache load is in flight (its clear takes the cache
///    semaphore synchronously today).
/// 2. SoundService's per-profile sounds-directory pointer only refreshes
///    from a queued ProfileSwitchedEvent bus handler, so a lagged/dropped
///    event leaves it serving the previous profile's library.
/// 3. CurrencyService cache fills started before a switch can complete
///    after invalidation and repopulate the previous profile's values.
/// </summary>
public class ProfileSwitchFollowUps395Tests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "vyral-profile-switch395-" + Guid.NewGuid().ToString("N"));

    public ProfileSwitchFollowUps395Tests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // ── 1. ChatEvent: registry clear must be non-blocking ─────────────

    [Fact]
    public async Task ChatEvent_RegistryInvalidate_DoesNotBlockWhileCacheLoadInFlight()
    {
        var registry = new ProfileSwitchCacheRegistry();
        var settingA = new ChatEventSetting { Platform = "Twitch", EventType = "Follow", AutoReplyMessage = "A" };
        var settingB = new ChatEventSetting { Platform = "Twitch", EventType = "Follow", AutoReplyMessage = "B" };
        var data = new GatedChatEventDataService(new[] { settingA });

        var svc = new ChatEventSettingsService(
            data, NullLogger<ChatEventSettingsService>.Instance,
            new DroppingEventBus(), registry);

        // Start a cache load that holds the cache semaphore across a gated
        // data read (profile A's rows).
        var loadTask = svc.GetSettingAsync("Twitch", "Follow");
        await data.LoadEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The switch thread invokes the registry synchronously. It must
        // return promptly even though the load above has not finished —
        // a hung/slow ChatEvent clear must not stall SwitchProfileAsync.
        var invalidateTask = Task.Run(() => registry.InvalidateAll());
        var winner = await Task.WhenAny(invalidateTask, Task.Delay(TimeSpan.FromSeconds(3)));
        try
        {
            Assert.Same(invalidateTask, winner);

            // Profile B's rows now sit behind the same data service; once
            // the gated pre-switch load settles, both the in-flight read
            // itself (its fill discards on the generation bump and
            // retries) and a fresh read must serve profile B, never the
            // pre-switch fill. The deferred dictionary clear also runs
            // eventually, which only forces one more reload of B.
            data.Stored = new[] { settingB };
            data.ReleaseGate();
            Assert.Equal("B", (await loadTask.WaitAsync(TimeSpan.FromSeconds(10)))?.AutoReplyMessage);

            Assert.Equal("B", (await svc.GetSettingAsync("Twitch", "Follow"))?.AutoReplyMessage);
        }
        finally
        {
            data.ReleaseGate();
        }
    }

    // ── 2. SoundService: sounds-directory pointer on profile switch ───

    [Fact]
    public void SoundService_RegistryInvalidate_RefreshesSoundsDirectoryWithoutBusDelivery()
    {
        var registry = new ProfileSwitchCacheRegistry();
        var profileService = new MutableProfileService(_root, "profile-a");
        var soundsA = Path.Combine(_root, "profile-a", "data", "sounds");
        var soundsB = Path.Combine(_root, "profile-b", "data", "sounds");
        Directory.CreateDirectory(soundsA);
        Directory.CreateDirectory(soundsB);
        File.WriteAllText(Path.Combine(soundsA, "a-only.wav"), "a");
        File.WriteAllText(Path.Combine(soundsB, "b-only.wav"), "b");

        // The bus never delivers (saturated / DropOldest): the only timely
        // seam is the synchronous profile-switch registry, exactly as for
        // the #389 caches.
        var svc = new SoundService(
            NullLogger<SoundService>.Instance,
            new Wave2TestDataService(),
            profileService,
            new DroppingEventBus(),
            switchCacheRegistry: registry);

        Assert.Equal(soundsA, svc.GetSoundsDirectory());
        Assert.True(svc.SoundFileExists("a-only.wav"));

        // SwitchProfileAsync rewrites current_profile.txt (the mutable
        // pointer flips) then invokes the registry synchronously — no
        // bus delivery involved.
        profileService.Current = "profile-b";
        registry.InvalidateAll();

        Assert.Equal(soundsB, svc.GetSoundsDirectory());
        Assert.True(svc.SoundFileExists("b-only.wav"));
        Assert.False(svc.SoundFileExists("a-only.wav"));
    }

    // ── 3. Currency: pre-switch fill must not resurrect after switch ──

    [Fact]
    public async Task Currency_PreSwitchSettingsFill_CompletingPostSwitch_MustNotRecacheOldProfile()
    {
        var registry = new ProfileSwitchCacheRegistry();
        var settingsA = new CurrencySetting { CurrencyName = "ProfileAPoints", CurrencySymbol = "A" };
        var settingsB = new CurrencySetting { CurrencyName = "ProfileBPoints", CurrencySymbol = "B" };
        var data = new GatedCurrencyDataService(settingsA);

        var currency = new CurrencyService(
            NullLogger<CurrencyService>.Instance, data,
            new StubBoost395(), new StubLoyalty395(),
            switchCacheRegistry: registry);

        // Fill starts pre-switch: the read is gated and will return
        // profile A's row whenever it is released.
        var inflight = currency.GetSettingsAsync();
        await data.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Switch: profile B's DB behind the same service + synchronous
        // invalidation (the #389/#391 seam).
        data.Stored = settingsB;
        registry.InvalidateAll();

        data.ReleaseGate();
        await inflight.WaitAsync(TimeSpan.FromSeconds(10));

        // The pre-switch fill completed after invalidation; it must not
        // have repopulated the cache with profile A's settings.
        Assert.Equal("ProfileBPoints", (await currency.GetSettingsAsync())!.CurrencyName);
        Assert.True(data.CurrencySettingsReads >= 2,
            $"expected a post-switch re-read, reads={data.CurrencySettingsReads}");
    }

    [Fact]
    public async Task Currency_PreSwitchUnifiedFill_CompletingPostSwitch_MustNotRecacheOldProfile()
    {
        var registry = new ProfileSwitchCacheRegistry();
        var data = new GatedUnifiedDataService();

        var currency = new CurrencyService(
            NullLogger<CurrencyService>.Instance, data,
            new StubBoost395(), new StubLoyalty395(),
            switchCacheRegistry: registry);

        // Resolution starts pre-switch: the unified-config read is gated
        // and will answer "true" (profile A: unified on, alice's balance
        // lives on her Discord account) whenever released.
        var inflight = currency.GetBalanceAsync("alice", "Twitch");
        await data.ConfigReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Switch: profile B has unified balances OFF, and the synchronous
        // invalidation bumps the generation.
        data.ConfigValues["Linking.UnifiedBalances"] = "false";
        registry.InvalidateAll();

        data.ReleaseGate();

        // The pre-switch fill must not resurrect: neither the in-flight
        // resolution nor a fresh one may serve profile A's Discord
        // balance (999) — profile B answers from alice's Twitch row (111).
        Assert.Equal(111, await inflight.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(111, await currency.GetBalanceAsync("alice", "Twitch"));
        Assert.True(data.ViewerIdReads >= 1 || data.ConfigReads >= 2,
            $"expected a post-switch re-read, configReads={data.ConfigReads} viewerReads={data.ViewerIdReads}");
    }

    // ── Fakes ─────────────────────────────────────────────────────────

    /// <summary>Bus whose Publish never dispatches (saturated/DropOldest stand-in).</summary>
    private sealed class DroppingEventBus : IEventBus
    {
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent => Task.CompletedTask;

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }
        public int SubscriptionCount => 0;
    }

    /// <summary>
    /// First chat-event load is gated (returns the pre-switch snapshot);
    /// later loads return <see cref="Stored"/> immediately.
    /// </summary>
    private sealed class GatedChatEventDataService : Wave2TestDataService
    {
        private readonly IEnumerable<ChatEventSetting> _inFlightSnapshot;
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        public GatedChatEventDataService(IEnumerable<ChatEventSetting> inFlightSnapshot)
            => _inFlightSnapshot = inFlightSnapshot;

        public TaskCompletionSource LoadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IEnumerable<ChatEventSetting> Stored { get; set; } = Array.Empty<ChatEventSetting>();

        public void ReleaseGate() => _gate.TrySetResult();

        public override async Task<IEnumerable<ChatEventSetting>> GetAllChatEventSettingsAsync(string? platform = null)
        {
            if (Interlocked.Increment(ref _reads) == 1)
            {
                LoadEntered.TrySetResult();
                await _gate.Task;
                return _inFlightSnapshot;
            }

            return Stored;
        }
    }

    /// <summary>
    /// First currency-settings read is gated (returns the pre-switch
    /// snapshot); later reads return <see cref="Stored"/> immediately.
    /// </summary>
    private sealed class GatedCurrencyDataService : Wave2TestDataService
    {
        private readonly CurrencySetting _inFlightSnapshot;
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        public GatedCurrencyDataService(CurrencySetting inFlightSnapshot)
            => _inFlightSnapshot = inFlightSnapshot;

        public TaskCompletionSource ReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CurrencySetting? Stored { get; set; }
        public int CurrencySettingsReads => Volatile.Read(ref _reads);

        public void ReleaseGate() => _gate.TrySetResult();

        public override async Task<CurrencySetting?> GetCurrencySettingsAsync()
        {
            if (Interlocked.Increment(ref _reads) == 1)
            {
                ReadEntered.TrySetResult();
                await _gate.Task;
                return _inFlightSnapshot;
            }

            return Stored;
        }

        public override Task SaveCurrencySettingsAsync(CurrencySetting settings)
        {
            Stored = settings;
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// First unified-config read is gated (answers the pre-switch "true");
    /// later reads serve <see cref="Wave2TestDataService.ConfigValues"/>.
    /// alice is linked Twitch+Discord (canonical = Discord, balance 999);
    /// her Twitch row holds 111.
    /// </summary>
    private sealed class GatedUnifiedDataService : Wave2TestDataService
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _configReads;
        private int _viewerIdReads;

        public TaskCompletionSource ConfigReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ConfigReads => Volatile.Read(ref _configReads);
        public int ViewerIdReads => Volatile.Read(ref _viewerIdReads);

        public void ReleaseGate() => _gate.TrySetResult();

        public override async Task<string?> GetConfigValueAsync(string key)
        {
            if (key == "Linking.UnifiedBalances" && Interlocked.Increment(ref _configReads) == 1)
            {
                ConfigReadEntered.TrySetResult();
                await _gate.Task;
                return "true"; // profile A's answer, captured pre-switch
            }

            if (key == "Linking.UnifiedBalances")
                Interlocked.Increment(ref _configReads);

            return await base.GetConfigValueAsync(key);
        }

        public override Task<string?> GetViewerIdAsync(string username, string platform)
        {
            Interlocked.Increment(ref _viewerIdReads);
            return Task.FromResult<string?>("viewer-alice");
        }

        public override Task<IEnumerable<LinkedAccount>> GetLinkedAccountsByViewerIdAsync(string viewerId)
            => Task.FromResult<IEnumerable<LinkedAccount>>(new[]
            {
                new LinkedAccount { ViewerId = viewerId, Username = "alice", Platform = "Twitch" },
                new LinkedAccount { ViewerId = viewerId, Username = "alice", Platform = "Discord" },
            });

        public override Task<UserCurrency?> GetUserCurrencyAsync(string username, string platform)
            => Task.FromResult<UserCurrency?>(new UserCurrency
            {
                Username = username,
                Platform = platform,
                Balance = platform == "Discord" ? 999 : 111,
            });
    }

    /// <summary>Profile seam whose current profile can be flipped mid-session.</summary>
    private sealed class MutableProfileService : IProfileService
    {
        private readonly string _root;

        public MutableProfileService(string root, string current)
        {
            _root = root;
            Current = current;
        }

        public string Current { get; set; }

        public string? GetCurrentProfileName() => Current;
        public string GetProfileDataPath(string profileName) => Path.Combine(_root, profileName, "data");
        public string GetProfileCredentialsPath(string profileName) => Path.Combine(_root, profileName);

        public Task<VyralBot.Core.Models.Profile> GetCurrentProfileAsync() => throw new NotImplementedException();
        public Task<IEnumerable<VyralBot.Core.Models.Profile>> GetProfilesAsync() => throw new NotImplementedException();
        public Task<VyralBot.Core.Models.Profile> CreateProfileAsync(string name, string? displayName = null, string? pinCode = null) => throw new NotImplementedException();
        public Task SwitchProfileAsync(string name, string? pinCode = null) => throw new NotImplementedException();
        public Task DeleteProfileAsync(string name) => throw new NotImplementedException();
        public Task<bool> ValidatePinAsync(string profileName, string pinCode) => throw new NotImplementedException();
        public Task UpdateProfilePinAsync(string profileName, string? currentPin, string? newPin) => throw new NotImplementedException();
        public Task UpdateProfileAsync(VyralBot.Core.Models.Profile profile) => throw new NotImplementedException();
        public Task<string> ExportProfileAsync(string profileName, string destinationPath) => throw new NotImplementedException();
        public Task<VyralBot.Core.Models.Profile> ImportProfileAsync(string zipPath) => throw new NotImplementedException();
    }

    private sealed class StubBoost395 : ICurrencyBoostService
    {
        public Task<double> GetActiveMultiplierAsync(string? platform = null) => Task.FromResult(1.0);
        public Task<CurrencyBoost> StartBoostAsync(double multiplier, int durationMinutes, string reason, string source = "Manual", string? platform = null) => throw new NotImplementedException();
        public Task<bool> EndBoostAsync(string boostId) => throw new NotImplementedException();
        public Task<IEnumerable<CurrencyBoost>> GetActiveBoostsAsync(string? platform = null) => throw new NotImplementedException();
        public Task<IEnumerable<CurrencyBoost>> GetBoostHistoryAsync(int limit = 50) => throw new NotImplementedException();
        public Task ExpireBoostsAsync() => throw new NotImplementedException();
        public Task<CurrencyBoost?> TriggerHypeTrainBoostAsync(string platform, int level) => throw new NotImplementedException();
    }

    private sealed class StubLoyalty395 : ILoyaltyTierService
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
