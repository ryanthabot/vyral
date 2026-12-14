using System.Reflection;
using Microsoft.Extensions.Logging;
using VyralBot.Core.Services.Currency;
using VyralBot.Data;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #477: two call sites INSIDE CurrencyService discard AddCurrencyAsync's bool.
///
/// 1. TransferCurrencyAsync rollback: when the receiver credit fails, the
///    compensating re-credit to the sender is awaited unchecked. If the
///    rollback also fails (the same DB fault), the sender's debit lands with
///    no credit anywhere and no trace distinguishing "transfer failed,
///    nothing moved" from "sender debited, rollback failed" — the method
///    just returns false. House pattern (#196 CurrencyBankService, #130
///    CurrencyAuctionService): check the compensation result and LogCritical
///    "manual adjustment may be needed" with amounts/names.
///
/// 2. GiveCurrencyToAllAsync: `await AddCurrencyAsync(...); count++;` counts
///    every user unconditionally, so the returned count and the
///    "Gave {Amount} to {Count} users" Information log overstate recipients
///    whenever a credit fails.
///
/// The fake below is a DispatchProxy over IDataService with the real
/// in-memory behaviour CurrencyService touches on add/remove/transfer/give-all
/// paths. Balance saves can be made to throw on chosen 1-based call numbers
/// (a real SaveUserCurrencyAsync fault makes AddCurrencyAsync return false
/// without persisting, exactly the leg these tests stage).
/// </summary>
public class Issue477CurrencyInternalDiscardsTests
{
    private const string Platform = "Twitch";

    // ------------------------------------------------------------------
    // Fake IDataService (DispatchProxy handler)
    // ------------------------------------------------------------------

    public class FakeDataServiceHandler : DispatchProxy
    {
        private readonly Dictionary<string, UserCurrency> _rows =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>1-based SaveUserCurrencyAsync call numbers that should throw.</summary>
        public HashSet<int> FailBalanceSaveOnCalls { get; } = new();

        public int BalanceSaveCalls { get; private set; }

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

                case nameof(IDataService.GetCurrencyUsersPagedAsync):
                {
                    var limit = (int)args![0]!;
                    var offset = (int)args[1]!;
                    var platform = (string?)args[2];
                    var page = _rows.Values
                        .Where(r => platform == null
                            || r.Platform.Equals(platform, StringComparison.OrdinalIgnoreCase))
                        .OrderBy(r => r.Username, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(r => r.Platform, StringComparer.OrdinalIgnoreCase)
                        .Skip(offset)
                        .Take(limit)
                        .Select(Clone)
                        .ToList();
                    return Task.FromResult<IEnumerable<UserCurrency>>(page);
                }

                case nameof(IDataService.SaveUserCurrencyAsync):
                {
                    BalanceSaveCalls++;
                    if (FailBalanceSaveOnCalls.Contains(BalanceSaveCalls))
                    {
                        return Task.FromException(new InvalidOperationException(
                            "Simulated balance-save failure"));
                    }

                    var row = (UserCurrency)args![0]!;
                    _rows[Key(row.Username, row.Platform)] = Clone(row);
                    return Task.CompletedTask;
                }

                case nameof(IDataService.SaveCurrencyTransactionAsync):
                    return Task.CompletedTask;

                case nameof(IDataService.AddPlatformEarningsAsync):
                    return Task.CompletedTask;

                case nameof(IDataService.GetCurrencySettingsAsync):
                    return Task.FromResult<CurrencySetting?>(null);

                default:
                    throw new NotImplementedException(
                        $"Fake IDataService: '{name}' is not needed by these tests.");
            }
        }
    }

    private sealed class CapturingLogger : ILogger<CurrencyService>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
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
            Logger = new CapturingLogger();
            Service = new CurrencyService(
                Logger,
                proxy,
                new StubBoostService(),
                new StubLoyaltyTierService());
        }

        public FakeDataServiceHandler Data { get; }
        public CapturingLogger Logger { get; }
        public CurrencyService Service { get; }
    }

    // ------------------------------------------------------------------
    // 1. Transfer rollback
    //    SaveUserCurrencyAsync call order in a transfer:
    //      1 = sender debit (Remove), 2 = receiver credit (Add),
    //      3 = rollback re-credit to sender (Add)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Transfer_ReceiverCreditAndRollbackBothFail_LogsCriticalManualAdjustment()
    {
        var t = new Harness();
        t.Data.Seed("sender477", Platform, balance: 100);
        t.Data.Seed("receiver477", Platform, balance: 0);
        // Receiver credit (call 2) AND the compensating rollback credit to the
        // sender (call 3) both fail — the same DB fault.
        t.Data.FailBalanceSaveOnCalls.Add(2);
        t.Data.FailBalanceSaveOnCalls.Add(3);

        var result = await t.Service.TransferCurrencyAsync("sender477", Platform, "receiver477", Platform, 40);

        Assert.False(result); // a failed transfer never reports success
        Assert.Equal(60, t.Data.BalanceOf("sender477", Platform)); // debit landed, rollback did not
        Assert.Equal(0, t.Data.BalanceOf("receiver477", Platform));
        // The money-loss must be loudly distinguishable from a clean
        // "nothing moved" failure: a CRITICAL manual-adjustment entry naming
        // the amount and both parties (house pattern, #196/#130).
        Assert.Contains(t.Logger.Entries, e =>
            e.Level == LogLevel.Critical
            && e.Message.Contains("manual adjustment", StringComparison.OrdinalIgnoreCase)
            && e.Message.Contains("sender477", StringComparison.OrdinalIgnoreCase)
            && e.Message.Contains("receiver477", StringComparison.OrdinalIgnoreCase)
            && e.Message.Contains("40"));
    }

    [Fact]
    public async Task Transfer_ReceiverCreditFails_RollbackSucceeds_RestoresSenderWithoutCritical()
    {
        var t = new Harness();
        t.Data.Seed("sender477b", Platform, balance: 100);
        t.Data.Seed("receiver477b", Platform, balance: 0);
        // Only the receiver credit (call 2) fails; the rollback (call 3) lands.
        t.Data.FailBalanceSaveOnCalls.Add(2);

        var result = await t.Service.TransferCurrencyAsync("sender477b", Platform, "receiver477b", Platform, 40);

        Assert.False(result);
        Assert.Equal(100, t.Data.BalanceOf("sender477b", Platform)); // fully restored
        Assert.Equal(0, t.Data.BalanceOf("receiver477b", Platform));
        Assert.DoesNotContain(t.Logger.Entries, e => e.Level == LogLevel.Critical);
    }

    // ------------------------------------------------------------------
    // 2. GiveCurrencyToAll
    //    Paging is ordered by Username, so seeded a/b/c are credited in
    //    that order; each Add is exactly one SaveUserCurrencyAsync call.
    // ------------------------------------------------------------------

    [Fact]
    public async Task GiveCurrencyToAll_OneCreditFails_CountsOnlySuccessfulRecipients()
    {
        var t = new Harness();
        t.Data.Seed("givea477", Platform, balance: 100);
        t.Data.Seed("giveb477", Platform, balance: 100);
        t.Data.Seed("givec477", Platform, balance: 100);
        // Second recipient's credit (save call 2) fails.
        t.Data.FailBalanceSaveOnCalls.Add(2);

        var count = await t.Service.GiveCurrencyToAllAsync(Platform, 10, "bonus477");

        Assert.Equal(110, t.Data.BalanceOf("givea477", Platform));
        Assert.Equal(100, t.Data.BalanceOf("giveb477", Platform)); // credit never landed
        Assert.Equal(110, t.Data.BalanceOf("givec477", Platform));
        // The returned count (and the "Gave ... to N users" log) must only
        // claim the recipients who actually received currency.
        Assert.Equal(2, count);
        Assert.Contains(t.Logger.Entries, e =>
            e.Level == LogLevel.Information
            && e.Message.Contains("Gave 10 currency to 2 users", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GiveCurrencyToAll_AllCreditsSucceed_CountsEveryRecipient()
    {
        var t = new Harness();
        t.Data.Seed("givea477", Platform, balance: 100);
        t.Data.Seed("giveb477", Platform, balance: 100);
        t.Data.Seed("givec477", Platform, balance: 100);

        var count = await t.Service.GiveCurrencyToAllAsync(Platform, 10, "bonus477");

        Assert.Equal(3, count);
        Assert.Equal(110, t.Data.BalanceOf("givea477", Platform));
        Assert.Equal(110, t.Data.BalanceOf("giveb477", Platform));
        Assert.Equal(110, t.Data.BalanceOf("givec477", Platform));
    }
}
