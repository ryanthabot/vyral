using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Currency;
using VyralBot.Data;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #5 reproduction: <see cref="CurrencyService"/> saves the new balance
/// FIRST (<see cref="IDataService.SaveUserCurrencyAsync"/>) and only then the
/// audit row (<see cref="IDataService.SaveCurrencyTransactionAsync"/>), both in
/// one try whose catch returns false. When the audit-row save throws, the
/// balance has already persisted but Add/Remove report failure — and
/// TransferCurrencyAsync then acts on the false report: a receiver credit that
/// "failed" but persisted triggers a rollback re-credit that MINTS points,
/// and a sender debit that "failed" but persisted aborts the transfer with the
/// sender debited and the receiver never credited (points destroyed).
///
/// The adjacent per-platform ledger write already models the right pattern: it
/// runs after the balance save inside its own never-throw helper and only logs
/// a warning. These tests assert the same isolation for the transaction log:
/// a balance that persisted must be reported as success so callers (especially
/// transfers) never diverge from the stored balances.
///
/// The fake data layer is a DispatchProxy over IDataService with real in-memory
/// behavior for the members CurrencyService touches on the add/remove/transfer
/// paths; SaveCurrencyTransactionAsync can be made to throw on a chosen call
/// number, exactly like a transient SQLite failure after the balance commit.
/// </summary>
public class CurrencyPersistedBalanceTransactionFailureTests
{
    private const string Platform = "Twitch";

    // ------------------------------------------------------------------
    // Fake IDataService (DispatchProxy handler)
    // ------------------------------------------------------------------

    public class FakeDataServiceHandler : DispatchProxy
    {
        private readonly Dictionary<string, UserCurrency> _rows =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>1-based SaveCurrencyTransactionAsync call number that should throw; 0 = never.</summary>
        public int FailTransactionSaveOnCall { get; set; }

        /// <summary>When true, every SaveUserCurrencyAsync throws (balance commit itself fails).</summary>
        public bool FailBalanceSaves { get; set; }

        public int TransactionSaveCalls { get; private set; }

        public List<CurrencyTransaction> Transactions { get; } = new();

        // Daily-bonus support (issue #92 tests): settings + streak store.
        public CurrencySetting? Settings { get; set; }
        private readonly Dictionary<string, ViewerStreak> _streaks = new(StringComparer.OrdinalIgnoreCase);
        public int StreakSaveCalls { get; private set; }

        /// <summary>When true, every SaveViewerStreakAsync throws.</summary>
        public bool FailStreakSaves { get; set; }

        /// <summary>1-based SaveViewerStreakAsync call number that should throw; 0 = never.</summary>
        public int FailStreakSaveOnCall { get; set; }

        private static ViewerStreak CloneStreak(ViewerStreak s) => new()
        {
            Id = s.Id, Username = s.Username, Platform = s.Platform,
            CurrentStreak = s.CurrentStreak, LongestStreak = s.LongestStreak,
            LastStreamDate = s.LastStreamDate, LastDailyClaimDate = s.LastDailyClaimDate,
            HasChattedThisStream = s.HasChattedThisStream,
            CreatedAt = s.CreatedAt, UpdatedAt = s.UpdatedAt
        };

        public ViewerStreak? StreakOf(string username, string platform)
            => _streaks.TryGetValue(Key(username, platform), out var s) ? CloneStreak(s) : null;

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
            UpdatedAt = row.UpdatedAt
        };

        public void Seed(string username, string platform, int balance)
            => _rows[Key(username, platform)] = new UserCurrency
            {
                Username = username,
                Platform = platform,
                Balance = balance
            };

        public int BalanceOf(string username, string platform)
            => _rows.TryGetValue(Key(username, platform), out var row) ? row.Balance : 0;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod?.Name ?? "(null)";

            switch (name)
            {
                // Unified-balances config probe: null => enabled, then the
                // viewer-id lookup below returns null so no redirection happens.
                case nameof(IDataService.GetConfigValueAsync):
                    return Task.FromResult<string?>(null);

                case nameof(IDataService.GetViewerIdAsync):
                    return Task.FromResult<string?>(null);

                case nameof(IDataService.GetLinkedAccountsByViewerIdAsync):
                    return Task.FromResult<IEnumerable<LinkedAccount>>(Array.Empty<LinkedAccount>());

                case nameof(IDataService.GetUserCurrencyAsync):
                {
                    var key = Key((string)args![0]!, (string)args[1]!);
                    return Task.FromResult(_rows.TryGetValue(key, out var row) ? Clone(row) : null);
                }

                case nameof(IDataService.SaveUserCurrencyAsync):
                {
                    if (FailBalanceSaves)
                    {
                        return Task.FromException(new InvalidOperationException(
                            "Simulated balance-save failure"));
                    }

                    var row = (UserCurrency)args![0]!;
                    _rows[Key(row.Username, row.Platform)] = Clone(row);
                    return Task.CompletedTask;
                }

                case nameof(IDataService.SaveCurrencyTransactionAsync):
                {
                    TransactionSaveCalls++;
                    if (FailTransactionSaveOnCall == TransactionSaveCalls)
                    {
                        return Task.FromException(new InvalidOperationException(
                            "Simulated transaction-log failure after the balance was saved"));
                    }

                    Transactions.Add((CurrencyTransaction)args![0]!);
                    return Task.CompletedTask;
                }

                case nameof(IDataService.AddPlatformEarningsAsync):
                    return Task.CompletedTask;

                case nameof(IDataService.GetCurrencySettingsAsync):
                    return Task.FromResult<CurrencySetting?>(Settings);

                case nameof(IDataService.GetViewerStreakAsync):
                {
                    var key = Key((string)args![0]!, (string)args[1]!);
                    return Task.FromResult(_streaks.TryGetValue(key, out var s) ? CloneStreak(s) : null);
                }

                case nameof(IDataService.SaveViewerStreakAsync):
                {
                    StreakSaveCalls++;
                    if (FailStreakSaves || FailStreakSaveOnCall == StreakSaveCalls)
                    {
                        return Task.FromException(new InvalidOperationException(
                            "Simulated streak-save failure"));
                    }

                    var s = (ViewerStreak)args![0]!;
                    _streaks[Key(s.Username, s.Platform)] = CloneStreak(s);
                    return Task.CompletedTask;
                }

                default:
                    throw new NotImplementedException(
                        $"Fake IDataService: '{name}' is not needed by these tests.");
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
            var proxy = DispatchProxy.Create<IDataService, FakeDataServiceHandler>();
            Data = (FakeDataServiceHandler)(object)proxy;
            Service = new CurrencyService(
                NullLogger<CurrencyService>.Instance,
                proxy,
                new StubBoostService(),
                new StubLoyaltyTierService());
        }

        public FakeDataServiceHandler Data { get; }
        public CurrencyService Service { get; }
    }

    // ------------------------------------------------------------------
    // Add / Remove: balance persisted, audit-row save throws
    // ------------------------------------------------------------------

    [Fact]
    public async Task AddCurrency_TransactionLogFailsAfterBalanceSave_ReportsSuccess()
    {
        var t = new Harness();
        t.Data.Seed("addvictim", Platform, balance: 100);
        t.Data.FailTransactionSaveOnCall = 1;

        var result = await t.Service.AddCurrencyAsync("addvictim", Platform, 50, "repro");

        // The balance DID persist (100 + 50). Reporting failure here is the bug:
        // callers act on false and diverge from the stored balance.
        Assert.Equal(150, t.Data.BalanceOf("addvictim", Platform));
        Assert.True(result,
            "AddCurrency reported failure even though the new balance persisted.");
    }

    [Fact]
    public async Task RemoveCurrency_TransactionLogFailsAfterBalanceSave_ReportsSuccess()
    {
        var t = new Harness();
        t.Data.Seed("removevictim", Platform, balance: 100);
        t.Data.FailTransactionSaveOnCall = 1;

        var result = await t.Service.RemoveCurrencyAsync("removevictim", Platform, 30, "repro");

        Assert.Equal(70, t.Data.BalanceOf("removevictim", Platform));
        Assert.True(result,
            "RemoveCurrency reported failure even though the new balance persisted.");
    }

    // ------------------------------------------------------------------
    // Transfer legs
    // ------------------------------------------------------------------

    [Fact]
    public async Task Transfer_SenderDebitTransactionLogFails_PointsAreNotDestroyed()
    {
        var t = new Harness();
        t.Data.Seed("sendera", Platform, balance: 100);
        t.Data.Seed("receivera", Platform, balance: 0);
        // 1st transaction save = sender debit audit row.
        t.Data.FailTransactionSaveOnCall = 1;

        var result = await t.Service.TransferCurrencyAsync("sendera", Platform, "receivera", Platform, 40);

        // Correct: the debit persisted, so the transfer must complete.
        // Bug: transfer aborts — sender debited (60), receiver never credited (0),
        // 40 points destroyed, while the caller is told it failed.
        Assert.True(result, "Transfer reported failure after the sender debit persisted.");
        Assert.Equal(60, t.Data.BalanceOf("sendera", Platform));
        Assert.Equal(40, t.Data.BalanceOf("receivera", Platform));
    }

    [Fact]
    public async Task Transfer_ReceiverCreditTransactionLogFails_PointsAreNotMinted()
    {
        var t = new Harness();
        t.Data.Seed("senderb", Platform, balance: 100);
        t.Data.Seed("receiverb", Platform, balance: 0);
        // 1st save = sender debit (succeeds), 2nd save = receiver credit (fails).
        t.Data.FailTransactionSaveOnCall = 2;

        var result = await t.Service.TransferCurrencyAsync("senderb", Platform, "receiverb", Platform, 40);

        // Correct: the credit persisted, so the transfer must complete with no
        // rollback. Bug: credit "failed" -> rollback re-credits the sender (back
        // to 100) while the receiver keeps the 40 -> 40 points minted from nothing.
        Assert.True(result, "Transfer reported failure after the receiver credit persisted.");
        Assert.Equal(60, t.Data.BalanceOf("senderb", Platform));
        Assert.Equal(40, t.Data.BalanceOf("receiverb", Platform));
    }

    // ------------------------------------------------------------------
    // Control: the balance commit itself failing still reports failure
    // ------------------------------------------------------------------

    [Fact]
    public async Task AddCurrency_BalanceSaveFails_ReportsFailureAndBalanceUnchanged()
    {
        var t = new Harness();
        t.Data.Seed("bailout", Platform, balance: 100);
        t.Data.FailBalanceSaves = true;

        var result = await t.Service.AddCurrencyAsync("bailout", Platform, 50, "repro");

        Assert.False(result);
        Assert.Equal(100, t.Data.BalanceOf("bailout", Platform));
    }
}
