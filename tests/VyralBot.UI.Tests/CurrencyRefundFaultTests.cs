using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Currency;
using VyralBot.Core.Services.EventBus;
using VyralBot.Data;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #92 fault-injection tests: <see cref="CurrencyRewardsService"/>
/// reject/refund paths must respect the boolean returned by
/// <see cref="ICurrencyService.AddCurrencyAsync"/> (which reports failure by
/// <c>false</c> and never throws), must not claim a refund that did not land,
/// must not refund when the status save fails, and must serialize concurrent
/// Approve/Reject so exactly one outcome wins (at most one refund / publish).
/// </summary>
public class CurrencyRefundFaultTests
{
    // ---------- fakes ----------

    private sealed class FaultDataService : Wave2TestDataService, IDataService
    {
        public Dictionary<string, CurrencyReward> Rewards { get; } = new();
        public Dictionary<string, CurrencyRedemption> Stored { get; } = new();
        public bool ThrowOnSaveRedemption { get; set; }

        /// <summary>When true, the first two redemption reads rendezvous so
        /// both racing callers observe the same pre-race snapshot (the way two
        /// separate DB materializations would). Later reads proceed at once.</summary>
        public bool RendezvousReads { get; set; }
        private int _readCount;
        private readonly TaskCompletionSource _secondRead = new(TaskCreationOptions.RunContinuationsAsynchronously);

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

        public new async Task<CurrencyRedemption?> GetCurrencyRedemptionAsync(string id)
        {
            var snapshot = Stored.TryGetValue(id, out var r) ? Clone(r) : null;
            if (RendezvousReads && Interlocked.Increment(ref _readCount) <= 2)
            {
                if (_readCount == 2) _secondRead.TrySetResult();
                else
                {
                    try { await _secondRead.Task.WaitAsync(TimeSpan.FromMilliseconds(750)); }
                    catch (TimeoutException) { /* serialized caller: partner never arrives */ }
                }
                // Re-read after rendezvous so a caller arriving late (after the
                // winner saved) sees the winner's status; racing callers that
                // rendezvoused both keep the pre-race snapshot captured above.
                if (_readCount > 2 || _secondRead.Task.IsCompleted && Volatile.Read(ref _readCount) > 2)
                    snapshot = Stored.TryGetValue(id, out var cur) ? Clone(cur) : null;
            }
            return snapshot;
        }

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

    private sealed class FaultCurrencyService : ICurrencyService
    {
        public Dictionary<string, int> Balances { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>When true, AddCurrencyAsync reports failure by false (never throws).</summary>
        public bool FailAdds { get; set; }
        public List<(string Username, string Platform, int Amount, string TransactionType)> SuccessfulAdds { get; } = new();
        public List<(string Username, string Platform, int Amount, string TransactionType)> Removes { get; } = new();

        private static string Key(string u, string p) => $"{u}|{p}";
        private int GetSync(string u, string p) => Balances.TryGetValue(Key(u, p), out var b) ? b : 0;

        public Task<int> GetBalanceAsync(string username, string platform) => Task.FromResult(GetSync(username, platform));

        public Task<bool> AddCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Earn")
        {
            // #274: production amount<=0 guard first (false, no credit/record).
            if (amount <= 0) return Task.FromResult(false);
            if (FailAdds) return Task.FromResult(false); // transient DB fault: no credit, no throw
            SuccessfulAdds.Add((username, platform, amount, transactionType));
            Balances[Key(username, platform)] = GetSync(username, platform) + amount;
            return Task.FromResult(true);
        }

        public Task<bool> RemoveCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Spend")
        {
            if (amount <= 0) return Task.FromResult(false); // #274: production guard
            if (GetSync(username, platform) < amount) return Task.FromResult(false);
            Removes.Add((username, platform, amount, transactionType));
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

    private sealed class CapturingEventBus : IEventBus
    {
        public List<IEvent> Published { get; } = new();
        public List<T> Of<T>() where T : class, IEvent => Published.OfType<T>().ToList();
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default) where TEvent : IEvent
        { Published.Add(@event); return Task.CompletedTask; }
        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default) where TEvent : IEvent
            => Task.FromResult(Guid.NewGuid());
        public void Unsubscribe(Guid subscriptionId) { }
        public int SubscriptionCount => 0;
    }

    private static (CurrencyRewardsService Service, FaultDataService Data, FaultCurrencyService Currency, CurrencyReward Reward, CapturingEventBus Bus, CapturingLogger<CurrencyRewardsService> Logger)
        CreateFixture()
    {
        var data = new FaultDataService();
        var reward = new CurrencyReward
        {
            Id = Guid.NewGuid().ToString(), Name = "Hydrate", Cost = 100,
            IsEnabled = true, RequiresApproval = true,
        };
        data.Rewards[reward.Id] = reward;
        var currency = new FaultCurrencyService();
        currency.Balances["alice|Twitch"] = 500;
        var bus = new CapturingEventBus();
        var logger = new CapturingLogger<CurrencyRewardsService>();
        var service = new CurrencyRewardsService(logger, data, currency, bus);
        return (service, data, currency, reward, bus, logger);
    }

    private static CurrencyRedemption SeedPending(FaultDataService data, CurrencyReward reward, FaultCurrencyService currency)
    {
        var row = new CurrencyRedemption
        {
            RewardId = reward.Id, RewardName = reward.Name, Username = "alice",
            Platform = "Twitch", Cost = 100, Status = "Pending", RedeemedAt = DateTime.UtcNow,
        };
        data.Stored[row.Id] = row;
        currency.Balances["alice|Twitch"] = 400; // as if the redeem had charged
        return row;
    }

    // ===== refund returns false: never claim refunded, stay retryable =====

    [Fact]
    public async Task Reject_WhenRefundReturnsFalse_StaysPendingAndRetryable()
    {
        var (service, data, currency, reward, _, _) = CreateFixture();
        var row = SeedPending(data, reward, currency);
        currency.FailAdds = true;

        Assert.False(await service.RejectRedemptionAsync(row.Id, "mod1"));
        Assert.Equal("Pending", data.StoredRow(row.Id)!.Status); // not saved as refunded
        Assert.Equal(400, currency.Balances["alice|Twitch"]);     // nothing credited

        currency.FailAdds = false; // transient fault clears
        Assert.True(await service.RejectRedemptionAsync(row.Id, "mod1"));
        Assert.Equal("Rejected", data.StoredRow(row.Id)!.Status);
        Assert.Equal(500, currency.Balances["alice|Twitch"]);
        Assert.Single(currency.SuccessfulAdds.Where(a => a.TransactionType == "Refund"));
    }

    // ===== status save throws: no refund may have landed (retry must not mint) =====

    [Fact]
    public async Task Reject_WhenStatusSaveThrows_RefundDoesNotLandAndRetryRefundsOnce()
    {
        var (service, data, currency, reward, _, _) = CreateFixture();
        var row = SeedPending(data, reward, currency);
        data.ThrowOnSaveRedemption = true;

        Assert.False(await service.RejectRedemptionAsync(row.Id, "mod1"));
        Assert.Equal(400, currency.Balances["alice|Twitch"]); // refund-first would have minted on retry
        Assert.Empty(currency.SuccessfulAdds);
        Assert.Equal("Pending", data.StoredRow(row.Id)!.Status);

        data.ThrowOnSaveRedemption = false;
        Assert.True(await service.RejectRedemptionAsync(row.Id, "mod1"));
        Assert.Equal(500, currency.Balances["alice|Twitch"]);
        Assert.Single(currency.SuccessfulAdds.Where(a => a.TransactionType == "Refund"));
    }

    [Fact]
    public async Task Approve_WhenStatusSaveThrows_ReturnsFalseAndPublishesNothing()
    {
        var (service, data, currency, reward, bus, _) = CreateFixture();
        var row = SeedPending(data, reward, currency);
        data.ThrowOnSaveRedemption = true;

        Assert.False(await service.ApproveRedemptionAsync(row.Id, "mod1"));
        Assert.Empty(bus.Of<CurrencyRewardRedeemedEvent>());
        Assert.Equal("Pending", data.StoredRow(row.Id)!.Status);
        Assert.Equal(400, currency.Balances["alice|Twitch"]);

        data.ThrowOnSaveRedemption = false;
        Assert.True(await service.ApproveRedemptionAsync(row.Id, "mod1"));
        Assert.Single(bus.Of<CurrencyRewardRedeemedEvent>());
    }

    // ===== failed-redeem compensating refund returns false: CRITICAL, never "Refunded" =====

    [Fact]
    public async Task Redeem_WhenSaveFailsAndRefundReturnsFalse_LogsCriticalAndNeverClaimsRefunded()
    {
        var (service, data, currency, reward, _, logger) = CreateFixture();
        reward.RequiresApproval = false;
        data.ThrowOnSaveRedemption = true;
        currency.FailAdds = true;

        Assert.Null(await service.RedeemRewardAsync(reward.Id, "alice", "Twitch"));
        Assert.Equal(400, currency.Balances["alice|Twitch"]); // charged, refund did NOT land
        Assert.Empty(data.Stored);

        Assert.Contains(logger.Entries, e =>
            (e.Level == LogLevel.Critical || e.Message.Contains("CRITICAL")) && e.Message.Contains("refund"));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("Refunded 100"));
    }

    // ===== concurrent outcomes: exactly one wins =====

    [Fact]
    public async Task ConcurrentApproveAndReject_ExactlyOneOutcomeWins()
    {
        var (service, data, currency, reward, bus, _) = CreateFixture();
        var row = SeedPending(data, reward, currency);
        data.RendezvousReads = true;

        var results = await Task.WhenAll(
            service.ApproveRedemptionAsync(row.Id, "mod1"),
            service.RejectRedemptionAsync(row.Id, "mod2"));

        Assert.Single(results, r => r);
        var refunds = currency.SuccessfulAdds.Count(a => a.TransactionType == "Refund");
        var publishes = bus.Of<CurrencyRewardRedeemedEvent>().Count;
        Assert.True(refunds <= 1 && publishes <= 1, $"refunds={refunds} publishes={publishes}");
        Assert.False(refunds == 1 && publishes == 1, "refund AND publish both happened");

        var stored = data.StoredRow(row.Id)!;
        if (results[1]) // reject won
        {
            Assert.Equal("Rejected", stored.Status);
            Assert.Equal(1, refunds); Assert.Equal(0, publishes);
            Assert.Equal(500, currency.Balances["alice|Twitch"]);
        }
        else
        {
            Assert.Equal("Approved", stored.Status);
            Assert.Equal(0, refunds); Assert.Equal(1, publishes);
            Assert.Equal(400, currency.Balances["alice|Twitch"]);
        }
    }

    [Fact]
    public async Task ConcurrentRejectReject_RefundsAtMostOnce()
    {
        var (service, data, currency, reward, _, _) = CreateFixture();
        var row = SeedPending(data, reward, currency);
        data.RendezvousReads = true;

        var results = await Task.WhenAll(
            service.RejectRedemptionAsync(row.Id, "mod1"),
            service.RejectRedemptionAsync(row.Id, "mod2"));

        Assert.Single(results, r => r);
        Assert.Single(currency.SuccessfulAdds.Where(a => a.TransactionType == "Refund"));
        Assert.Equal(500, currency.Balances["alice|Twitch"]);
        Assert.Equal("Rejected", data.StoredRow(row.Id)!.Status);
    }

    // ===== daily bonus (issue #92, same pattern in CurrencyService) =====
    // ClaimDailyBonusAsync originally saved the streak (LastDailyClaimDate =
    // today) BEFORE paying and ignored AddCurrencyUngatedAsync's bool: a
    // payout failure left the viewer with no bonus and no retry today, while
    // success was reported. Fixed ordering is claim-first (save throws =>
    // nothing paid), payout bool checked, claim reverted on payout failure.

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

    [Fact]
    public async Task ClaimDailyBonus_WhenPayoutFails_DoesNotConsumeTheDailyClaim()
    {
        var proxy = DispatchProxy.Create<IDataService, CurrencyPersistedBalanceTransactionFailureTests.FakeDataServiceHandler>();
        var data = (CurrencyPersistedBalanceTransactionFailureTests.FakeDataServiceHandler)(object)proxy;
        data.Settings = new CurrencySetting { DailyBonusEnabled = true, DailyBonusAmount = 100, StreakBonusEnabled = false, CurrencyName = "Points" };
        data.Seed("dailyvictim", "Twitch", balance: 0);
        data.FailBalanceSaves = true; // payout's balance commit fails -> Add reports false

        var service = new CurrencyService(
            NullLogger<CurrencyService>.Instance, proxy,
            new StubBoostService(), new StubLoyaltyTierService());

        var failed = await service.ClaimDailyBonusAsync("dailyvictim", "Twitch");
        Assert.False(failed.Success);
        // Claim-first ordering: the claim save landed, the payout failed, and
        // the revert save restored the previous fields — today's claim is NOT
        // consumed in the stored row.
        Assert.Equal(2, data.StreakSaveCalls); // claim save + revert save
        Assert.NotEqual(DateTime.UtcNow.Date, data.StreakOf("dailyvictim", "Twitch")?.LastDailyClaimDate?.Date);
        Assert.Equal(0, data.BalanceOf("dailyvictim", "Twitch"));

        data.FailBalanceSaves = false; // transient fault clears: same-day retry must work
        var ok = await service.ClaimDailyBonusAsync("dailyvictim", "Twitch");
        Assert.True(ok.Success);
        Assert.Equal(100, ok.Amount);
        Assert.Equal(100, data.BalanceOf("dailyvictim", "Twitch"));
        Assert.Equal(DateTime.UtcNow.Date, data.StreakOf("dailyvictim", "Twitch")!.LastDailyClaimDate!.Value.Date);
    }

    private static (CurrencyService Service, CurrencyPersistedBalanceTransactionFailureTests.FakeDataServiceHandler Data)
        CreateDailyFixture()
    {
        var proxy = DispatchProxy.Create<IDataService, CurrencyPersistedBalanceTransactionFailureTests.FakeDataServiceHandler>();
        var data = (CurrencyPersistedBalanceTransactionFailureTests.FakeDataServiceHandler)(object)proxy;
        data.Settings = new CurrencySetting { DailyBonusEnabled = true, DailyBonusAmount = 100, StreakBonusEnabled = false, CurrencyName = "Points" };
        data.Seed("dailyvictim", "Twitch", balance: 0);
        var service = new CurrencyService(
            NullLogger<CurrencyService>.Instance, proxy,
            new StubBoostService(), new StubLoyaltyTierService());
        return (service, data);
    }

    [Fact]
    public async Task ClaimDailyBonus_WhenStreakSaveThrows_PaysNothingAndRetryPaysExactlyOnce()
    {
        var (service, data) = CreateDailyFixture();
        data.FailStreakSaves = true; // the claim save itself fails

        var failed = await service.ClaimDailyBonusAsync("dailyvictim", "Twitch");
        Assert.False(failed.Success);
        Assert.Equal(0, data.BalanceOf("dailyvictim", "Twitch")); // nothing paid
        Assert.Null(data.StreakOf("dailyvictim", "Twitch"));      // claim never persisted

        data.FailStreakSaves = false; // transient fault clears
        var ok = await service.ClaimDailyBonusAsync("dailyvictim", "Twitch");
        Assert.True(ok.Success);
        Assert.Equal(100, data.BalanceOf("dailyvictim", "Twitch")); // exactly once

        var again = await service.ClaimDailyBonusAsync("dailyvictim", "Twitch");
        Assert.False(again.Success); // already claimed today
        Assert.Equal(100, data.BalanceOf("dailyvictim", "Twitch")); // still exactly once — no mint
    }

    [Fact]
    public async Task ClaimDailyBonus_WhenPayoutFailsAndRevertSaveThrows_ClaimConsumedNoMint()
    {
        var (service, data) = CreateDailyFixture();
        data.FailBalanceSaves = true;  // payout fails
        data.FailStreakSaveOnCall = 2; // claim save (#1) lands, revert save (#2) throws

        var failed = await service.ClaimDailyBonusAsync("dailyvictim", "Twitch");
        Assert.False(failed.Success);
        Assert.Equal(0, data.BalanceOf("dailyvictim", "Twitch")); // no payout landed
        // The revert failed, so the claim stays consumed — CRITICAL-logged in
        // production; crucially there is no paid-but-unclaimed state to mint from.
        Assert.Equal(DateTime.UtcNow.Date, data.StreakOf("dailyvictim", "Twitch")!.LastDailyClaimDate!.Value.Date);

        data.FailBalanceSaves = false;
        var retry = await service.ClaimDailyBonusAsync("dailyvictim", "Twitch");
        Assert.False(retry.Success); // already claimed today
        Assert.Equal(0, data.BalanceOf("dailyvictim", "Twitch")); // no mint on retry
    }
}
