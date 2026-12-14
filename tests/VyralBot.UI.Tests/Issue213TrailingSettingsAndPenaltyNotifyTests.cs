using System.ComponentModel;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Currency;
using VyralBot.Data;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #213 regression tests (held follow-ups from PR #211 / #196 review):
/// 1. Trailing GetSettingsAsync after landed transfer: DepositAsync /
///    WithdrawAsync must use a SINGLE consistent settings snapshot per
///    operation — the pre-transfer read that feeds the penalty/cooldown/
///    cap math. A trailing re-read after the transfer lands can swap
///    values (currency name, penalty, cooldown) mid-operation and is
///    counted here: exactly one GetSettingsAsync per operation, and the
///    success message names the currency from the pre-transfer snapshot.
/// 2. In-place penalty mutation not notifying UI binding:
///    CurrencyService.SaveSettingsAsync sanitizes BankWithdrawalPenalty
///    in place on the caller's settings object (the object bound via
///    Settings.BankWithdrawalPenalty in CurrencyView.xaml). That
///    mutation must raise PropertyChanged("BankWithdrawalPenalty") so
///    the settings UI cannot show a stale out-of-range value.
/// </summary>
public class Issue213TrailingSettingsAndPenaltyNotifyTests
{
    // ------------------------------------------------------------------
    // Fake ICurrencyService whose GetSettingsAsync returns a DIFFERENT
    // snapshot on every call after the first, and counts its calls.
    // First call  = the snapshot the operation must be pinned to.
    // Later calls = the "swapped mid-operation" values.
    // ------------------------------------------------------------------
    private sealed class SnapshotSwappingCurrency : ICurrencyService
    {
        public int GetSettingsCallCount { get; private set; }
        public Dictionary<string, int> Balances { get; } = new(StringComparer.OrdinalIgnoreCase);

        private static string Key(string u, string p) => $"{u}|{p}";
        private int GetSync(string u, string p) => Balances.TryGetValue(Key(u, p), out var b) ? b : 0;

        public Task<CurrencySetting?> GetSettingsAsync()
        {
            GetSettingsCallCount++;
            // First read: the pre-transfer snapshot (10% penalty, OldCoins).
            // Any trailing re-read: everything swapped (90% penalty, NewCoins).
            var settings = GetSettingsCallCount == 1
                ? new CurrencySetting
                {
                    BankEnabled = true,
                    CurrencyName = "OldCoins",
                    BankWithdrawalPenalty = 10.0,
                    BankWithdrawalCooldownMinutes = 0,
                    BankMaxBalance = 1_000_000,
                }
                : new CurrencySetting
                {
                    BankEnabled = true,
                    CurrencyName = "NewCoins",
                    BankWithdrawalPenalty = 90.0,
                    BankWithdrawalCooldownMinutes = 9999,
                    BankMaxBalance = 1_000_000,
                };
            return Task.FromResult<CurrencySetting?>(settings);
        }

        public Task SaveSettingsAsync(CurrencySetting settings) => Task.CompletedTask;
        public Task<int> GetBalanceAsync(string username, string platform) => Task.FromResult(GetSync(username, platform));

        public Task<bool> AddCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Earn")
        {
            // #274: production amount<=0 guard (false, no credit).
            if (amount <= 0)
                return Task.FromResult(false);
            Balances[Key(username, platform)] = GetSync(username, platform) + amount;
            return Task.FromResult(true);
        }

        public Task<bool> RemoveCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Spend")
        {
            if (amount <= 0)
                return Task.FromResult(false); // #274: production guard
            if (GetSync(username, platform) < amount)
                return Task.FromResult(false);
            Balances[Key(username, platform)] = GetSync(username, platform) - amount;
            return Task.FromResult(true);
        }

        private const string NotImplemented = "Not needed for issue #213 tests.";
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

    private sealed class Harness
    {
        public Harness()
        {
            Data = new Wave2TestDataService();
            Currency = new SnapshotSwappingCurrency();
            Bank = new CurrencyBankService(NullLogger<CurrencyBankService>.Instance, Data, Currency);
        }

        public Wave2TestDataService Data { get; }
        public SnapshotSwappingCurrency Currency { get; }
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

    // ==================================================================
    // 1. Single consistent settings snapshot per transfer operation
    // ==================================================================

    [Fact]
    public async Task Deposit_UsesSinglePreTransferSettingsSnapshot_NoTrailingReRead()
    {
        var t = new Harness();
        t.SeedWallet("saver213", 500);
        t.SeedBank("saver213", 1000);

        var result = await t.Bank.DepositAsync("saver213", "Twitch", 100);

        Assert.True(result.Success, result.Message);
        Assert.Equal(400, t.WalletOf("saver213"));
        Assert.Equal(1100, t.BankBalanceOf("saver213"));
        // Exactly one settings read for the whole operation: the trailing
        // post-transfer re-read must not happen (it swaps OldCoins->NewCoins).
        Assert.Equal(1, t.Currency.GetSettingsCallCount);
        Assert.Contains("OldCoins", result.Message);
        Assert.DoesNotContain("NewCoins", result.Message);
    }

    [Fact]
    public async Task Withdraw_UsesSinglePreTransferSettingsSnapshot_NoTrailingReRead()
    {
        var t = new Harness();
        t.SeedBank("saver213", 1000);

        var result = await t.Bank.WithdrawAsync("saver213", "Twitch", 100);

        Assert.True(result.Success, result.Message);
        // Penalty math pinned to the pre-transfer snapshot: 10% of 100 = 10,
        // so exactly 90 lands — never the trailing snapshot's 90% penalty.
        Assert.Equal(90, t.WalletOf("saver213"));
        Assert.Equal(900, t.BankBalanceOf("saver213"));
        Assert.Equal(1, t.Currency.GetSettingsCallCount);
        Assert.Contains("OldCoins", result.Message);
        Assert.DoesNotContain("NewCoins", result.Message);
    }

    // ==================================================================
    // 2. Penalty sanitize must notify bound UI (PropertyChanged)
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

    private static CurrencyService MakeCurrencyService()
    {
        var proxy = DispatchProxy.Create<IDataService, CaptureSettingsHandler>();
        return new CurrencyService(
            NullLogger<CurrencyService>.Instance, proxy,
            new StubBoostService(), new StubLoyaltyTierService());
    }

    [Theory]
    [InlineData(150.0, 100.0)]
    [InlineData(-50.0, 0.0)]
    [InlineData(double.NaN, 0.0)]
    [InlineData(double.PositiveInfinity, 0.0)]
    public async Task SaveSettings_OutOfRangePenalty_RaisesPropertyChanged(double configured, double expected)
    {
        var service = MakeCurrencyService();
        var settings = new CurrencySetting { BankWithdrawalPenalty = configured };

        // The settings object is bound in the UI as Settings.BankWithdrawalPenalty;
        // WPF nested bindings only refresh when it implements INotifyPropertyChanged.
        var notifier = settings as INotifyPropertyChanged;
        Assert.NotNull(notifier);
        var notified = new List<string?>();
        notifier!.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        await service.SaveSettingsAsync(settings);

        Assert.Equal(expected, settings.BankWithdrawalPenalty);
        Assert.Contains(nameof(CurrencySetting.BankWithdrawalPenalty), notified);
    }

    [Fact]
    public async Task SaveSettings_InRangePenalty_RaisesNoSpuriousPropertyChanged()
    {
        var service = MakeCurrencyService();
        var settings = new CurrencySetting { BankWithdrawalPenalty = 10.0 };

        var notifier = settings as INotifyPropertyChanged;
        Assert.NotNull(notifier);
        var notified = new List<string?>();
        notifier!.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        await service.SaveSettingsAsync(settings);

        Assert.Equal(10.0, settings.BankWithdrawalPenalty);
        Assert.DoesNotContain(nameof(CurrencySetting.BankWithdrawalPenalty), notified);
    }
}
