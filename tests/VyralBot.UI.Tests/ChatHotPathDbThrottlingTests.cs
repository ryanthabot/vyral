using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services;
using VyralBot.Core.Services.Currency;
using VyralBot.Core.Services.EventBus;
using VyralBot.Data;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #91 reproduction: every non-command chat message used to do inline
/// SQLite read-modify-write in the generic chat handler — watchtime
/// (<see cref="WatchtimeService.RecordUserActivityAsync"/> SELECT+UPDATE per
/// message), chat-activity currency
/// (<see cref="CurrencyService.AwardChatActivityAsync"/> SELECT per message
/// even when returning on cooldown), and the first-chat bonus
/// (<see cref="CurrencyService.AwardFirstChatBonusAsync"/> SELECT forever).
///
/// These tests pin the desired behavior with a counting fake
/// <see cref="IDataService"/>: repeated messages from the same viewer inside
/// the throttle/cooldown window must not re-hit the database, while the
/// awards themselves (amounts, one-time semantics, account-gate serialization
/// under concurrency) stay exactly as before. They fail on the unfixed code
/// because every message performs its own SELECT (and watchtime its UPDATE).
/// </summary>
public class ChatHotPathDbThrottlingTests
{
    private const string Platform = "Twitch";

    // ----------------------------------------------------------------------
    // Counting fake IDataService (DispatchProxy, like the issue-#5 tests)
    // ----------------------------------------------------------------------

    public class CountingDataHandler : DispatchProxy
    {
        private readonly object _sync = new();
        private readonly Dictionary<string, UserCurrency> _currencies = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, UserWatchtime> _watchtimes = new(StringComparer.OrdinalIgnoreCase);

        public CurrencySetting Settings { get; } = new()
        {
            CurrencyName = "Points",
            CurrencySymbol = "⭐",
            ChatActivityEnabled = true,
            ChatActivityCooldown = 120,
            ChatActivityAmount = 5,
            FirstChatBonusEnabled = true,
            FirstChatBonusAmount = 50,
            WatchTimeEnabled = true,
            WatchTimeInterval = 60,
            WatchTimeAmount = 10,
        };

        public int GetUserCurrencyCalls { get; private set; }
        public int SaveUserCurrencyCalls { get; private set; }
        public int GetUserWatchtimeCalls { get; private set; }
        public int SaveUserWatchtimeCalls { get; private set; }
        public List<CurrencyTransaction> Transactions { get; } = new();

        /// <summary>
        /// Issue #140 fault injection: when set, the first
        /// <c>SaveUserCurrencyAsync</c> whose row matches this predicate throws
        /// instead of persisting (the predicate then clears itself, so exactly
        /// one save fails). Lets tests drive the failed-payout paths.
        /// </summary>
        public Func<UserCurrency, bool>? FailSaveUserCurrencyWhen { get; set; }

        /// <summary>Same one-shot fault injection for watchtime saves.</summary>
        public Func<UserWatchtime, bool>? FailSaveUserWatchtimeWhen { get; set; }

        /// <summary>
        /// Models switching to a different profile: the backing store is a
        /// different (empty) database, so every row and counter resets. The
        /// in-memory stamps under test live in the services, not here — that
        /// is exactly the leak these pins watch for.
        /// </summary>
        public void SimulateNewProfile()
        {
            lock (_sync)
            {
                _currencies.Clear();
                _watchtimes.Clear();
                Transactions.Clear();
                GetUserCurrencyCalls = 0;
                SaveUserCurrencyCalls = 0;
                GetUserWatchtimeCalls = 0;
                SaveUserWatchtimeCalls = 0;
                FailSaveUserCurrencyWhen = null;
                FailSaveUserWatchtimeWhen = null;
            }
        }

        private static string Key(string username, string platform) => username + "|" + platform;

        public void SeedCurrency(string username, string platform, int balance, DateTime? lastChatActivity = null)
        {
            lock (_sync)
            {
                _currencies[Key(username, platform)] = new UserCurrency
                {
                    Username = username,
                    Platform = platform,
                    Balance = balance,
                    TotalEarned = balance,
                    LastChatActivityUpdate = lastChatActivity,
                };
            }
        }

        public int BalanceOf(string username, string platform)
        {
            lock (_sync)
            {
                return _currencies.TryGetValue(Key(username, platform), out var row) ? row.Balance : 0;
            }
        }

        public bool HasWatchtimeRow(string username, string platform)
        {
            lock (_sync)
            {
                return _watchtimes.ContainsKey(Key(username, platform));
            }
        }

        public string? WatchtimeStreamIdOf(string username, string platform)
        {
            lock (_sync)
            {
                return _watchtimes.TryGetValue(Key(username, platform), out var row) ? row.LastStreamId : null;
            }
        }

        private static UserCurrency CloneCurrency(UserCurrency row) => new()
        {
            Id = row.Id,
            Username = row.Username,
            Platform = row.Platform,
            Balance = row.Balance,
            TotalEarned = row.TotalEarned,
            TotalSpent = row.TotalSpent,
            LastWatchTimeUpdate = row.LastWatchTimeUpdate,
            LastChatActivityUpdate = row.LastChatActivityUpdate,
            CreatedAt = row.CreatedAt,
            UpdatedAt = row.UpdatedAt,
        };

        private static UserWatchtime CloneWatchtime(UserWatchtime row) => new()
        {
            Id = row.Id,
            Username = row.Username,
            Platform = row.Platform,
            TotalMinutes = row.TotalMinutes,
            LastSeenAt = row.LastSeenAt,
            FirstSeenAt = row.FirstSeenAt,
            StreamSessionMinutes = row.StreamSessionMinutes,
            LastStreamId = row.LastStreamId,
            IsActive = row.IsActive,
            UpdatedAt = row.UpdatedAt,
        };

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod?.Name ?? "(null)";

            switch (name)
            {
                case nameof(IDataService.GetConfigValueAsync):
                    return Task.FromResult<string?>(null);

                case nameof(IDataService.GetViewerIdAsync):
                    return Task.FromResult<string?>(null);

                case nameof(IDataService.GetLinkedAccountsByViewerIdAsync):
                    return Task.FromResult<IEnumerable<LinkedAccount>>(Array.Empty<LinkedAccount>());

                case nameof(IDataService.GetCurrencySettingsAsync):
                    return Task.FromResult<CurrencySetting?>(Settings);

                case nameof(IDataService.SaveCurrencySettingsAsync):
                    return Task.CompletedTask;

                case nameof(IDataService.GetUserCurrencyAsync):
                {
                    var key = Key((string)args![0]!, (string)args[1]!);
                    lock (_sync)
                    {
                        GetUserCurrencyCalls++;
                        return Task.FromResult(_currencies.TryGetValue(key, out var row) ? CloneCurrency(row) : null);
                    }
                }

                case nameof(IDataService.SaveUserCurrencyAsync):
                {
                    var row = (UserCurrency)args![0]!;
                    lock (_sync)
                    {
                        SaveUserCurrencyCalls++;
                        if (FailSaveUserCurrencyWhen != null && FailSaveUserCurrencyWhen(row))
                        {
                            FailSaveUserCurrencyWhen = null;
                            throw new InvalidOperationException(
                                "Injected SaveUserCurrencyAsync failure (#140 pin).");
                        }
                        _currencies[Key(row.Username, row.Platform)] = CloneCurrency(row);
                    }
                    return Task.CompletedTask;
                }

                case nameof(IDataService.SaveCurrencyTransactionAsync):
                {
                    lock (_sync)
                    {
                        Transactions.Add((CurrencyTransaction)args![0]!);
                    }
                    return Task.CompletedTask;
                }

                case nameof(IDataService.AddPlatformEarningsAsync):
                    return Task.CompletedTask;

                case nameof(IDataService.GetUserWatchtimeAsync):
                {
                    var key = Key((string)args![0]!, (string)args[1]!);
                    lock (_sync)
                    {
                        GetUserWatchtimeCalls++;
                        return Task.FromResult(_watchtimes.TryGetValue(key, out var row) ? CloneWatchtime(row) : null);
                    }
                }

                case nameof(IDataService.SaveUserWatchtimeAsync):
                {
                    var row = (UserWatchtime)args![0]!;
                    lock (_sync)
                    {
                        SaveUserWatchtimeCalls++;
                        if (FailSaveUserWatchtimeWhen != null && FailSaveUserWatchtimeWhen(row))
                        {
                            FailSaveUserWatchtimeWhen = null;
                            throw new InvalidOperationException(
                                "Injected SaveUserWatchtimeAsync failure (#140 pin).");
                        }
                        _watchtimes[Key(row.Username, row.Platform)] = CloneWatchtime(row);
                    }
                    return Task.CompletedTask;
                }

                case nameof(IDataService.GetActiveViewersAsync):
                {
                    lock (_sync)
                    {
                        var active = _watchtimes.Values.Where(w => w.IsActive).Select(CloneWatchtime).ToList();
                        return Task.FromResult<IEnumerable<UserWatchtime>>(active);
                    }
                }

                default:
                    throw new NotImplementedException(
                        $"Counting fake IDataService: '{name}' is not needed by these tests.");
            }
        }
    }

    private sealed class StubBoostService : ICurrencyBoostService
    {
        public Task<double> GetActiveMultiplierAsync(string? platform = null) => Task.FromResult(1.0);
        public Task<CurrencyBoost> StartBoostAsync(double multiplier, int durationMinutes, string reason, string source = "Manual", string? platform = null) => throw new NotImplementedException();
        public Task<bool> EndBoostAsync(string boostId) => throw new NotImplementedException();
        public Task<IEnumerable<CurrencyBoost>> GetActiveBoostsAsync(string? platform = null) => throw new NotImplementedException();
        public Task<IEnumerable<CurrencyBoost>> GetBoostHistoryAsync(int limit = 50) => throw new NotImplementedException();
        public Task ExpireBoostsAsync() => throw new NotImplementedException();
        public Task<CurrencyBoost?> TriggerHypeTrainBoostAsync(string platform, int level) => throw new NotImplementedException();
    }

    private sealed class StubLoyaltyTierService : ILoyaltyTierService
    {
        public Task<double> GetTierMultiplierAsync(string username, string platform) => Task.FromResult(1.0);
        public Task<IEnumerable<LoyaltyTier>> GetTiersAsync() => throw new NotImplementedException();
        public Task<LoyaltyTier?> GetUserTierAsync(string username, string platform) => throw new NotImplementedException();
        public Task<LoyaltyTier?> GetNextTierAsync(string username, string platform) => throw new NotImplementedException();
        public Task<LoyaltyTier?> EvaluateTierAsync(int totalEarned) => throw new NotImplementedException();
        public Task SaveTierAsync(LoyaltyTier tier) => throw new NotImplementedException();
        public Task DeleteTierAsync(string id) => throw new NotImplementedException();
    }

    private sealed class Harness
    {
        public Harness(bool wireEventBusForProfileSwitch = false)
        {
            // The profile-switch pins wire the same shared bus DI hands both
            // services in production, so their ProfileSwitchedEvent handlers
            // (stamp clearing) are really subscribed — as in App.xaml.cs.
            Bus = wireEventBusForProfileSwitch ? new Wave15DispatchingEventBus() : null;

            var proxy = DispatchProxy.Create<IDataService, CountingDataHandler>();
            Data = (CountingDataHandler)(object)proxy;
            Currency = new CurrencyService(
                NullLogger<CurrencyService>.Instance,
                proxy,
                new StubBoostService(),
                new StubLoyaltyTierService(),
                eventBus: Bus,
                utcNow: () => Now);
            Watchtime = new WatchtimeService(
                proxy,
                NullLogger<WatchtimeService>.Instance,
                eventBus: Bus,
                utcNow: () => Now);
        }

        public CountingDataHandler Data { get; }
        public CurrencyService Currency { get; }
        public WatchtimeService Watchtime { get; }

        /// <summary>Inline-dispatch bus (see <see cref="Wave15DispatchingEventBus"/>), or null when not wired.</summary>
        public Wave15DispatchingEventBus? Bus { get; }

        /// <summary>Fake clock fed to both services; starts at real "now".</summary>
        public DateTime Now { get; private set; } = DateTime.UtcNow;

        public void Advance(TimeSpan by) => Now = Now.Add(by);

        /// <summary>
        /// Switches profile the way production does: subsequent data access
        /// hits the new profile's (empty) database, then
        /// <see cref="ProfileSwitchedEvent"/> is published on the shared bus
        /// so profile-keyed in-memory stamps must be dropped.
        /// </summary>
        public async Task SwitchProfileAsync()
        {
            Data.SimulateNewProfile();
            await Bus!.PublishAsync(new ProfileSwitchedEvent
            {
                Source = "System",
                OldProfileName = "profile-a",
                NewProfileName = "profile-b",
            });
        }
    }

    // ----------------------------------------------------------------------
    // Watchtime: SELECT+UPDATE per message today
    // ----------------------------------------------------------------------

    [Fact]
    public async Task Watchtime_RepeatedMessages_SameUser_OnlyFirstHitsDatabase()
    {
        var h = new Harness();

        for (var i = 0; i < 5; i++)
        {
            await h.Watchtime.RecordUserActivityAsync("alice", Platform);
        }

        Assert.True(h.Data.HasWatchtimeRow("alice", Platform));
        Assert.Equal(1, h.Data.GetUserWatchtimeCalls);
        Assert.Equal(1, h.Data.SaveUserWatchtimeCalls);
    }

    [Fact]
    public async Task Watchtime_DifferentUsers_EachRecordedOnce()
    {
        var h = new Harness();

        await h.Watchtime.RecordUserActivityAsync("alice", Platform);
        await h.Watchtime.RecordUserActivityAsync("bob", Platform);
        await h.Watchtime.RecordUserActivityAsync("alice", Platform);

        Assert.Equal(2, h.Data.GetUserWatchtimeCalls);
        Assert.Equal(2, h.Data.SaveUserWatchtimeCalls);
    }

    // ----------------------------------------------------------------------
    // Chat activity: SELECT per message even when returning on cooldown
    // ----------------------------------------------------------------------

    [Fact]
    public async Task ChatActivity_RepeatedMessagesWithinCooldown_AwardsOnce_ThenNoDbReads()
    {
        var h = new Harness();
        // Cooldown (120s) long elapsed -> first message is due an award.
        h.Data.SeedCurrency("alice", Platform, balance: 0, lastChatActivity: DateTime.UtcNow.AddMinutes(-10));

        await h.Currency.AwardChatActivityAsync("alice", Platform);
        Assert.Equal(5, h.Data.BalanceOf("alice", Platform));
        var readsAfterFirst = h.Data.GetUserCurrencyCalls;

        for (var i = 0; i < 4; i++)
        {
            await h.Currency.AwardChatActivityAsync("alice", Platform);
        }

        // Still exactly one award, and the cooled-down repeats performed no
        // further currency SELECTs (in-memory cooldown stamp answered them).
        Assert.Equal(5, h.Data.BalanceOf("alice", Platform));
        Assert.Equal(readsAfterFirst, h.Data.GetUserCurrencyCalls);
    }

    [Fact]
    public async Task ChatActivity_PersistedCooldownNotElapsed_NoAward()
    {
        var h = new Harness();
        // Persisted stamp says "awarded 1s ago" (e.g. state survives a restart):
        // the first post-restart check must still honor it and pay nothing.
        h.Data.SeedCurrency("alice", Platform, balance: 100, lastChatActivity: DateTime.UtcNow.AddSeconds(-1));

        await h.Currency.AwardChatActivityAsync("alice", Platform);

        Assert.Equal(100, h.Data.BalanceOf("alice", Platform));
    }

    [Fact]
    public async Task ChatActivity_ConcurrentMessages_AwardExactlyOnce()
    {
        var h = new Harness();
        h.Data.SeedCurrency("alice", Platform, balance: 0, lastChatActivity: DateTime.UtcNow.AddMinutes(-10));

        await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => h.Currency.AwardChatActivityAsync("alice", Platform)));

        Assert.Equal(5, h.Data.BalanceOf("alice", Platform));
    }

    // ----------------------------------------------------------------------
    // First-chat bonus: SELECT forever today
    // ----------------------------------------------------------------------

    [Fact]
    public async Task FirstChatBonus_NewUser_PaidOnce_ThenNoDbReads()
    {
        var h = new Harness();

        await h.Currency.AwardFirstChatBonusAsync("newbie", Platform);
        Assert.Equal(50, h.Data.BalanceOf("newbie", Platform));
        var readsAfterFirst = h.Data.GetUserCurrencyCalls;

        for (var i = 0; i < 4; i++)
        {
            await h.Currency.AwardFirstChatBonusAsync("newbie", Platform);
        }

        Assert.Equal(50, h.Data.BalanceOf("newbie", Platform));
        Assert.Equal(readsAfterFirst, h.Data.GetUserCurrencyCalls);
    }

    [Fact]
    public async Task FirstChatBonus_ExistingUser_NeverPaid_ThenNoDbReads()
    {
        var h = new Harness();
        h.Data.SeedCurrency("regular", Platform, balance: 10);

        await h.Currency.AwardFirstChatBonusAsync("regular", Platform);
        var readsAfterFirst = h.Data.GetUserCurrencyCalls;

        for (var i = 0; i < 4; i++)
        {
            await h.Currency.AwardFirstChatBonusAsync("regular", Platform);
        }

        Assert.Equal(10, h.Data.BalanceOf("regular", Platform));
        Assert.Equal(readsAfterFirst, h.Data.GetUserCurrencyCalls);
    }

    // ----------------------------------------------------------------------
    // Window expiry: throttling must not swallow credits owed after it lapses
    // ----------------------------------------------------------------------

    [Fact]
    public async Task Watchtime_AfterPersistWindow_NextMessagePersistsAgain()
    {
        var h = new Harness();

        await h.Watchtime.RecordUserActivityAsync("alice", Platform);
        Assert.Equal(1, h.Data.GetUserWatchtimeCalls);

        h.Advance(TimeSpan.FromSeconds(30));
        await h.Watchtime.RecordUserActivityAsync("alice", Platform);
        Assert.Equal(1, h.Data.GetUserWatchtimeCalls); // still inside the 1-min throttle

        h.Advance(TimeSpan.FromSeconds(31)); // 61s after the persist
        await h.Watchtime.RecordUserActivityAsync("alice", Platform);
        Assert.Equal(2, h.Data.GetUserWatchtimeCalls);
        Assert.Equal(2, h.Data.SaveUserWatchtimeCalls);
    }

    [Fact]
    public async Task Watchtime_StreamIdChange_BypassesThrottle()
    {
        var h = new Harness();

        await h.Watchtime.RecordUserActivityAsync("alice", Platform, streamId: "stream-1");
        await h.Watchtime.RecordUserActivityAsync("alice", Platform, streamId: "stream-1");
        Assert.Equal(1, h.Data.GetUserWatchtimeCalls);

        // A new stream must reset the session promptly, throttle or not.
        await h.Watchtime.RecordUserActivityAsync("alice", Platform, streamId: "stream-2");
        Assert.Equal(2, h.Data.GetUserWatchtimeCalls);
        Assert.Equal("stream-2", h.Data.WatchtimeStreamIdOf("alice", Platform));
    }

    [Fact]
    public async Task ChatActivity_AfterCooldownWindow_AwardsAgain()
    {
        var h = new Harness();
        h.Data.SeedCurrency("alice", Platform, balance: 0, lastChatActivity: h.Now.AddMinutes(-10));

        await h.Currency.AwardChatActivityAsync("alice", Platform);
        Assert.Equal(5, h.Data.BalanceOf("alice", Platform));

        h.Advance(TimeSpan.FromSeconds(30)); // inside the 120s cooldown
        await h.Currency.AwardChatActivityAsync("alice", Platform);
        Assert.Equal(5, h.Data.BalanceOf("alice", Platform));

        h.Advance(TimeSpan.FromSeconds(91)); // 121s after the award — cooldown lapsed
        await h.Currency.AwardChatActivityAsync("alice", Platform);
        Assert.Equal(10, h.Data.BalanceOf("alice", Platform));
    }

    [Fact]
    public async Task FirstChatBonus_ConcurrentFirstMessages_PaidExactlyOnce()
    {
        var h = new Harness();

        await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => h.Currency.AwardFirstChatBonusAsync("newbie", Platform)));

        Assert.Equal(50, h.Data.BalanceOf("newbie", Platform));
    }

    // ----------------------------------------------------------------------
    // Issue #140 pins: failed-payout paths must stay retryable and must
    // never double-credit; profile switches must not leak stamps.
    // ----------------------------------------------------------------------

    [Fact]
    public async Task ChatActivity_FailedPayout_ExistingUser_NextMessageRetriesAndPaysOnce()
    {
        var h = new Harness();
        h.Data.SeedCurrency("alice", Platform, balance: 0, lastChatActivity: h.Now.AddMinutes(-10));

        // The payout's balance save fails (transient DB fault): nothing is
        // credited, and — critically — no cooldown stamp may be recorded for
        // a payout that never landed, or the retry below is swallowed by the
        // in-memory cooldown check and the award is lost.
        h.Data.FailSaveUserCurrencyWhen = _ => true;

        await h.Currency.AwardChatActivityAsync("alice", Platform);
        Assert.Equal(0, h.Data.BalanceOf("alice", Platform));

        // Next message retries against the DB and pays exactly once.
        await h.Currency.AwardChatActivityAsync("alice", Platform);
        Assert.Equal(5, h.Data.BalanceOf("alice", Platform));

        // And the successful retry stamps the cooldown normally.
        await h.Currency.AwardChatActivityAsync("alice", Platform);
        Assert.Equal(5, h.Data.BalanceOf("alice", Platform));
    }

    [Fact]
    public async Task ChatActivity_FailedPayout_NewUser_NextMessageRetriesAndPaysOnce()
    {
        var h = new Harness();

        // Brand-new viewer (no currency row yet): the add that would create
        // the row fails once. The next message must retry and pay once.
        h.Data.FailSaveUserCurrencyWhen = _ => true;

        await h.Currency.AwardChatActivityAsync("alice", Platform);
        Assert.Equal(0, h.Data.BalanceOf("alice", Platform));

        await h.Currency.AwardChatActivityAsync("alice", Platform);
        Assert.Equal(5, h.Data.BalanceOf("alice", Platform));

        await h.Currency.AwardChatActivityAsync("alice", Platform);
        Assert.Equal(5, h.Data.BalanceOf("alice", Platform));
    }

    [Fact]
    public async Task ChatActivity_CooldownStampSaveFails_NoDoubleCreditOnNextMessage()
    {
        var h = new Harness();
        h.Data.SeedCurrency("alice", Platform, balance: 0, lastChatActivity: h.Now.AddMinutes(-10));

        // The payout itself succeeds, but persisting the cooldown timestamp
        // afterwards fails. The award has landed, so the viewer must not be
        // paid a second time by the next message just because the persisted
        // stamp never updated.
        h.Data.FailSaveUserCurrencyWhen = row => row.LastChatActivityUpdate == h.Now;

        await h.Currency.AwardChatActivityAsync("alice", Platform);
        Assert.Equal(5, h.Data.BalanceOf("alice", Platform));

        await h.Currency.AwardChatActivityAsync("alice", Platform);
        Assert.Equal(5, h.Data.BalanceOf("alice", Platform));
    }

    [Fact]
    public async Task Watchtime_FailedPersist_StampDropped_NextMessageRetries()
    {
        var h = new Harness();
        h.Data.FailSaveUserWatchtimeWhen = _ => true;

        // A failed persist surfaces to the caller (the chat handler logs it)
        // but must drop its throttle stamp: the very next message — still
        // inside the 1-minute window — retries instead of being throttled
        // by a write that never happened.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => h.Watchtime.RecordUserActivityAsync("alice", Platform));
        Assert.False(h.Data.HasWatchtimeRow("alice", Platform));

        await h.Watchtime.RecordUserActivityAsync("alice", Platform);
        Assert.True(h.Data.HasWatchtimeRow("alice", Platform));
        Assert.Equal(2, h.Data.GetUserWatchtimeCalls);
    }

    [Fact]
    public async Task FirstChatBonus_FailedPayout_NotRemembered_NextMessageRetries()
    {
        var h = new Harness();

        // The bonus payout's balance save fails once. The decision must NOT
        // be remembered (that would forfeit the bonus forever); the next
        // message retries and pays exactly once.
        h.Data.FailSaveUserCurrencyWhen = _ => true;

        await h.Currency.AwardFirstChatBonusAsync("newbie", Platform);
        Assert.Equal(0, h.Data.BalanceOf("newbie", Platform));

        await h.Currency.AwardFirstChatBonusAsync("newbie", Platform);
        Assert.Equal(50, h.Data.BalanceOf("newbie", Platform));

        await h.Currency.AwardFirstChatBonusAsync("newbie", Platform);
        Assert.Equal(50, h.Data.BalanceOf("newbie", Platform));
    }

    [Fact]
    public async Task ProfileSwitch_Watchtime_StampsDoNotLeak_FirstMessagePersistsInNewProfile()
    {
        var h = new Harness(wireEventBusForProfileSwitch: true);
        Assert.Equal(2, h.Bus!.SubscriptionCount); // both services subscribed

        await h.Watchtime.RecordUserActivityAsync("alice", Platform);
        Assert.True(h.Data.HasWatchtimeRow("alice", Platform));

        // Same fake-clock instant: still inside alice's 1-minute throttle
        // window from the OLD profile. If the stamp leaked, her first
        // message in the new profile would return without persisting.
        await h.SwitchProfileAsync();
        Assert.False(h.Data.HasWatchtimeRow("alice", Platform));

        await h.Watchtime.RecordUserActivityAsync("alice", Platform);

        // First-message-always-persists holds in the new profile.
        Assert.True(h.Data.HasWatchtimeRow("alice", Platform));
        Assert.Equal(1, h.Data.GetUserWatchtimeCalls);
        Assert.Equal(1, h.Data.SaveUserWatchtimeCalls);

        // ...and throttling works normally within the new profile.
        await h.Watchtime.RecordUserActivityAsync("alice", Platform);
        Assert.Equal(1, h.Data.GetUserWatchtimeCalls);
    }

    [Fact]
    public async Task ProfileSwitch_ChatActivityAndFirstBonus_StampsDoNotLeak_NewProfilePays()
    {
        var h = new Harness(wireEventBusForProfileSwitch: true);

        // Old profile: alice earns chat activity (cooldown stamp set) and
        // newbie's first-chat bonus decision is made (known stamp set).
        h.Data.SeedCurrency("alice", Platform, balance: 0, lastChatActivity: h.Now.AddMinutes(-10));
        await h.Currency.AwardChatActivityAsync("alice", Platform);
        Assert.Equal(5, h.Data.BalanceOf("alice", Platform));
        await h.Currency.AwardFirstChatBonusAsync("newbie", Platform);
        Assert.Equal(50, h.Data.BalanceOf("newbie", Platform));

        // New profile, same instant: its database is empty. Neither stamp
        // may leak — alice's chat activity is due again in the new profile
        // (no persisted cooldown there) and newbie's first-chat bonus must
        // be decided fresh, not suppressed by the old profile's memory.
        await h.SwitchProfileAsync();

        await h.Currency.AwardChatActivityAsync("alice", Platform);
        Assert.Equal(5, h.Data.BalanceOf("alice", Platform));

        await h.Currency.AwardFirstChatBonusAsync("newbie", Platform);
        Assert.Equal(50, h.Data.BalanceOf("newbie", Platform));

        // Repeats inside the new profile still throttle / remember normally.
        await h.Currency.AwardChatActivityAsync("alice", Platform);
        Assert.Equal(5, h.Data.BalanceOf("alice", Platform));
        await h.Currency.AwardFirstChatBonusAsync("newbie", Platform);
        Assert.Equal(50, h.Data.BalanceOf("newbie", Platform));
    }
}
