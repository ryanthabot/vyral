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
/// Issue #130 reproduction / regression tests (follow-ups from PR #122):
/// 1. Account-gate eviction must never orphan a just-issued gate: at the
///    10k-entry cap the sweep used to remove the caller's own fresh gate
///    (CurrentCount == 1 before WaitAsync), so a second spend for the same
///    account got a new gate and both spends ran concurrently (double-spend).
/// 2. Auction refund paths must check AddCurrencyAsync booleans: an outbid
///    refund or cancel refund reporting false must CRITICAL-log, leave the
///    auction in its previous state, and stay retryable — never claim the
///    refund landed.
/// </summary>
/// <remarks>
/// Runs in <see cref="CurrencyGateCollectionDefinition"/> (#290): the
/// eviction test seeds the process-wide static account-gate map past
/// 10k entries and resets the sweep clock, so no parallel collection
/// may assert on (or sweep) the currency gate maps while it runs; the
/// bank-gate pin tests in Issue162/Issue196 share that collection.
/// </remarks>
[Collection(CurrencyGateCollectionDefinition.Name)]
public class Issue130GateAndAuctionRefundTests
{
    // ==================================================================
    // Shared fakes
    // ==================================================================

    /// <summary>IDataService DispatchProxy: in-memory currency rows (cloned
    /// like separate DB materializations) + auction store, with an optional
    /// rendezvous on the victim account's row reads for the gate race.</summary>
    public class GateAuctionDataHandler : DispatchProxy
    {
        private readonly Dictionary<string, UserCurrency> _rows = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, CurrencyAuction> _auctions = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _lock = new();

        // Victim rendezvous (gate test): when armed, reads of the victim row
        // capture their snapshot, signal entry, then wait for release.
        public string? RendezvousUsername { get; set; }
        public readonly TaskCompletionSource ReleaseVictimReads = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource FirstVictimRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource SecondVictimRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _victimReads;

        public void SeedCurrency(string username, string platform, int balance)
        {
            lock (_lock)
            {
                _rows[Key(username, platform)] = new UserCurrency
                {
                    Username = username,
                    Platform = platform,
                    Balance = balance,
                };
            }
        }

        public int BalanceOf(string username, string platform)
        {
            lock (_lock)
            {
                return _rows.TryGetValue(Key(username, platform), out var row) ? row.Balance : 0;
            }
        }

        public void SeedAuction(CurrencyAuction auction)
        {
            lock (_lock)
            {
                _auctions[auction.Id] = CloneAuction(auction);
            }
        }

        public CurrencyAuction? AuctionOf(string id)
        {
            lock (_lock)
            {
                return _auctions.TryGetValue(id, out var a) ? CloneAuction(a) : null;
            }
        }

        public List<CurrencyAuctionBid> Bids { get; } = new();

        // Issue #162 fault injection: throw on the next N auction-row saves /
        // bid-log saves (transient DB fault window), then behave normally.
        public int FailNextAuctionSaves { get; set; }
        public int FailNextBidSaves { get; set; }

        private async Task<UserCurrency?> VictimReadAsync(UserCurrency? snapshot)
        {
            var n = Interlocked.Increment(ref _victimReads);
            if (n == 1) FirstVictimRead.TrySetResult();
            if (n >= 2) SecondVictimRead.TrySetResult();
            try { await ReleaseVictimReads.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { /* never hang the suite */ }
            return snapshot;
        }

        private static string Key(string username, string platform) => username + "|" + platform;

        private static UserCurrency Clone(UserCurrency row) => new()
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

        private static CurrencyAuction CloneAuction(CurrencyAuction a) => new()
        {
            Id = a.Id,
            ItemName = a.ItemName,
            Description = a.Description,
            StartingBid = a.StartingBid,
            MinBidIncrement = a.MinBidIncrement,
            CurrentBid = a.CurrentBid,
            CurrentBidder = a.CurrentBidder,
            CurrentBidderPlatform = a.CurrentBidderPlatform,
            DurationMinutes = a.DurationMinutes,
            StartedAt = a.StartedAt,
            EndsAt = a.EndsAt,
            Status = a.Status,
            AntiSnipeEnabled = a.AntiSnipeEnabled,
            AntiSnipeSeconds = a.AntiSnipeSeconds,
            CreatedAt = a.CreatedAt,
            UpdatedAt = a.UpdatedAt,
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

                case nameof(IDataService.AddPlatformEarningsAsync):
                    return Task.CompletedTask;

                case nameof(IDataService.GetUserCurrencyAsync):
                {
                    var username = (string)args![0]!;
                    var platform = (string)args[1]!;
                    UserCurrency? snapshot;
                    lock (_lock)
                    {
                        snapshot = _rows.TryGetValue(Key(username, platform), out var row) ? Clone(row) : null;
                    }

                    if (RendezvousUsername != null
                        && username.Equals(RendezvousUsername, StringComparison.OrdinalIgnoreCase))
                    {
                        // Hold the snapshot at the gate-test rendezvous; the
                        // test releases once the second spend has had its
                        // chance to (incorrectly) enter the read too.
                        return VictimReadAsync(snapshot);
                    }

                    return Task.FromResult(snapshot);
                }

                case nameof(IDataService.SaveUserCurrencyAsync):
                {
                    var row = (UserCurrency)args![0]!;
                    lock (_lock)
                    {
                        _rows[Key(row.Username, row.Platform)] = Clone(row);
                    }
                    return Task.CompletedTask;
                }

                case nameof(IDataService.SaveCurrencyTransactionAsync):
                    return Task.CompletedTask;

                case nameof(IDataService.GetCurrencySettingsAsync):
                    return Task.FromResult<CurrencySetting?>(null);

                case nameof(IDataService.GetActiveAuctionAsync):
                {
                    lock (_lock)
                    {
                        var active = _auctions.Values
                            .Where(a => a.Status == "Active")
                            .OrderByDescending(a => a.StartedAt)
                            .FirstOrDefault();
                        return Task.FromResult(active == null ? null : CloneAuction(active));
                    }
                }

                case nameof(IDataService.GetCurrencyAuctionAsync):
                {
                    var id = (string)args![0]!;
                    lock (_lock)
                    {
                        return Task.FromResult(_auctions.TryGetValue(id, out var a) ? CloneAuction(a) : null);
                    }
                }

                case nameof(IDataService.SaveCurrencyAuctionAsync):
                {
                    if (FailNextAuctionSaves > 0)
                    {
                        FailNextAuctionSaves--;
                        throw new InvalidOperationException("Injected auction-save fault (issue #162 test).");
                    }
                    var auction = (CurrencyAuction)args![0]!;
                    lock (_lock)
                    {
                        _auctions[auction.Id] = CloneAuction(auction);
                    }
                    return Task.CompletedTask;
                }

                case nameof(IDataService.SaveCurrencyAuctionBidAsync):
                {
                    if (FailNextBidSaves > 0)
                    {
                        FailNextBidSaves--;
                        throw new InvalidOperationException("Injected bid-log-save fault (issue #162 test).");
                    }
                    lock (_lock)
                    {
                        Bids.Add((CurrencyAuctionBid)args![0]!);
                    }
                    return Task.CompletedTask;
                }

                default:
                    throw new NotImplementedException(
                        $"GateAuctionDataHandler: '{name}' is not needed by these tests.");
            }
        }
    }

    /// <summary>ICurrencyService fake with selective add-failure injection:
    /// adds for usernames in <see cref="FailAddsFor"/> (or all adds when
    /// <see cref="FailAllAdds"/>) report false and credit nothing.</summary>
    private sealed class FaultAuctionCurrency : ICurrencyService
    {
        public Dictionary<string, int> Balances { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> FailAddsFor { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool FailAllAdds { get; set; }
        public List<(string Username, string Platform, int Amount, string TransactionType)> SuccessfulAdds { get; } = new();

        private static string Key(string u, string p) => $"{u}|{p}";
        private int GetSync(string u, string p) => Balances.TryGetValue(Key(u, p), out var b) ? b : 0;

        public Task<int> GetBalanceAsync(string username, string platform) => Task.FromResult(GetSync(username, platform));

        public Task<bool> AddCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Earn")
        {
            // #274: production amount<=0 guard first (false, no credit/record).
            if (amount <= 0) return Task.FromResult(false);
            if (FailAllAdds || FailAddsFor.Contains(username))
            {
                return Task.FromResult(false); // transient DB fault: no credit, no throw
            }
            SuccessfulAdds.Add((username, platform, amount, transactionType));
            Balances[Key(username, platform)] = GetSync(username, platform) + amount;
            return Task.FromResult(true);
        }

        public Task<bool> RemoveCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Spend")
        {
            if (amount <= 0) return Task.FromResult(false); // #274: production guard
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
        {
            lock (Entries)
            {
                Entries.Add((logLevel, formatter(state, exception)));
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

    private static (IDataService Proxy, GateAuctionDataHandler Data) CreateData()
    {
        var proxy = DispatchProxy.Create<IDataService, GateAuctionDataHandler>();
        return (proxy, (GateAuctionDataHandler)(object)proxy);
    }

    // ==================================================================
    // 1. Account-gate eviction orphans a just-issued gate (double-spend)
    // ==================================================================

    private static int AccountGateCount()
    {
        var field = typeof(CurrencyService).GetField("_accountGates", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("_accountGates field not found");
        var gates = field.GetValue(null)!;
        var countProperty = gates.GetType().GetProperty("Count")!;
        return (int)countProperty.GetValue(gates)!;
    }

    /// <summary>Issues gates for unique filler accounts until the static map
    /// is past the eviction threshold, using the same private accessor the
    /// mutation paths use (results deliberately not waited/released — they
    /// are idle map entries for the sweep to consider).</summary>
    private static void SeedGateMapPastThreshold(int targetCount)
    {
        var getGate = typeof(CurrencyService).GetMethod("GetAccountGate", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("GetAccountGate method not found");
        var i = 0;
        while (AccountGateCount() <= targetCount && i < 200_000)
        {
            getGate.Invoke(null, new object[] { $"issue130filler{i}", "Twitch" });
            i++;
        }
    }

    [Fact]
    public async Task AccountGateEviction_AtCap_JustIssuedGateIsNotOrphaned_ConcurrentSpendsSerialize()
    {
        var currencyType = typeof(CurrencyService);
        var nextSweepField = currencyType.GetField("_nextGateSweepTicksUtc", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("_nextGateSweepTicksUtc field not found");

        // Fill the static gate map past the 10k eviction threshold, then make
        // the next gate access eligible to run the sweep (rate limit reset).
        SeedGateMapPastThreshold(10_050);
        nextSweepField.SetValue(null, 0L);

        var (proxy, data) = CreateData();
        data.SeedCurrency("issue130victim", "Twitch", balance: 100);
        data.RendezvousUsername = "issue130victim";

        var service = new CurrencyService(
            NullLogger<CurrencyService>.Instance, proxy,
            new StubBoostService(), new StubLoyaltyTierService());

        // Spend A: issues the victim's gate — the very call that triggers the
        // sweep. Bug: the sweep evicts that just-issued gate (CurrentCount==1,
        // WaitAsync not yet called), orphaning A.
        var spendA = service.RemoveCurrencyAsync("issue130victim", "Twitch", 60, "repro A");

        // A is inside its critical section (blocked in the rendezvous read).
        await data.FirstVictimRead.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Spend B for the same account. Correct: same gate, queues behind A.
        // Bug: fresh gate (A's was evicted), enters its read concurrently.
        var spendB = service.RemoveCurrencyAsync("issue130victim", "Twitch", 60, "repro B");

        // Give B every chance to reach its read, then release both reads.
        try { await data.SecondVictimRead.Task.WaitAsync(TimeSpan.FromMilliseconds(1000)); }
        catch (TimeoutException) { /* correct behavior: B is queued on A's gate */ }
        data.ReleaseVictimReads.TrySetResult();

        var results = await Task.WhenAll(spendA, spendB);

        // Exactly one 60-spend may succeed against a 100 balance, leaving 40.
        // Bug: both succeed (both read 100, both save 40) — 120 spent of 100.
        Assert.Single(results, r => r);
        Assert.Equal(40, data.BalanceOf("issue130victim", "Twitch"));
    }

    // ==================================================================
    // 2. Unchecked auction refund booleans
    // ==================================================================

    private static CurrencyAuction SeedActiveAuction(GateAuctionDataHandler data)
    {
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
        return auction;
    }

    private static (CurrencyAuctionService Service, GateAuctionDataHandler Data, FaultAuctionCurrency Currency, CapturingLogger<CurrencyAuctionService> Logger)
        CreateAuctionFixture()
    {
        var (proxy, data) = CreateData();
        var currency = new FaultAuctionCurrency();
        // prevbidder already paid their 100 bid (500 -> 400); new bidder has 500.
        currency.Balances["prevbidder|Twitch"] = 400;
        currency.Balances["newbidder|Twitch"] = 500;
        var logger = new CapturingLogger<CurrencyAuctionService>();
        var service = new CurrencyAuctionService(logger, proxy, currency);
        return (service, data, currency, logger);
    }

    [Fact]
    public async Task PlaceBid_WhenOutbidRefundReturnsFalse_CompensatesNewBidderAndLeavesAuctionUnchanged()
    {
        var (service, data, currency, logger) = CreateAuctionFixture();
        var auction = SeedActiveAuction(data);
        currency.FailAddsFor.Add("prevbidder"); // outbid refund will report false

        var result = await service.PlaceBidAsync("newbidder", "Twitch", 150);

        // The bid must NOT be claimed: previous bidder still current in the
        // stored auction, and the new bidder's deduction is compensated.
        Assert.False(result.Success);
        var stored = data.AuctionOf(auction.Id)!;
        Assert.Equal("Active", stored.Status);
        Assert.Equal("prevbidder", stored.CurrentBidder);
        Assert.Equal(100, stored.CurrentBid);
        Assert.Equal(400, currency.Balances["prevbidder|Twitch"]); // refund never landed
        Assert.Equal(500, currency.Balances["newbidder|Twitch"]);  // deduction compensated
        Assert.Empty(data.Bids);
        Assert.Contains(logger.Entries, e =>
            (e.Level == LogLevel.Critical || e.Message.Contains("CRITICAL")) && e.Message.Contains("refund"));

        // Retryable: fault clears, the same bid now lands exactly once.
        currency.FailAddsFor.Clear();
        var retry = await service.PlaceBidAsync("newbidder", "Twitch", 150);
        Assert.True(retry.Success, retry.Message);
        Assert.Equal(500, currency.Balances["prevbidder|Twitch"]); // refunded exactly once
        Assert.Equal(350, currency.Balances["newbidder|Twitch"]);
        Assert.Single(currency.SuccessfulAdds, a => a.Username == "prevbidder" && a.Amount == 100);
        Assert.Equal("newbidder", data.AuctionOf(auction.Id)!.CurrentBidder);
        Assert.Single(data.Bids);
    }

    [Fact]
    public async Task PlaceBid_WhenOutbidRefundAndCompensationBothReturnFalse_CriticalLogAndAuctionUnchanged()
    {
        var (service, data, currency, logger) = CreateAuctionFixture();
        var auction = SeedActiveAuction(data);
        currency.FailAllAdds = true; // outbid refund AND compensation both report false

        var result = await service.PlaceBidAsync("newbidder", "Twitch", 150);

        Assert.False(result.Success);
        var stored = data.AuctionOf(auction.Id)!;
        Assert.Equal("Active", stored.Status);
        Assert.Equal("prevbidder", stored.CurrentBidder);
        Assert.Equal(100, stored.CurrentBid);
        Assert.Equal(400, currency.Balances["prevbidder|Twitch"]); // refund never landed
        Assert.Equal(350, currency.Balances["newbidder|Twitch"]);  // charged; compensation failed too (CRITICAL)
        Assert.Empty(data.Bids);
        Assert.Contains(logger.Entries, e =>
            (e.Level == LogLevel.Critical || e.Message.Contains("CRITICAL")) && e.Message.Contains("refund"));
    }

    [Fact]
    public async Task CancelAuction_WhenRefundReturnsFalse_StaysActiveAndRetryable()
    {
        var (service, data, currency, logger) = CreateAuctionFixture();
        var auction = SeedActiveAuction(data);
        currency.FailAddsFor.Add("prevbidder"); // cancel refund will report false

        Assert.False(await service.CancelAuctionAsync(auction.Id));

        // Never claim refunded/cancelled: stored auction stays Active so the
        // cancel can be retried; bidder balance untouched (no credit landed).
        Assert.Equal("Active", data.AuctionOf(auction.Id)!.Status);
        Assert.Equal(400, currency.Balances["prevbidder|Twitch"]);
        Assert.Contains(logger.Entries, e =>
            (e.Level == LogLevel.Critical || e.Message.Contains("CRITICAL")) && e.Message.Contains("refund"));

        currency.FailAddsFor.Clear();
        Assert.True(await service.CancelAuctionAsync(auction.Id));
        Assert.Equal("Cancelled", data.AuctionOf(auction.Id)!.Status);
        Assert.Equal(500, currency.Balances["prevbidder|Twitch"]);
        Assert.Single(currency.SuccessfulAdds, a => a.Username == "prevbidder" && a.Amount == 100 && a.TransactionType == "Refund");
    }
}
