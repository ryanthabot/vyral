using Microsoft.Extensions.Logging;
using VyralBot.Core.Services.Currency;
using VyralBot.Data;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #169: a zero-cost (legacy/imported) redemption can never be rejected.
/// <see cref="CurrencyService.AddCurrencyAsync"/> returns false for any
/// amount &lt;= 0, and <see cref="CurrencyRewardsService.RejectRedemptionAsync"/>
/// treats that false as a failed refund — logging CRITICAL and reverting the
/// claim to Pending forever, even though nothing was ever charged. The
/// compensating path (<c>RefundFailedRedeemAsync</c>) has the same shape: a
/// zero-cost redeem whose post-deduction saves fail logs a false CRITICAL
/// "manual adjustment may be needed" for a 0 refund that was never owed.
/// A Cost &lt;= 0 refund is a no-op success and must short-circuit before
/// <see cref="ICurrencyService.AddCurrencyAsync"/> is called at all; the
/// non-positive guard inside AddCurrencyAsync itself stays untouched.
/// </summary>
public class CurrencyZeroCostRedemptionTests
{
    // ---------- fakes ----------

    private sealed class ZeroCostDataService : Wave2TestDataService, IDataService
    {
        public Dictionary<string, CurrencyReward> Rewards { get; } = new();
        public Dictionary<string, CurrencyRedemption> Stored { get; } = new();
        public bool ThrowOnSaveRedemption { get; set; }

        private static CurrencyRedemption Clone(CurrencyRedemption r) => new()
        {
            Id = r.Id, RewardId = r.RewardId, RewardName = r.RewardName,
            Username = r.Username, Platform = r.Platform, Cost = r.Cost,
            UserInput = r.UserInput, Status = r.Status, RedeemedAt = r.RedeemedAt,
            ProcessedAt = r.ProcessedAt, ProcessedBy = r.ProcessedBy,
            Notes = r.Notes, CreatedAt = r.CreatedAt,
        };

        public CurrencyRedemption? StoredRow(string id)
            => Stored.TryGetValue(id, out var r) ? Clone(r) : null;

        public new Task<CurrencyReward?> GetCurrencyRewardAsync(string id)
            => Task.FromResult(Rewards.TryGetValue(id, out var r) ? r : null);

        public new Task<IEnumerable<CurrencyRedemption>> GetCurrencyRedemptionsAsync(string? status = null, string? username = null)
            => Task.FromResult<IEnumerable<CurrencyRedemption>>(Stored.Values
                .Where(r => status == null || r.Status == status)
                .Where(r => username == null || r.Username.Equals(username, StringComparison.OrdinalIgnoreCase))
                .Select(Clone).ToList());

        public new Task<CurrencyRedemption?> GetCurrencyRedemptionAsync(string id)
            => Task.FromResult(StoredRow(id));

        public new Task SaveCurrencyRedemptionAsync(CurrencyRedemption redemption)
        {
            if (ThrowOnSaveRedemption)
                throw new InvalidOperationException("simulated redemption save failure");
            Stored[redemption.Id] = Clone(redemption);
            return Task.CompletedTask;
        }

        public new Task DeleteCurrencyRedemptionAsync(string id)
        {
            Stored.Remove(id);
            return Task.CompletedTask;
        }

        public new Task SaveCurrencyRewardAsync(CurrencyReward reward)
        {
            Rewards[reward.Id] = reward;
            return Task.CompletedTask;
        }
    }

    private sealed class FaithfulGuardCurrencyService : ICurrencyService
    {
        public Dictionary<string, int> Balances { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Every AddCurrencyAsync attempt, successful or not.</summary>
        public List<(string Username, string Platform, int Amount, string TransactionType)> AddAttempts { get; } = new();
        public List<(string Username, string Platform, int Amount, string TransactionType)> SuccessfulAdds { get; } = new();

        private static string Key(string u, string p) => $"{u}|{p}";
        private int GetSync(string u, string p) => Balances.TryGetValue(Key(u, p), out var b) ? b : 0;

        public Task<int> GetBalanceAsync(string username, string platform) => Task.FromResult(GetSync(username, platform));

        public Task<bool> AddCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Earn")
        {
            AddAttempts.Add((username, platform, amount, transactionType));
            // Mirror production CurrencyService.cs:511-515 exactly — this
            // guard is load-bearing for other callers and must NOT change.
            if (amount <= 0)
                return Task.FromResult(false);
            SuccessfulAdds.Add((username, platform, amount, transactionType));
            Balances[Key(username, platform)] = GetSync(username, platform) + amount;
            return Task.FromResult(true);
        }

        public Task<bool> RemoveCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Spend")
        {
            // Deducting 0 is a no-op success here (balance check passes), so a
            // zero-cost redeem reaches its post-deduction saves — the state
            // the compensating RefundFailedRedeemAsync path exists for.
            if (GetSync(username, platform) < amount) return Task.FromResult(false);
            Balances[Key(username, platform)] = GetSync(username, platform) - amount;
            return Task.FromResult(true);
        }

        public Task<CurrencySetting?> GetSettingsAsync() => Task.FromResult<CurrencySetting?>(null);
        public Task SaveSettingsAsync(CurrencySetting settings) => Task.CompletedTask;
        public Task<IEnumerable<UserCurrency>> GetAllBalancesAsync(string username) => throw new NotImplementedException();
        public Task<bool> TransferCurrencyAsync(string fromUsername, string fromPlatform, string toUsername, string toPlatform, int amount) => throw new NotImplementedException();
        public Task<IEnumerable<UserCurrency>> GetLeaderboardAsync(int limit = 10, string? platform = null) => throw new NotImplementedException();
        public Task<IEnumerable<CurrencyTransaction>> GetTransactionHistoryAsync(string username, string? platform = null, int limit = 50) => throw new NotImplementedException();
        public Task AwardChatActivityAsync(string username, string platform, string? channelId = null) => throw new NotImplementedException();
        public Task AwardWatchTimeAsync(string username, string platform) => throw new NotImplementedException();
        public Task AwardEventBonusAsync(string username, string platform, string eventType, int multiplier = 1) => throw new NotImplementedException();
        public Task<(bool Success, int Amount, int Streak, string Message)> ClaimDailyBonusAsync(string username, string platform) => throw new NotImplementedException();
        public Task AwardFirstChatBonusAsync(string username, string platform) => throw new NotImplementedException();
        public Task<double> GetEffectiveMultiplierAsync(string username, string platform, bool isSubscriber = false, bool isVip = false, bool isModerator = false) => throw new NotImplementedException();
        public Task<int> GiveCurrencyToAllAsync(string platform, int amount, string reason) => throw new NotImplementedException();
        public Task<EconomyStats> GetEconomyStatsAsync() => throw new NotImplementedException();
        public Task ConsolidateViewerBalancesAsync(string viewerId) => throw new NotImplementedException();
        public Task<IReadOnlyList<(string Platform, long Earned, long Spent)>> GetPerPlatformEarningsAsync(string viewerId) => throw new NotImplementedException();
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private static (CurrencyRewardsService Service, ZeroCostDataService Data, FaithfulGuardCurrencyService Currency, CurrencyReward Reward, CapturingLogger<CurrencyRewardsService> Logger)
        CreateFixture(int cost)
    {
        var data = new ZeroCostDataService();
        var reward = new CurrencyReward
        {
            Id = Guid.NewGuid().ToString(), Name = "Free Hydrate", Cost = cost,
            IsEnabled = true, RequiresApproval = true,
        };
        data.Rewards[reward.Id] = reward;
        var currency = new FaithfulGuardCurrencyService();
        currency.Balances["alice|Twitch"] = 500;
        var logger = new CapturingLogger<CurrencyRewardsService>();
        var service = new CurrencyRewardsService(logger, data, currency);
        return (service, data, currency, reward, logger);
    }

    private static void AssertNoCritical(CapturingLogger<CurrencyRewardsService> logger)
        => Assert.DoesNotContain(logger.Entries,
            e => e.Level == LogLevel.Critical || e.Message.Contains("CRITICAL"));

    // ===== sanity anchor: positive-cost reject still refunds (fake is faithful) =====

    [Fact]
    public async Task Reject_PositiveCostRedemption_StillRefundsAndSucceeds()
    {
        var (service, data, currency, reward, logger) = CreateFixture(cost: 100);
        var row = new CurrencyRedemption
        {
            RewardId = reward.Id, RewardName = reward.Name, Username = "alice",
            Platform = "Twitch", Cost = 100, Status = "Pending", RedeemedAt = DateTime.UtcNow,
        };
        data.Stored[row.Id] = row;
        currency.Balances["alice|Twitch"] = 400;

        Assert.True(await service.RejectRedemptionAsync(row.Id, "mod1"));
        Assert.Equal("Rejected", data.StoredRow(row.Id)!.Status);
        Assert.Equal(500, currency.Balances["alice|Twitch"]);
        Assert.Single(currency.SuccessfulAdds, a => a.TransactionType == "Refund" && a.Amount == 100);
        AssertNoCritical(logger);
    }

    // ===== issue #169, path 1: RejectRedemptionAsync =====

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task Reject_NonPositiveCostRedemption_SucceedsWithoutRefundAttemptOrCritical(int cost)
    {
        var (service, data, currency, reward, logger) = CreateFixture(cost);
        // Legacy/imported zero-cost row: nothing was ever charged, so the
        // balance is untouched at 500.
        var row = new CurrencyRedemption
        {
            RewardId = reward.Id, RewardName = reward.Name, Username = "alice",
            Platform = "Twitch", Cost = cost, Status = "Pending", RedeemedAt = DateTime.UtcNow,
        };
        data.Stored[row.Id] = row;

        Assert.True(await service.RejectRedemptionAsync(row.Id, "mod1"),
            "zero/non-positive-cost rejection must succeed — nothing is owed");
        Assert.Equal("Rejected", data.StoredRow(row.Id)!.Status);
        Assert.Equal(500, currency.Balances["alice|Twitch"]); // unchanged: nothing deducted, nothing minted
        Assert.Empty(currency.AddAttempts);                  // short-circuit: AddCurrencyAsync never called with Cost <= 0
        Assert.Empty(currency.SuccessfulAdds);
        AssertNoCritical(logger);
    }

    // ===== issue #169, path 2: RefundFailedRedeemAsync (compensating refund) =====

    [Fact]
    public async Task Redeem_ZeroCost_WhenPostDeductionSaveFails_CleansUpSilentlyWithoutCritical()
    {
        var (service, data, currency, reward, logger) = CreateFixture(cost: 0);
        reward.RequiresApproval = false;
        data.ThrowOnSaveRedemption = true; // post-deduction save fails

        Assert.Null(await service.RedeemRewardAsync(reward.Id, "alice", "Twitch"));
        Assert.Equal(500, currency.Balances["alice|Twitch"]); // nothing deducted, nothing owed
        Assert.Empty(data.Stored);                            // partially-saved row cleaned up
        Assert.Empty(currency.AddAttempts);                   // no 0-amount refund attempt
        AssertNoCritical(logger);                             // no false "manual adjustment may be needed"
    }
}
