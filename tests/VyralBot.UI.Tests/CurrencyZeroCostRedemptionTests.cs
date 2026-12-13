using Microsoft.Extensions.Logging;
using VyralBot.Core.Services.Currency;
using VyralBot.Core.Services.EventBus;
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
///
/// Issue #253 is the charge-side twin: <c>RedeemRewardAsync</c> called
/// <see cref="ICurrencyService.RemoveCurrencyAsync"/> unconditionally, and
/// production rejects amount &lt;= 0 there too — so a Cost == 0 reward passed
/// CanRedeemAsync and then silently failed to redeem. Both directions of
/// the fake below mirror the production guards exactly, and the charge
/// must short-circuit the same way (Cost == 0 proceeds as a no-op charge;
/// Cost &lt; 0 is rejected explicitly) instead of calling Remove at all.
///
/// Issue #312 is the CanRedeem-side twin of the negative-cost half:
/// <c>CanRedeemAsync</c> had no Cost &lt; 0 guard, so a corrupt negative-cost
/// row passed the balance check (balance &lt; Cost is always false) and
/// returned true, while <c>RedeemRewardAsync</c> rejected it — chat only
/// ever showed the generic redeem failure. CanRedeemAsync now returns
/// false with an explicit negative-cost reason; Cost == 0 still returns
/// true (#253 production behaviour).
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
        /// <summary>Every RemoveCurrencyAsync attempt, successful or not.</summary>
        public List<(string Username, string Platform, int Amount, string TransactionType)> RemoveAttempts { get; } = new();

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
            RemoveAttempts.Add((username, platform, amount, transactionType));
            // Mirror production CurrencyService.cs:610-614 exactly, same as
            // AddCurrencyAsync above. The earlier version of this fake
            // treated deducting 0 as success — the opposite of production —
            // which hid issue #253: in production a Cost==0 redeem reached
            // this guard, got false, and silently returned null.
            if (amount <= 0)
                return Task.FromResult(false);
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

    private sealed class CapturingEventBus : IEventBus
    {
        public List<CurrencyRewardRedeemedEvent> RedeemedEvents { get; } = new();

        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default) where TEvent : IEvent
        {
            if (@event is CurrencyRewardRedeemedEvent redeemed)
                RedeemedEvents.Add(redeemed);
            return Task.CompletedTask;
        }

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default) where TEvent : IEvent
            => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }
        public int SubscriptionCount => 0;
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
        CreateFixture(int cost, CapturingEventBus? eventBus = null)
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
        var service = new CurrencyRewardsService(logger, data, currency, eventBus);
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
        Assert.Empty(currency.RemoveAttempts);                // charge short-circuited: Remove never called with 0
        AssertNoCritical(logger);                             // no false "manual adjustment may be needed"
    }

    // ===== issue #253: the charge step (RedeemRewardAsync) =====

    [Theory]
    [InlineData(false, "Approved", true)]   // auto-approved: row saves AND publishes
    [InlineData(true, "Pending", false)]    // approval-gated: row saves Pending, publishes only on approve
    public async Task Redeem_ZeroCost_SucceedsWithoutCharge(bool requiresApproval, string expectedStatus, bool expectPublish)
    {
        var eventBus = new CapturingEventBus();
        var (service, data, currency, reward, logger) = CreateFixture(cost: 0, eventBus);
        reward.RequiresApproval = requiresApproval;

        // The preconditions of the production bug: CanRedeemAsync passes at
        // Cost 0 (balance < Cost is false), so the charge step is the only
        // gate that can fail — and production RemoveCurrencyAsync(0) is false.
        var (canRedeem, _) = await service.CanRedeemAsync(reward.Id, "alice", "Twitch");
        Assert.True(canRedeem);

        var redemptionId = await service.RedeemRewardAsync(reward.Id, "alice", "Twitch");

        Assert.False(string.IsNullOrEmpty(redemptionId),
            "zero-cost redeem must succeed (charge is a no-op), not silently return null");
        var row = data.StoredRow(redemptionId!);
        Assert.NotNull(row);
        Assert.Equal(expectedStatus, row!.Status);
        Assert.Equal(0, row.Cost);
        Assert.Equal(1, reward.CurrentRedemptions);
        Assert.Equal(1, data.Rewards[reward.Id].CurrentRedemptions);
        Assert.Equal(500, currency.Balances["alice|Twitch"]); // nothing charged, nothing minted
        Assert.Empty(currency.RemoveAttempts);                // short-circuit: RemoveCurrencyAsync never called with 0
        Assert.Empty(currency.AddAttempts);
        if (expectPublish)
        {
            var published = Assert.Single(eventBus.RedeemedEvents);
            Assert.Equal(redemptionId, published.RedemptionId);
            Assert.Equal(reward.Id, published.RewardId);
            Assert.Equal(0, published.Cost);
            Assert.Equal("alice", published.Username);
        }
        else
        {
            Assert.Empty(eventBus.RedeemedEvents);
        }
        AssertNoCritical(logger);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(-5)]
    public async Task Redeem_NegativeCost_RejectedExplicitlyBeforeAnyChargeOrSave(int cost)
    {
        var eventBus = new CapturingEventBus();
        var (service, data, currency, reward, logger) = CreateFixture(cost, eventBus);

        Assert.Null(await service.RedeemRewardAsync(reward.Id, "alice", "Twitch"));

        Assert.Empty(data.Stored);                            // no redemption row
        Assert.Equal(0, reward.CurrentRedemptions);
        Assert.Equal(500, currency.Balances["alice|Twitch"]); // balance untouched
        Assert.Empty(currency.RemoveAttempts);                // rejected before the charge, not by its guard
        Assert.Empty(currency.AddAttempts);
        Assert.Empty(eventBus.RedeemedEvents);
        Assert.Contains(logger.Entries,
            e => e.Level == LogLevel.Warning && e.Message.Contains("negative cost"));
        AssertNoCritical(logger);
    }

    // ===== issue #312: CanRedeemAsync must agree with RedeemRewardAsync =====
    // RedeemRewardAsync rejects Cost < 0 explicitly (#253, lines 274-280),
    // but CanRedeemAsync had no such guard: balance (500) < Cost (-5) is
    // false, so it returned true and chat (!redeem via
    // CurrencyCommandService) only ever surfaced the generic
    // "Failed to redeem reward." after Redeem rejected it. Zero cost must
    // stay redeemable (#253 production behaviour).

    [Theory]
    [InlineData(-1)]
    [InlineData(-5)]
    [InlineData(-100)]
    public async Task CanRedeem_NegativeCost_ReturnsFalseWithExplicitReason(int cost)
    {
        var eventBus = new CapturingEventBus();
        var (service, data, currency, reward, _) = CreateFixture(cost, eventBus);

        var (canRedeem, reason) = await service.CanRedeemAsync(reward.Id, "alice", "Twitch");

        Assert.False(canRedeem,
            $"negative-cost reward (Cost={cost}) must not be redeemable — RedeemRewardAsync rejects it explicitly");
        Assert.False(string.IsNullOrWhiteSpace(reason), "rejection must carry an explicit reason");
        Assert.Contains("negative", reason!, StringComparison.OrdinalIgnoreCase);
        // CanRedeem is read-only: no charge/save/publish side effects.
        Assert.Empty(currency.RemoveAttempts);
        Assert.Empty(currency.AddAttempts);
        Assert.Empty(data.Stored);
        Assert.Empty(eventBus.RedeemedEvents);
    }

    [Fact]
    public async Task CanRedeem_NegativeCost_ReturnsFalse_EvenWithZeroBalance()
    {
        var (service, _, currency, reward, _) = CreateFixture(cost: -5);
        currency.Balances["alice|Twitch"] = 0;

        var (canRedeem, reason) = await service.CanRedeemAsync(reward.Id, "alice", "Twitch");

        Assert.False(canRedeem);
        Assert.Contains("negative", reason!, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(0)]
    public async Task CanRedeem_ZeroCost_ReturnsTrue(int balance)
    {
        // #253 production behaviour: Cost == 0 passes CanRedeemAsync (the
        // charge step is a no-op success) at any balance, including zero.
        var (service, _, currency, reward, _) = CreateFixture(cost: 0);
        currency.Balances["alice|Twitch"] = balance;

        var (canRedeem, reason) = await service.CanRedeemAsync(reward.Id, "alice", "Twitch");

        Assert.True(canRedeem, $"zero-cost reward must stay redeemable (reason: {reason})");
        Assert.Null(reason);
    }

    [Fact]
    public async Task Redeem_PositiveCost_StillChargesExactlyOnce()
    {
        var eventBus = new CapturingEventBus();
        var (service, data, currency, reward, logger) = CreateFixture(cost: 100, eventBus);
        reward.RequiresApproval = false;

        var redemptionId = await service.RedeemRewardAsync(reward.Id, "alice", "Twitch");

        Assert.False(string.IsNullOrEmpty(redemptionId));
        Assert.Equal(100, data.StoredRow(redemptionId!)!.Cost);
        Assert.Equal(400, currency.Balances["alice|Twitch"]);
        Assert.Single(currency.RemoveAttempts,
            a => a.Amount == 100 && a.TransactionType == "Spend");
        Assert.Single(eventBus.RedeemedEvents);
        AssertNoCritical(logger);
    }
}
