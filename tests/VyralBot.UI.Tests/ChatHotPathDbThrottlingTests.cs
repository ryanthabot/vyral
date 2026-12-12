using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services;
using VyralBot.Core.Services.Currency;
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
        public Harness()
        {
            var proxy = DispatchProxy.Create<IDataService, CountingDataHandler>();
            Data = (CountingDataHandler)(object)proxy;
            Currency = new CurrencyService(
                NullLogger<CurrencyService>.Instance,
                proxy,
                new StubBoostService(),
                new StubLoyaltyTierService(),
                utcNow: () => Now);
            Watchtime = new WatchtimeService(
                proxy,
                NullLogger<WatchtimeService>.Instance,
                utcNow: () => Now);
        }

        public CountingDataHandler Data { get; }
        public CurrencyService Currency { get; }
        public WatchtimeService Watchtime { get; }

        /// <summary>Fake clock fed to both services; starts at real "now".</summary>
        public DateTime Now { get; private set; } = DateTime.UtcNow;

        public void Advance(TimeSpan by) => Now = Now.Add(by);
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
}
