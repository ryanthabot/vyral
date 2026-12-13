using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Currency;
using VyralBot.Data;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #162 regression tests (held follow-ups from PR #149 review):
/// 1. Bank withdraw must check the wallet-credit bool: when
///    <see cref="ICurrencyService.AddCurrencyAsync"/> reports false (or
///    throws) the bank deduction is reverted, a CRITICAL is logged, no
///    success is ever reported, and the withdrawal cooldown is NOT consumed.
/// 2. PlaceBid must be atomic/idempotent across the auction-save fault
///    window (claim-first like Cancel): a failed save after the outbid
///    would have been refunded must leave balances and the stored auction
///    untouched so a retry lands exactly once — never a double refund or a
///    lost/double-charged bid.
/// 3. Refcount-gate pin hygiene: Acquire/Release balance (RefCount back to
///    0, semaphore free) on fault exits, and the bank gate's eviction CAS
///    under contention (one pinned holder for all concurrent issuers, and
///    evictable again once every pin is dropped).
/// </summary>
/// <remarks>
/// Runs in <see cref="CurrencyGateCollectionDefinition"/> (#290): these
/// tests assert/mutate the process-wide static bank and account gate
/// maps (balanced-pin assertions, plus the eviction test that seeds a
/// map past 10k entries and resets the sweep clock), so no parallel
/// collection may pin the same gate or sweep the map mid-assertion.
/// The bank viewer is also class-unique here ("saver162" — the numbered
/// saver2/3/4 below were already unique to this class), not the shared
/// "saver" Issue196/Issue213 used.
/// </remarks>
[Collection(CurrencyGateCollectionDefinition.Name)]
public class Issue162BankWithdrawPlaceBidAndGatePinTests
{
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    // ==================================================================
    // 1. Bank withdraw: unchecked wallet credit
    // ==================================================================

    private enum CreditMode { Normal, ReturnFalse, Throw }

    private sealed class FaultingBankCurrency : Wave2TestCurrencyService
    {
        public FaultingBankCurrency(Wave2TestDataService data) : base(data) { }

        public CreditMode Mode { get; set; } = CreditMode.Normal;

        public override Task<bool> AddCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Earn")
        {
            // #274: production rejects amount<=0 before any DB work, so the
            // guard precedes fault injection (base re-checks it in Normal mode).
            if (amount <= 0)
                return Task.FromResult(false);
            if (Mode == CreditMode.ReturnFalse)
                return Task.FromResult(false); // real service: DB fault -> false, no credit, no throw
            if (Mode == CreditMode.Throw)
                throw new InvalidOperationException("Injected wallet-credit fault (issue #162 test).");
            return base.AddCurrencyAsync(username, platform, amount, reason, transactionType);
        }
    }

    private sealed class FaultingBankData : Wave2TestDataService
    {
        public int BankSaveCalls { get; private set; }
        public HashSet<int> ThrowOnBankSaveCalls { get; } = new();

        public override Task SaveUserBankAccountAsync(UserBankAccount account)
        {
            var call = ++BankSaveCalls;
            if (ThrowOnBankSaveCalls.Contains(call))
                throw new InvalidOperationException($"Injected bank-save fault on call {call} (issue #162 test).");
            return base.SaveUserBankAccountAsync(account);
        }
    }

    private sealed class BankHarness
    {
        public BankHarness()
        {
            Data = new FaultingBankData();
            Currency = new FaultingBankCurrency(Data)
            {
                Settings = new CurrencySetting
                {
                    BankEnabled = true,
                    // Cooldown on, to pin that a FAILED withdrawal does not consume it.
                    BankWithdrawalCooldownMinutes = 30
                }
            };
            Logger = new CapturingLogger<CurrencyBankService>();
            Bank = new CurrencyBankService(Logger, Data, Currency);
        }

        public FaultingBankData Data { get; }
        public FaultingBankCurrency Currency { get; }
        public CapturingLogger<CurrencyBankService> Logger { get; }
        public CurrencyBankService Bank { get; }

        public void SeedAccount(string username, int balance)
            => Data.BankAccounts[username + "|Twitch"] = new UserBankAccount
            {
                Username = username,
                Platform = "Twitch",
                BankBalance = balance
            };

        public int BankBalanceOf(string username) => Data.BankAccounts[username + "|Twitch"].BankBalance;
        public int WalletOf(string username)
            => Currency.Balances.TryGetValue(username + "|Twitch", out var b) ? b : 0;
    }

    private static void AssertCritical(CapturingLogger<CurrencyBankService> logger, string fragment)
        => Assert.Contains(logger.Entries, e =>
            (e.Level == LogLevel.Critical || e.Message.Contains("CRITICAL"))
            && e.Message.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public async Task Withdraw_WhenWalletCreditReturnsFalse_RevertsBankDeductionAndNeverReportsSuccess()
    {
        var t = new BankHarness();
        t.SeedAccount("saver162", 1000);
        t.Currency.Mode = CreditMode.ReturnFalse;

        var result = await t.Bank.WithdrawAsync("saver162", "Twitch", 100);

        Assert.False(result.Success, result.Message);
        Assert.Equal(1000, t.BankBalanceOf("saver162")); // deduction reverted
        Assert.Equal(0, t.WalletOf("saver162"));         // credit never landed, nothing invented
        Assert.DoesNotContain(t.Data.Transactions, tx => tx.TransactionType == "BankWithdrawal");
        AssertCritical(t.Logger, "credit");

        // Fault exit must still balance the bank gate pin (issue #162 item 3).
        AssertBankGateBalanced("saver162", "Twitch");

        // Retryable, and the failed attempt did not consume the cooldown:
        // clearing the fault lets the same withdrawal land immediately.
        t.Currency.Mode = CreditMode.Normal;
        var retry = await t.Bank.WithdrawAsync("saver162", "Twitch", 100);
        Assert.True(retry.Success, retry.Message);
        Assert.Equal(900, t.BankBalanceOf("saver162"));
        Assert.Equal(100, t.WalletOf("saver162"));
        AssertBankGateBalanced("saver162", "Twitch");
    }

    [Fact]
    public async Task Withdraw_WhenWalletCreditThrows_RevertsBankDeductionAndNeverReportsSuccess()
    {
        var t = new BankHarness();
        t.SeedAccount("saver2", 1000);
        t.Currency.Mode = CreditMode.Throw;

        var result = await t.Bank.WithdrawAsync("saver2", "Twitch", 100);

        Assert.False(result.Success, result.Message);
        Assert.Equal(1000, t.BankBalanceOf("saver2"));
        Assert.Equal(0, t.WalletOf("saver2"));
        AssertCritical(t.Logger, "credit");
        AssertBankGateBalanced("saver2", "Twitch");

        t.Currency.Mode = CreditMode.Normal;
        var retry = await t.Bank.WithdrawAsync("saver2", "Twitch", 100);
        Assert.True(retry.Success, retry.Message);
        Assert.Equal(900, t.BankBalanceOf("saver2"));
        Assert.Equal(100, t.WalletOf("saver2"));
    }

    [Fact]
    public async Task Withdraw_WhenBankDeductionSaveThrows_NoCreditIsIssuedAndRetrySucceeds()
    {
        var t = new BankHarness();
        t.SeedAccount("saver3", 1000);
        t.Data.ThrowOnBankSaveCalls.Add(1); // the deduction save itself faults

        var result = await t.Bank.WithdrawAsync("saver3", "Twitch", 100);

        Assert.False(result.Success, result.Message);
        Assert.Equal(1000, t.BankBalanceOf("saver3"));
        Assert.Equal(0, t.WalletOf("saver3"));
        Assert.DoesNotContain(t.Data.Transactions, tx => tx.TransactionType == "BankWithdrawal");
        AssertBankGateBalanced("saver3", "Twitch");

        var retry = await t.Bank.WithdrawAsync("saver3", "Twitch", 100);
        Assert.True(retry.Success, retry.Message);
        Assert.Equal(900, t.BankBalanceOf("saver3"));
        Assert.Equal(100, t.WalletOf("saver3"));
    }

    [Fact]
    public async Task Withdraw_WhenCreditFailsAndRevertSaveThrows_CriticalLogAndNeverSuccess()
    {
        var t = new BankHarness();
        t.SeedAccount("saver4", 1000);
        t.Currency.Mode = CreditMode.ReturnFalse;
        t.Data.ThrowOnBankSaveCalls.Add(2); // deduction save lands, revert save faults

        var result = await t.Bank.WithdrawAsync("saver4", "Twitch", 100);

        Assert.False(result.Success, result.Message);
        Assert.Equal(0, t.WalletOf("saver4"));
        AssertCritical(t.Logger, "revert");
        AssertBankGateBalanced("saver4", "Twitch");
        // NOTE: the bank balance itself is not asserted here — the Wave2 fake
        // shares one object reference, so it cannot show the persisted
        // deducted row the revert-save fault leaves behind (manual
        // adjustment case, CRITICAL-logged above).
    }

    // ==================================================================
    // 2. PlaceBid: save-after-refund retry window
    // ==================================================================

    /// <summary>ICurrencyService fake for auction tests (mirrors the #130
    /// fake, plus a forced-remove-failure switch for the deduct path).</summary>
    private sealed class FakeAuctionCurrency : ICurrencyService
    {
        public Dictionary<string, int> Balances { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> FailAddsFor { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool FailAllRemoves { get; set; }
        public List<(string Username, string Platform, int Amount, string TransactionType)> SuccessfulAdds { get; } = new();

        private static string Key(string u, string p) => $"{u}|{p}";
        private int GetSync(string u, string p) => Balances.TryGetValue(Key(u, p), out var b) ? b : 0;

        public Task<int> GetBalanceAsync(string username, string platform) => Task.FromResult(GetSync(username, platform));

        public Task<bool> AddCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Earn")
        {
            // #274: production amount<=0 guard first (false, no credit/record).
            if (amount <= 0) return Task.FromResult(false);
            if (FailAddsFor.Contains(username))
                return Task.FromResult(false);
            SuccessfulAdds.Add((username, platform, amount, transactionType));
            Balances[Key(username, platform)] = GetSync(username, platform) + amount;
            return Task.FromResult(true);
        }

        public Task<bool> RemoveCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Spend")
        {
            if (amount <= 0) return Task.FromResult(false); // #274: production guard
            if (FailAllRemoves || GetSync(username, platform) < amount) return Task.FromResult(false);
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

    private static (IDataService Proxy, Issue130GateAndAuctionRefundTests.GateAuctionDataHandler Data) CreateData()
    {
        var proxy = DispatchProxy.Create<IDataService, Issue130GateAndAuctionRefundTests.GateAuctionDataHandler>();
        return (proxy, (Issue130GateAndAuctionRefundTests.GateAuctionDataHandler)(object)proxy);
    }

    private static (CurrencyAuctionService Service, Issue130GateAndAuctionRefundTests.GateAuctionDataHandler Data, FakeAuctionCurrency Currency, CapturingLogger<CurrencyAuctionService> Logger, CurrencyAuction Auction)
        CreateAuctionFixture()
    {
        var (proxy, data) = CreateData();
        var currency = new FakeAuctionCurrency();
        currency.Balances["prevbidder|Twitch"] = 400; // already paid their 100 bid
        currency.Balances["newbidder|Twitch"] = 500;
        var auction = new CurrencyAuction
        {
            ItemName = "Golden Widget",
            StartingBid = 100,
            MinBidIncrement = 10,
            CurrentBid = 100,
            CurrentBidder = "prevbidder",
            CurrentBidderPlatform = "Twitch",
            DurationMinutes = 10,
            StartedAt = DateTime.UtcNow,
            EndsAt = DateTime.UtcNow.AddMinutes(10),
            Status = "Active",
        };
        data.SeedAuction(auction);
        var logger = new CapturingLogger<CurrencyAuctionService>();
        var service = new CurrencyAuctionService(logger, proxy, currency);
        return (service, data, currency, logger, auction);
    }

    [Fact]
    public async Task PlaceBid_WhenAuctionSaveFails_RetryLandsExactlyOnce_NoDoubleRefundOrDoubleCharge()
    {
        var (service, data, currency, logger, auction) = CreateAuctionFixture();
        data.FailNextAuctionSaves = 1; // the bid save faults after the outbid refund would have run

        var attempt = await service.PlaceBidAsync("newbidder", "Twitch", 150);

        // Atomic outcome: the failed attempt moved no money and changed no
        // stored state, and the failure is reported (never thrown) so the
        // caller can simply retry.
        Assert.False(attempt.Success, attempt.Message);
        Assert.Equal(400, currency.Balances["prevbidder|Twitch"]); // NOT refunded yet
        Assert.Equal(500, currency.Balances["newbidder|Twitch"]);  // NOT charged
        var stored = data.AuctionOf(auction.Id)!;
        Assert.Equal("prevbidder", stored.CurrentBidder);
        Assert.Equal(100, stored.CurrentBid);
        Assert.Empty(data.Bids);
        Assert.Contains(logger.Entries, e => e.Level >= LogLevel.Error);

        // Retry after the fault clears: previous bidder refunded exactly
        // once, new bidder charged exactly once, bid recorded once.
        var retry = await service.PlaceBidAsync("newbidder", "Twitch", 150);
        Assert.True(retry.Success, retry.Message);
        Assert.Equal(500, currency.Balances["prevbidder|Twitch"]);
        Assert.Equal(350, currency.Balances["newbidder|Twitch"]);
        Assert.Single(currency.SuccessfulAdds, a => a.Username == "prevbidder" && a.Amount == 100 && a.TransactionType == "Refund");
        Assert.Equal("newbidder", data.AuctionOf(auction.Id)!.CurrentBidder);
        Assert.Equal(150, data.AuctionOf(auction.Id)!.CurrentBid);
        Assert.Single(data.Bids);
    }

    [Fact]
    public async Task PlaceBid_WhenDeductFailsAfterClaim_ClaimIsRevertedAndRetrySucceeds()
    {
        var (service, data, currency, _, auction) = CreateAuctionFixture();
        currency.FailAllRemoves = true; // balance check passes, the deduction reports false

        var attempt = await service.PlaceBidAsync("newbidder", "Twitch", 150);

        Assert.False(attempt.Success, attempt.Message);
        // The claim-first save must have been reverted: stored auction still
        // shows the previous bidder (an unpaid new bidder must never stick),
        // and no money moved on either side.
        var stored = data.AuctionOf(auction.Id)!;
        Assert.Equal("prevbidder", stored.CurrentBidder);
        Assert.Equal(100, stored.CurrentBid);
        Assert.Equal(400, currency.Balances["prevbidder|Twitch"]);
        Assert.Equal(500, currency.Balances["newbidder|Twitch"]);
        Assert.Empty(data.Bids);

        currency.FailAllRemoves = false;
        var retry = await service.PlaceBidAsync("newbidder", "Twitch", 150);
        Assert.True(retry.Success, retry.Message);
        Assert.Equal(500, currency.Balances["prevbidder|Twitch"]);
        Assert.Equal(350, currency.Balances["newbidder|Twitch"]);
        Assert.Single(currency.SuccessfulAdds, a => a.Username == "prevbidder" && a.Amount == 100 && a.TransactionType == "Refund");
    }

    [Fact]
    public async Task PlaceBid_WhenBidLogSaveFails_BidIsPlacedAndRetryMovesNoMoneyAgain()
    {
        var (service, data, currency, logger, auction) = CreateAuctionFixture();
        data.FailNextBidSaves = 1;

        var attempt = await service.PlaceBidAsync("newbidder", "Twitch", 150);

        // The auction row is the authoritative bid state and it landed, with
        // money moved exactly once; only the history row is missing.
        Assert.True(attempt.Success, attempt.Message);
        Assert.Equal("newbidder", data.AuctionOf(auction.Id)!.CurrentBidder);
        Assert.Equal(500, currency.Balances["prevbidder|Twitch"]);
        Assert.Equal(350, currency.Balances["newbidder|Twitch"]);
        Assert.Empty(data.Bids);
        Assert.Contains(logger.Entries, e => e.Level >= LogLevel.Error && e.Message.Contains("bid", StringComparison.OrdinalIgnoreCase));

        // A user retry of the same amount is rejected by the minimum-bid
        // rule and must not refund/charge anyone a second time.
        var retry = await service.PlaceBidAsync("newbidder", "Twitch", 150);
        Assert.False(retry.Success);
        Assert.Equal(500, currency.Balances["prevbidder|Twitch"]);
        Assert.Equal(350, currency.Balances["newbidder|Twitch"]);
        Assert.Single(currency.SuccessfulAdds, a => a.Username == "prevbidder" && a.Amount == 100 && a.TransactionType == "Refund");
    }

    // ==================================================================
    // 3. Gate pin hygiene: balance on fault exits + eviction CAS contention
    // ==================================================================

    private static FieldInfo StaticField(Type type, string name)
        => type.GetField(name, BindingFlags.NonPublic | BindingFlags.Static)
           ?? throw new InvalidOperationException($"{type.Name}.{name} not found");

    private static object StaticMap(Type type, string name) => StaticField(type, name).GetValue(null)!;

    private static int HolderRefCount(object holder)
        => (int)(holder.GetType().GetField("RefCount", BindingFlags.Public | BindingFlags.Instance)
                 ?? throw new InvalidOperationException("RefCount not found")).GetValue(holder)!;

    private static void SetHolderRefCount(object holder, int value)
        => (holder.GetType().GetField("RefCount", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException("RefCount not found")).SetValue(holder, value);

    private static int HolderSemaphoreCount(object holder)
    {
        var semaphore = (SemaphoreSlim)holder.GetType().GetProperty("Semaphore")!.GetValue(holder)!;
        return semaphore.CurrentCount;
    }

    private static object? MapHolder(object map, string key)
        => ((IDictionary)map).Contains(key) ? ((IDictionary)map)[key] : null;

    private static void AssertBankGateBalanced(string username, string platform)
    {
        var map = StaticMap(typeof(CurrencyBankService), "_bankAccountGates");
        var holder = MapHolder(map, $"{username.ToLowerInvariant()}:{platform.ToLowerInvariant()}");
        Assert.NotNull(holder);
        Assert.Equal(0, HolderRefCount(holder!));
        Assert.Equal(1, HolderSemaphoreCount(holder!));
    }

    [Fact]
    public async Task CurrencyGate_RefCountBalancedAfterInsufficientRemoveFaultExit()
    {
        var (proxy, data) = CreateData();
        data.SeedCurrency("issue162gateuser", "Twitch", balance: 100);
        var service = new CurrencyService(
            NullLogger<CurrencyService>.Instance, proxy,
            new StubBoostService(), new StubLoyaltyTierService());

        // Fault exit inside the gate: insufficient balance reports false.
        Assert.False(await service.RemoveCurrencyAsync("issue162gateuser", "Twitch", 150, "fault exit"));

        var map = StaticMap(typeof(CurrencyService), "_accountGates");
        var holder = MapHolder(map, "issue162gateuser:twitch");
        Assert.NotNull(holder);
        Assert.Equal(0, HolderRefCount(holder!));       // pin dropped on the false exit
        Assert.Equal(1, HolderSemaphoreCount(holder!)); // semaphore released, not leaked held

        // And the gate is fully usable afterwards, balanced again on success.
        Assert.True(await service.RemoveCurrencyAsync("issue162gateuser", "Twitch", 40, "after fault"));
        Assert.Equal(0, HolderRefCount(holder!));
        Assert.Equal(1, HolderSemaphoreCount(holder!));
        Assert.Equal(60, data.BalanceOf("issue162gateuser", "Twitch"));
    }

    [Fact]
    public async Task BankGate_EvictionSweepUnderContention_NeverSplitsPinnedHolder_AndEvictsWhenIdle()
    {
        var bankType = typeof(CurrencyBankService);
        var getGate = bankType.GetMethod("GetBankAccountGate", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("GetBankAccountGate not found");
        var map = StaticMap(bankType, "_bankAccountGates");
        var dict = (IDictionary)map;

        // Seed the static bank-gate map past the 10k eviction threshold
        // (fillers stay pinned, like the #130 currency-gate seeding).
        StaticField(bankType, "_nextBankGateSweepTicksUtc").SetValue(null, 0L);
        var i = 0;
        while (dict.Count <= 10_050 && i < 200_000)
        {
            getGate.Invoke(null, new object[] { $"issue162bankfiller{i}", "Twitch" });
            i++;
        }
        Assert.True(dict.Count > 10_000, $"seeded gate count {dict.Count}");

        // Make the next sweep eligible, then issue the victim's gate from 32
        // racing callers while a sweep is in flight.
        StaticField(bankType, "_nextBankGateSweepTicksUtc").SetValue(null, 0L);
        var holders = new ConcurrentBag<object>();
        using var start = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 32).Select(_ => Task.Run(() =>
        {
            start.Wait();
            holders.Add(getGate.Invoke(null, new object[] { "issue162victim", "Twitch" })!);
        })).ToArray();
        start.Set();
        await Task.WhenAll(tasks);

        // CAS pinning: every concurrent issuer gets the SAME holder, and the
        // refcount counts exactly the 32 pins — the sweep can never have
        // claimed it (0 -> -1) out from under a pinned caller.
        Assert.Equal(32, holders.Count);
        var stormHolder = holders.First();
        Assert.All(holders, h => Assert.Same(stormHolder, h));
        Assert.Equal(32, HolderRefCount(stormHolder));

        // Drop every pin (holders were issued but never waited on, so the
        // semaphore itself is untouched) — the holder becomes evictable.
        SetHolderRefCount(stormHolder, 0);

        StaticField(bankType, "_nextBankGateSweepTicksUtc").SetValue(null, 0L);
        getGate.Invoke(null, new object[] { "issue162sweeptrigger", "Twitch" }); // runs the sweep
        Assert.False(dict.Contains("issue162victim:twitch"));

        // A later caller gets a fresh holder, balanced by dropping its pin.
        var fresh = getGate.Invoke(null, new object[] { "issue162victim", "Twitch" })!;
        Assert.NotSame(stormHolder, fresh);
        SetHolderRefCount(fresh, 0);
    }
}

/// <summary>
/// Serializes the currency-gate tests (Issue130/Issue162/Issue196)
/// against every other test collection (#290). Those tests own/assert
/// the process-wide static <c>CurrencyService</c>/<c>CurrencyBankService</c>
/// gate maps — balanced-pin assertions, plus eviction tests that seed a
/// map past the 10k threshold and reset the sweep clock — so without
/// DisableParallelization a parallel collection pinning the same bank
/// gate (the shared "saver" account all three bank classes used) or
/// sweeping the map makes the balanced assertions flake under
/// grouped/full-suite load (Issue196 observed RefCount 1, not 0, at its
/// saver assertion). Members also use class-unique gate usernames.
/// Incidental bank users (Issue213, withdrawal-cooldown tests) are not
/// members: DisableParallelization already keeps every other collection
/// out while this one runs, and their usernames are class-unique too, so
/// their gate keys can never collide with a member's.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CurrencyGateCollectionDefinition
{
    public const string Name = "CurrencyGate";
}
