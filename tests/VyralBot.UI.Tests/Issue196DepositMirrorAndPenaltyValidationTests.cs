using System.Collections;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Currency;
using VyralBot.Data;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #196 regression tests (held follow-ups from PR #186 review):
/// 1. DepositAsync mirror of the #162 WithdrawAsync fix: both legs are
///    checked. A wallet-debit fault (false or throw) must report failure
///    with no bank credit; a bank-credit save fault after the debit landed
///    must refund the wallet (checked bool + catch), report failure never
///    success, log CRITICAL when the refund itself cannot land, and stay
///    retryable.
/// 2. BankWithdrawalPenalty percent validation at the config read seam
///    (<see cref="CurrencyBankService.GetBankSettingsAsync"/>): finite
///    values clamp to [0, 100]; non-finite values (NaN / ±Infinity, the
///    "non-numeric" case reachable from a corrupted DB row) fall back to
///    the 0 default. A negative penalty must never mint points (net
///    credit larger than the bank deduction).
/// </summary>
/// <remarks>
/// Runs in <see cref="CurrencyGateCollectionDefinition"/> (#290): these
/// tests assert the process-wide static bank gate for their viewer is
/// balanced, so no parallel collection may pin the same gate (or sweep
/// the map) mid-assertion. The viewer is also class-unique ("saver196",
/// not the shared "saver" Issue162/Issue213 used) so the gate key itself
/// can never collide with another class's.
/// </remarks>
[Collection(CurrencyGateCollectionDefinition.Name)]
public class Issue196DepositMirrorAndPenaltyValidationTests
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

    public enum OpMode { Normal, ReturnFalse, Throw }

    private sealed class FaultingDepositCurrency : ICurrencyService
    {
        private readonly Wave2TestDataService _data;

        public FaultingDepositCurrency(Wave2TestDataService data) => _data = data;

        public CurrencySetting Settings { get; set; } = new() { BankEnabled = true };

        public Dictionary<string, int> Balances { get; } = new(StringComparer.OrdinalIgnoreCase);
        public OpMode AddMode { get; set; } = OpMode.Normal;
        public OpMode RemoveMode { get; set; } = OpMode.Normal;

        private static string Key(string u, string p) => $"{u}|{p}";
        private int GetSync(string u, string p) => Balances.TryGetValue(Key(u, p), out var b) ? b : 0;

        public Task<int> GetBalanceAsync(string username, string platform) => Task.FromResult(GetSync(username, platform));
        public Task<CurrencySetting?> GetSettingsAsync() => Task.FromResult<CurrencySetting?>(Settings);
        public Task SaveSettingsAsync(CurrencySetting settings) { Settings = settings; return Task.CompletedTask; }

        public Task<bool> AddCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Earn")
        {
            // #274: production amount<=0 guard first (false, no credit/record;
            // precedes fault injection, as production precedes DB work).
            if (amount <= 0)
                return Task.FromResult(false);
            if (AddMode == OpMode.ReturnFalse)
                return Task.FromResult(false); // real service: DB fault -> false, no credit, no throw
            if (AddMode == OpMode.Throw)
                throw new InvalidOperationException("Injected wallet-credit fault (issue #196 test).");

            var before = GetSync(username, platform);
            Balances[Key(username, platform)] = before + amount;
            _data.Transactions.Add(new CurrencyTransaction
            {
                Username = username, Platform = platform, Amount = amount,
                TransactionType = transactionType, Reason = reason,
                BalanceBefore = before, BalanceAfter = before + amount, Timestamp = DateTime.UtcNow
            });
            return Task.FromResult(true);
        }

        public Task<bool> RemoveCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Spend")
        {
            if (amount <= 0)
                return Task.FromResult(false); // #274: production guard, before fault injection
            if (RemoveMode == OpMode.Throw)
                throw new InvalidOperationException("Injected wallet-debit fault (issue #196 test).");
            if (RemoveMode == OpMode.ReturnFalse || GetSync(username, platform) < amount)
                return Task.FromResult(false);

            var before = GetSync(username, platform);
            Balances[Key(username, platform)] = before - amount;
            _data.Transactions.Add(new CurrencyTransaction
            {
                Username = username, Platform = platform, Amount = -amount,
                TransactionType = transactionType, Reason = reason,
                BalanceBefore = before, BalanceAfter = before - amount, Timestamp = DateTime.UtcNow
            });
            return Task.FromResult(true);
        }

        private const string NotImplemented = "Not needed for issue #196 tests.";
        public Task<IEnumerable<UserCurrency>> GetAllBalancesAsync(string username) => throw new NotImplementedException(NotImplemented);
        public Task<bool> TransferCurrencyAsync(string fromUsername, string fromPlatform, string toUsername, string toPlatform, int amount) => throw new NotImplementedException(NotImplemented);
        public Task<IEnumerable<UserCurrency>> GetLeaderboardAsync(int limit = 10, string? platform = null) => throw new NotImplementedException(NotImplemented);
        public Task<IEnumerable<CurrencyTransaction>> GetTransactionHistoryAsync(string username, string? platform = null, int limit = 50) => throw new NotImplementedException(NotImplemented);
        public Task AwardChatActivityAsync(string username, string platform, string? channelId = null) => throw new NotImplementedException(NotImplemented);
        public Task AwardWatchTimeAsync(string username, string platform) => throw new NotImplementedException(NotImplemented);
        public Task AwardEventBonusAsync(string username, string platform, string eventType, int multiplier = 1) => throw new NotImplementedException(NotImplemented);
        public Task<(bool Success, int Amount, int Streak, string Message)> ClaimDailyBonusAsync(string username, string platform) => throw new NotImplementedException(NotImplemented);
        public Task AwardFirstChatBonusAsync(string username, string platform) => throw new NotImplementedException(NotImplemented);
        public Task<double> GetEffectiveMultiplierAsync(string username, string platform, bool isSubscriber = false, bool isVip = false, bool isModerator = false) => throw new NotImplementedException(NotImplemented);
        public Task<int> GiveCurrencyToAllAsync(string platform, int amount, string reason) => throw new NotImplementedException(NotImplemented);
        public Task<EconomyStats> GetEconomyStatsAsync() => throw new NotImplementedException(NotImplemented);
        public Task ConsolidateViewerBalancesAsync(string viewerId) => throw new NotImplementedException(NotImplemented);
        public Task<IReadOnlyList<(string Platform, long Earned, long Spent)>> GetPerPlatformEarningsAsync(string viewerId) => throw new NotImplementedException(NotImplemented);
    }

    private sealed class FaultingDepositData : Wave2TestDataService
    {
        public int BankSaveCalls { get; private set; }
        public HashSet<int> ThrowOnBankSaveCalls { get; } = new();

        public override Task SaveUserBankAccountAsync(UserBankAccount account)
        {
            var call = ++BankSaveCalls;
            if (ThrowOnBankSaveCalls.Contains(call))
                throw new InvalidOperationException($"Injected bank-save fault on call {call} (issue #196 test).");
            return base.SaveUserBankAccountAsync(account);
        }
    }

    private sealed class Harness
    {
        public Harness()
        {
            Data = new FaultingDepositData();
            Currency = new FaultingDepositCurrency(Data);
            Logger = new CapturingLogger<CurrencyBankService>();
            Bank = new CurrencyBankService(Logger, Data, Currency);
        }

        public FaultingDepositData Data { get; }
        public FaultingDepositCurrency Currency { get; }
        public CapturingLogger<CurrencyBankService> Logger { get; }
        public CurrencyBankService Bank { get; }

        public void SeedWallet(string username, int balance)
            => Currency.Balances[username + "|Twitch"] = balance;

        public void SeedBank(string username, int balance)
            => Data.BankAccounts[username + "|Twitch"] = new UserBankAccount
            {
                Username = username, Platform = "Twitch", BankBalance = balance
            };

        public int BankBalanceOf(string username) => Data.BankAccounts[username + "|Twitch"].BankBalance;
        public int WalletOf(string username)
            => Currency.Balances.TryGetValue(username + "|Twitch", out var b) ? b : 0;
    }

    private static void AssertCritical(CapturingLogger<CurrencyBankService> logger, string fragment)
        => Assert.Contains(logger.Entries, e =>
            (e.Level == LogLevel.Critical || e.Message.Contains("CRITICAL"))
            && e.Message.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    private static void AssertBankGateBalanced(string username, string platform)
    {
        var map = (IDictionary)typeof(CurrencyBankService)
            .GetField("_bankAccountGates", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var key = $"{username.ToLowerInvariant()}:{platform.ToLowerInvariant()}";
        Assert.True(map.Contains(key), $"gate holder for {key} missing");
        var holder = map[key]!;
        var refCount = (int)holder.GetType().GetField("RefCount", BindingFlags.Public | BindingFlags.Instance)!.GetValue(holder)!;
        var semaphore = (SemaphoreSlim)holder.GetType().GetProperty("Semaphore")!.GetValue(holder)!;
        Assert.Equal(0, refCount);
        Assert.Equal(1, semaphore.CurrentCount);
    }

    // ==================================================================
    // 1. DepositAsync: both legs fault-injected
    // ==================================================================

    [Fact]
    public async Task Deposit_HappyPath_DebitsWalletAndCreditsBank()
    {
        var t = new Harness();
        t.SeedWallet("saver196", 500);
        t.SeedBank("saver196", 1000);

        var result = await t.Bank.DepositAsync("saver196", "Twitch", 100);

        Assert.True(result.Success, result.Message);
        Assert.Equal(400, t.WalletOf("saver196"));
        Assert.Equal(1100, t.BankBalanceOf("saver196"));
        Assert.Equal(100, t.Data.BankAccounts["saver196|Twitch"].TotalDeposited);
        AssertBankGateBalanced("saver196", "Twitch");
    }

    [Fact]
    public async Task Deposit_WhenWalletDebitReturnsFalse_NoBankCreditAndNeverSuccess()
    {
        var t = new Harness();
        t.SeedWallet("saver196", 500);
        t.SeedBank("saver196", 1000);
        t.Currency.RemoveMode = OpMode.ReturnFalse;

        var result = await t.Bank.DepositAsync("saver196", "Twitch", 100);

        Assert.False(result.Success, result.Message);
        Assert.Equal(500, t.WalletOf("saver196"));
        Assert.Equal(1000, t.BankBalanceOf("saver196"));
        Assert.DoesNotContain(t.Data.Transactions, tx => tx.TransactionType == "BankDeposit");
        AssertBankGateBalanced("saver196", "Twitch");
    }

    [Fact]
    public async Task Deposit_WhenWalletDebitThrows_NoBankCreditNeverSuccessAndRetrySucceeds()
    {
        var t = new Harness();
        t.SeedWallet("saver196", 500);
        t.SeedBank("saver196", 1000);
        t.Currency.RemoveMode = OpMode.Throw;

        var result = await t.Bank.DepositAsync("saver196", "Twitch", 100);

        Assert.False(result.Success, result.Message);
        Assert.Equal(500, t.WalletOf("saver196"));
        Assert.Equal(1000, t.BankBalanceOf("saver196"));
        Assert.DoesNotContain(t.Data.Transactions, tx => tx.TransactionType == "BankDeposit");
        AssertBankGateBalanced("saver196", "Twitch");

        t.Currency.RemoveMode = OpMode.Normal;
        var retry = await t.Bank.DepositAsync("saver196", "Twitch", 100);
        Assert.True(retry.Success, retry.Message);
        Assert.Equal(400, t.WalletOf("saver196"));
        Assert.Equal(1100, t.BankBalanceOf("saver196"));
        AssertBankGateBalanced("saver196", "Twitch");
    }

    [Fact]
    public async Task Deposit_WhenBankCreditSaveThrows_WalletIsRefundedAndRetrySucceeds()
    {
        var t = new Harness();
        t.SeedWallet("saver196", 500);
        t.SeedBank("saver196", 1000);
        t.Data.ThrowOnBankSaveCalls.Add(1); // the bank-credit save itself faults (account pre-seeded: no create-save)

        var result = await t.Bank.DepositAsync("saver196", "Twitch", 100);

        Assert.False(result.Success, result.Message);
        Assert.Equal(500, t.WalletOf("saver196"));   // debit refunded — points not destroyed
        Assert.Equal(1000, t.BankBalanceOf("saver196"));
        Assert.Equal(0, t.Data.BankAccounts["saver196|Twitch"].TotalDeposited);
        Assert.Contains(t.Logger.Entries, e => e.Level >= LogLevel.Error);
        AssertBankGateBalanced("saver196", "Twitch");

        t.Data.ThrowOnBankSaveCalls.Clear();
        var retry = await t.Bank.DepositAsync("saver196", "Twitch", 100);
        Assert.True(retry.Success, retry.Message);
        Assert.Equal(400, t.WalletOf("saver196"));
        Assert.Equal(1100, t.BankBalanceOf("saver196"));
        AssertBankGateBalanced("saver196", "Twitch");
    }

    [Theory]
    [InlineData(OpMode.ReturnFalse)]
    [InlineData(OpMode.Throw)]
    public async Task Deposit_WhenBankCreditSaveThrowsAndRefundFails_CriticalLogAndNeverSuccess(OpMode refundMode)
    {
        var t = new Harness();
        t.SeedWallet("saver196", 500);
        t.SeedBank("saver196", 1000);
        t.Data.ThrowOnBankSaveCalls.Add(1);
        t.Currency.AddMode = refundMode; // the wallet refund cannot land

        var result = await t.Bank.DepositAsync("saver196", "Twitch", 100);

        Assert.False(result.Success, result.Message);
        Assert.Equal(400, t.WalletOf("saver196"));   // debit landed, refund did not — CRITICAL/manual case
        Assert.Equal(1000, t.BankBalanceOf("saver196"));
        Assert.Equal(0, t.Data.BankAccounts["saver196|Twitch"].TotalDeposited);
        AssertCritical(t.Logger, "refund");
        AssertBankGateBalanced("saver196", "Twitch");
    }

    // ==================================================================
    // 2. Penalty-percent validation at the read seam
    // ==================================================================

    public static IEnumerable<object[]> PenaltyBoundaryCases()
    {
        yield return new object[] { -50.0, 0.0 };                 // negative clamps to 0 (never mints)
        yield return new object[] { -0.001, 0.0 };
        yield return new object[] { 0.0, 0.0 };                  // lower boundary unchanged
        yield return new object[] { 10.0, 10.0 };                // in-range unchanged
        yield return new object[] { 100.0, 100.0 };              // upper boundary unchanged
        yield return new object[] { 100.001, 100.0 };            // over-range clamps to 100
        yield return new object[] { 150.0, 100.0 };
        yield return new object[] { double.NaN, 0.0 };           // non-numeric -> default 0
        yield return new object[] { double.PositiveInfinity, 0.0 };
        yield return new object[] { double.NegativeInfinity, 0.0 };
    }

    [Theory]
    [MemberData(nameof(PenaltyBoundaryCases))]
    public async Task GetBankSettings_PenaltyPercent_IsValidated(double configured, double expected)
    {
        var t = new Harness();
        t.Currency.Settings.BankWithdrawalPenalty = configured;

        var bankSettings = await t.Bank.GetBankSettingsAsync();

        Assert.Equal(expected, bankSettings.WithdrawalPenaltyPercent);
        Assert.True(double.IsFinite(bankSettings.WithdrawalPenaltyPercent));
    }

    [Fact]
    public async Task Withdraw_NegativePenaltyPercent_NeverMintsPoints()
    {
        var t = new Harness();
        t.Currency.Settings.BankWithdrawalPenalty = -50.0;
        t.SeedBank("saver196", 1000);

        var result = await t.Bank.WithdrawAsync("saver196", "Twitch", 100);

        Assert.True(result.Success, result.Message);
        // Clamped to a 0% penalty: exactly the withdrawn 100 lands in the
        // wallet — pre-validation this credited 150 (50 minted from nothing).
        Assert.Equal(100, t.WalletOf("saver196"));
        Assert.Equal(900, t.BankBalanceOf("saver196"));
    }

    [Fact]
    public async Task Withdraw_PenaltyPercentOver100_IsCappedAtFullPenalty()
    {
        var t = new Harness();
        t.Currency.Settings.BankWithdrawalPenalty = 150.0;
        t.SeedBank("saver196", 1000);

        var result = await t.Bank.WithdrawAsync("saver196", "Twitch", 100);

        Assert.True(result.Success, result.Message);
        Assert.Equal(0, t.WalletOf("saver196"));       // 100% penalty consumes the withdrawal
        Assert.Equal(900, t.BankBalanceOf("saver196"));
        Assert.Contains("100", result.Message);     // penalty reported is the capped 100, not 150
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task Withdraw_NonFinitePenaltyPercent_FallsBackToNoPenalty(double configured)
    {
        var t = new Harness();
        t.Currency.Settings.BankWithdrawalPenalty = configured;
        t.SeedBank("saver196", 1000);

        var result = await t.Bank.WithdrawAsync("saver196", "Twitch", 100);

        Assert.True(result.Success, result.Message);
        Assert.Equal(100, t.WalletOf("saver196"));     // default 0% penalty
        Assert.Equal(900, t.BankBalanceOf("saver196"));
    }

    // ==================================================================
    // 2b. Penalty-percent validation at the write seam
    //     (CurrencyService.SaveSettingsAsync sanitizes before persisting)
    // ==================================================================

    private class CaptureSettingsHandler : DispatchProxy
    {
        public CurrencySetting? Saved { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IDataService.SaveCurrencySettingsAsync))
            {
                Saved = (CurrencySetting)args![0]!;
                return Task.CompletedTask;
            }

            var returnType = targetMethod!.ReturnType;
            if (returnType == typeof(Task))
                return Task.CompletedTask;
            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var resultType = returnType.GetGenericArguments()[0];
                var defaultValue = resultType.IsValueType ? Activator.CreateInstance(resultType) : null;
                return typeof(Task).GetMethod(nameof(Task.FromResult))!
                    .MakeGenericMethod(resultType).Invoke(null, new[] { defaultValue });
            }
            throw new NotImplementedException(targetMethod.Name);
        }
    }

    private sealed class StubBoostService : ICurrencyBoostService
    {
        public Task<double> GetActiveMultiplierAsync(string? platform = null) => Task.FromResult(1.0);
        public Task<CurrencyBoost> StartBoostAsync(double multiplier, int durationMinutes, string reason, string source = "Manual", string? platform = null) => throw new NotImplementedException();
        public Task<bool> EndBoostAsync(string boostId) => throw new NotImplementedException();
        public Task<IEnumerable<CurrencyBoost>> GetActiveBoostsAsync(string? platform = null) => throw new NotImplementedException();
        public Task<IEnumerable<CurrencyBoost>> GetBoostHistoryAsync(int limit = 50) => throw new NotImplementedException();
        public Task<CurrencyBoost?> TriggerHypeTrainBoostAsync(string platform, int level) => throw new NotImplementedException();
        public Task ExpireBoostsAsync() => throw new NotImplementedException();
    }

    private sealed class StubLoyaltyTierService : ILoyaltyTierService
    {
        public Task<double> GetTierMultiplierAsync(string username, string platform) => Task.FromResult(1.0);
        public Task<IEnumerable<LoyaltyTier>> GetTiersAsync() => throw new NotImplementedException();
        public Task<LoyaltyTier?> GetTierAsync(string id) => throw new NotImplementedException();
        public Task<LoyaltyTier?> GetUserTierAsync(string username, string platform) => throw new NotImplementedException();
        public Task<LoyaltyTier?> GetNextTierAsync(string username, string platform) => throw new NotImplementedException();
        public Task<LoyaltyTier?> EvaluateTierAsync(int totalEarned) => throw new NotImplementedException();
        public Task SaveTierAsync(LoyaltyTier tier) => throw new NotImplementedException();
        public Task DeleteTierAsync(string id) => throw new NotImplementedException();
    }

    [Theory]
    [MemberData(nameof(PenaltyBoundaryCases))]
    public async Task SaveSettings_PenaltyPercent_IsSanitizedBeforePersist(double configured, double expected)
    {
        var proxy = DispatchProxy.Create<IDataService, CaptureSettingsHandler>();
        var handler = (CaptureSettingsHandler)(object)proxy;
        var service = new CurrencyService(
            NullLogger<CurrencyService>.Instance, proxy,
            new StubBoostService(), new StubLoyaltyTierService());

        var settings = new CurrencySetting { BankWithdrawalPenalty = configured };
        await service.SaveSettingsAsync(settings);

        Assert.NotNull(handler.Saved);
        Assert.Equal(expected, handler.Saved!.BankWithdrawalPenalty); // persisted value corrected
        Assert.Equal(expected, settings.BankWithdrawalPenalty);       // caller's object corrected in place
    }
}
