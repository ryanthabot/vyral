using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Currency;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #5: AddCurrencyUngatedAsync / RemoveCurrencyUngatedAsync save the new
/// BALANCE first (SaveUserCurrencyAsync) and only then the CurrencyTransaction
/// audit row, all inside one try whose catch returns false. If the audit-row
/// save throws, the balance has already persisted but the caller is told the
/// operation failed:
///
///   - TransferCurrencyAsync: a receiver credit that reports false though it
///     persisted triggers a "rollback" credit to the sender — points minted
///     out of nothing; a sender debit that reports false though it persisted
///     aborts the transfer with the sender debited and the receiver never
///     credited — points destroyed.
///
/// The adjacent RecordPlatformLedgerDeltaAsync already establishes the right
/// contract for post-balance-save work: never throw, log a warning, and never
/// flip the already-persisted result. These tests pin that same contract for
/// the transaction log: once the balance is saved, an audit-row failure must
/// still report success (balance persisted == caller told the truth), while a
/// genuine balance-save failure must still report failure.
///
/// The fake below is a Wave2TestDataService subclass (the established fake in
/// this suite) with real in-memory UserCurrency rows — cloned on read/write
/// like the Dapper layer, so mutating a returned row before a failing save
/// does not leak into the stored balance — plus switches to make the balance
/// save or the transaction save throw selectively.
/// </summary>
public class CurrencyTransactionLogFailureTests
{
    private const string Platform = "Twitch";

    // ------------------------------------------------------------------
    // Test double
    // ------------------------------------------------------------------

    private sealed class TransactionLogFailureDataService : Wave2TestDataService
    {
        private readonly Dictionary<string, UserCurrency> _rows = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>When set and matching, SaveCurrencyTransactionAsync throws (simulated log failure).</summary>
        public Func<CurrencyTransaction, bool>? FailTransactionWhen { get; set; }

        /// <summary>When true, SaveUserCurrencyAsync throws BEFORE storing (simulated balance-save failure).</summary>
        public bool FailBalanceSave { get; set; }

        private static string Key(string username, string platform) => username + "|" + platform;

        public void Seed(string username, int balance)
            => _rows[Key(username, Platform)] = new UserCurrency
            {
                Username = username,
                Platform = Platform,
                Balance = balance,
                TotalEarned = balance,
            };

        public int BalanceOf(string username)
            => _rows.TryGetValue(Key(username, Platform), out var row) ? row.Balance : 0;

        public override Task<UserCurrency?> GetUserCurrencyAsync(string username, string platform)
            => Task.FromResult(_rows.TryGetValue(Key(username, platform), out var row) ? Clone(row) : null);

        public override Task SaveUserCurrencyAsync(UserCurrency currency)
        {
            if (FailBalanceSave)
            {
                throw new InvalidOperationException("Simulated balance save failure.");
            }

            _rows[Key(currency.Username, currency.Platform)] = Clone(currency);
            return Task.CompletedTask;
        }

        public override Task SaveCurrencyTransactionAsync(CurrencyTransaction transaction)
        {
            if (FailTransactionWhen?.Invoke(transaction) == true)
            {
                throw new InvalidOperationException("Simulated currency transaction log failure.");
            }

            return base.SaveCurrencyTransactionAsync(transaction);
        }

        // Unlinked viewer: no unified-balance redirection and no platform
        // ledger row, which keeps these tests on the plain single-row path.
        public override Task<string?> GetViewerIdAsync(string username, string platform)
            => Task.FromResult<string?>(null);

        public override Task<IEnumerable<LinkedAccount>> GetLinkedAccountsByViewerIdAsync(string viewerId)
            => Task.FromResult<IEnumerable<LinkedAccount>>(Array.Empty<LinkedAccount>());

        private static UserCurrency Clone(UserCurrency c) => new()
        {
            Id = c.Id,
            Username = c.Username,
            Platform = c.Platform,
            Balance = c.Balance,
            TotalEarned = c.TotalEarned,
            TotalSpent = c.TotalSpent,
            LastWatchTimeUpdate = c.LastWatchTimeUpdate,
            LastChatActivityUpdate = c.LastChatActivityUpdate,
            CreatedAt = c.CreatedAt,
            UpdatedAt = c.UpdatedAt,
        };
    }

    private sealed class FakeBoostService : ICurrencyBoostService
    {
        private const string NotImplemented = "Not needed for currency transaction-log tests.";

        public Task<double> GetActiveMultiplierAsync(string? platform = null) => Task.FromResult(1.0);

        public Task<CurrencyBoost> StartBoostAsync(double multiplier, int durationMinutes, string reason, string source = "Manual", string? platform = null) => throw new NotImplementedException(NotImplemented);
        public Task<bool> EndBoostAsync(string boostId) => throw new NotImplementedException(NotImplemented);
        public Task<IEnumerable<CurrencyBoost>> GetActiveBoostsAsync(string? platform = null) => throw new NotImplementedException(NotImplemented);
        public Task<IEnumerable<CurrencyBoost>> GetBoostHistoryAsync(int limit = 50) => throw new NotImplementedException(NotImplemented);
        public Task ExpireBoostsAsync() => throw new NotImplementedException(NotImplemented);
        public Task<CurrencyBoost?> TriggerHypeTrainBoostAsync(string platform, int level) => throw new NotImplementedException(NotImplemented);
    }

    private sealed class FakeLoyaltyTierService : ILoyaltyTierService
    {
        private const string NotImplemented = "Not needed for currency transaction-log tests.";

        public Task<double> GetTierMultiplierAsync(string username, string platform) => Task.FromResult(1.0);

        public Task<IEnumerable<LoyaltyTier>> GetTiersAsync() => throw new NotImplementedException(NotImplemented);
        public Task<LoyaltyTier?> GetUserTierAsync(string username, string platform) => throw new NotImplementedException(NotImplemented);
        public Task<LoyaltyTier?> GetNextTierAsync(string username, string platform) => throw new NotImplementedException(NotImplemented);
        public Task<LoyaltyTier?> EvaluateTierAsync(int totalEarned) => throw new NotImplementedException(NotImplemented);
        public Task SaveTierAsync(LoyaltyTier tier) => throw new NotImplementedException(NotImplemented);
        public Task DeleteTierAsync(string id) => throw new NotImplementedException(NotImplemented);
    }

    private static CurrencyService MakeService(TransactionLogFailureDataService data)
        => new(NullLogger<CurrencyService>.Instance, data, new FakeBoostService(), new FakeLoyaltyTierService());

    // ------------------------------------------------------------------
    // Core bug: transaction-log failure AFTER the balance save must not
    // be reported as a failed add/remove.
    // ------------------------------------------------------------------

    [Fact]
    public async Task AddCurrency_TransactionSaveThrows_ReturnsTrue_BalancePersisted()
    {
        var data = new TransactionLogFailureDataService();
        data.Seed("add_user", 100);
        data.FailTransactionWhen = _ => true;
        var svc = MakeService(data);

        var added = await svc.AddCurrencyAsync("add_user", Platform, 50, "test award");

        // The balance DID persist (+50). Reporting false here is the bug:
        // callers (transfers, spending checks) act on the false and diverge
        // from the stored balance. (Balance asserted first so a failure here
        // proves the balance moved while the result said otherwise.)
        Assert.Equal(150, data.BalanceOf("add_user"));
        Assert.True(added);
    }

    [Fact]
    public async Task RemoveCurrency_TransactionSaveThrows_ReturnsTrue_BalancePersisted()
    {
        var data = new TransactionLogFailureDataService();
        data.Seed("remove_user", 100);
        data.FailTransactionWhen = _ => true;
        var svc = MakeService(data);

        var removed = await svc.RemoveCurrencyAsync("remove_user", Platform, 30, "test spend");

        Assert.Equal(70, data.BalanceOf("remove_user"));
        Assert.True(removed);
    }

    // ------------------------------------------------------------------
    // Concrete harm: transfers must neither mint nor destroy points when
    // the audit-row save fails on either leg.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Transfer_ReceiverCreditTransactionSaveThrows_DoesNotMintPoints()
    {
        var data = new TransactionLogFailureDataService();
        data.Seed("xfer_sender_mint", 100);
        data.Seed("xfer_receiver_mint", 0);
        // Only the receiver's credit loses its audit row. On the buggy code
        // that credit reports false, so the transfer "rolls back" by crediting
        // the sender again — while the receiver keeps the persisted credit.
        data.FailTransactionWhen = t => t.Username == "xfer_receiver_mint";
        var svc = MakeService(data);

        var transferred = await svc.TransferCurrencyAsync(
            "xfer_sender_mint", Platform, "xfer_receiver_mint", Platform, 30);

        Assert.Equal(70, data.BalanceOf("xfer_sender_mint"));
        Assert.Equal(30, data.BalanceOf("xfer_receiver_mint"));
        Assert.True(transferred);
        Assert.Equal(100, data.BalanceOf("xfer_sender_mint") + data.BalanceOf("xfer_receiver_mint"));
    }

    [Fact]
    public async Task Transfer_SenderDebitTransactionSaveThrows_DoesNotDestroyPoints()
    {
        var data = new TransactionLogFailureDataService();
        data.Seed("xfer_sender_destroy", 100);
        data.Seed("xfer_receiver_destroy", 0);
        // Only the sender's debit loses its audit row. On the buggy code that
        // debit reports false, so the transfer aborts: sender debited, receiver
        // never credited.
        data.FailTransactionWhen = t => t.Username == "xfer_sender_destroy";
        var svc = MakeService(data);

        var transferred = await svc.TransferCurrencyAsync(
            "xfer_sender_destroy", Platform, "xfer_receiver_destroy", Platform, 30);

        Assert.Equal(70, data.BalanceOf("xfer_sender_destroy"));
        Assert.Equal(30, data.BalanceOf("xfer_receiver_destroy"));
        Assert.True(transferred);
        Assert.Equal(100, data.BalanceOf("xfer_sender_destroy") + data.BalanceOf("xfer_receiver_destroy"));
    }

    // ------------------------------------------------------------------
    // Guards (pass before and after the fix): a genuine balance-save
    // failure still reports false with no balance change, and the happy
    // path still writes the audit row.
    // ------------------------------------------------------------------

    [Fact]
    public async Task AddCurrency_BalanceSaveThrows_ReturnsFalse_BalanceUnchanged()
    {
        var data = new TransactionLogFailureDataService();
        data.Seed("balance_fail_user", 100);
        data.FailBalanceSave = true;
        var svc = MakeService(data);

        var added = await svc.AddCurrencyAsync("balance_fail_user", Platform, 50, "test award");

        Assert.False(added);
        Assert.Equal(100, data.BalanceOf("balance_fail_user"));
    }

    [Fact]
    public async Task RemoveCurrency_BalanceSaveThrows_ReturnsFalse_BalanceUnchanged()
    {
        var data = new TransactionLogFailureDataService();
        data.Seed("remove_balance_fail_user", 100);
        data.FailBalanceSave = true;
        var svc = MakeService(data);

        var removed = await svc.RemoveCurrencyAsync("remove_balance_fail_user", Platform, 30, "test spend");

        Assert.False(removed);
        Assert.Equal(100, data.BalanceOf("remove_balance_fail_user"));
    }

    [Fact]
    public async Task RemoveCurrency_InsufficientBalance_ReturnsFalse_BalanceUnchanged()
    {
        var data = new TransactionLogFailureDataService();
        data.Seed("insufficient_user", 10);
        var svc = MakeService(data);

        var removed = await svc.RemoveCurrencyAsync("insufficient_user", Platform, 30, "test spend");

        Assert.False(removed);
        Assert.Equal(10, data.BalanceOf("insufficient_user"));
        Assert.Empty(data.Transactions);
    }

    [Fact]
    public async Task AddAndRemove_NonPositiveAmount_ReturnsFalse_BalanceUnchanged()
    {
        var data = new TransactionLogFailureDataService();
        data.Seed("nonpositive_user", 100);
        var svc = MakeService(data);

        Assert.False(await svc.AddCurrencyAsync("nonpositive_user", Platform, 0, "test"));
        Assert.False(await svc.AddCurrencyAsync("nonpositive_user", Platform, -5, "test"));
        Assert.False(await svc.RemoveCurrencyAsync("nonpositive_user", Platform, 0, "test"));
        Assert.False(await svc.RemoveCurrencyAsync("nonpositive_user", Platform, -5, "test"));
        Assert.Equal(100, data.BalanceOf("nonpositive_user"));
        Assert.Empty(data.Transactions);
    }

    [Fact]
    public async Task AddCurrency_TransactionSaveSucceeds_ReturnsTrue_AndLogsTransaction()
    {
        var data = new TransactionLogFailureDataService();
        data.Seed("happy_user", 100);
        var svc = MakeService(data);

        var added = await svc.AddCurrencyAsync("happy_user", Platform, 50, "test award");

        Assert.True(added);
        Assert.Equal(150, data.BalanceOf("happy_user"));
        Assert.Single(data.Transactions);
        Assert.Equal(50, data.Transactions[0].Amount);
    }
}
