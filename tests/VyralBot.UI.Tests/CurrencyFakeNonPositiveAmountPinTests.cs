using VyralBot.Core.Services.Currency;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #274 pin: production <see cref="CurrencyService"/> rejects a
/// non-positive amount on every balance move — AddCurrencyAsync
/// (CurrencyService.cs:513-517), RemoveCurrencyAsync (:610-614) and
/// TransferCurrencyAsync (:806-810) all return false with no balance
/// change, no Success record and no transaction/audit row. (#253 happened
/// because a test fake accepted the 0 production rejected, hiding the bug
/// until it shipped.)
///
/// Inventory of every ICurrencyService fake in this test project and its
/// amount&lt;=0 shape after #274:
///   production-shaped (in-memory balances, used as the wallet stand-in
///   for the system under test — aligned to production, pinned here):
///   - <see cref="Wave2TestCurrencyService"/> (MarathonWave2Fakes.cs;
///     shared base of Issue162's FaultingBankCurrency, which delegates to
///     it in Normal mode)
///   - <see cref="FakeCurrencyService"/> (ModCommandEngineTests.cs)
///   aligned at the fake definition with the same
///   <c>if (amount &lt;= 0) return Task.FromResult(false);</c> guard as
///   first statement (private nested types, so not directly callable
///   from this file): FaultCurrencyService (CurrencyRefundFaultTests),
///   FaultAuctionCurrency (Issue130GateAndAuctionRefundTests),
///   FakeAuctionCurrency (Issue162BankWithdrawPlaceBidAndGatePinTests),
///   FaultingDepositCurrency (Issue196DepositMirrorAndPenaltyValidationTests),
///   SnapshotSwappingCurrency (Issue213TrailingSettingsAndPenaltyNotifyTests),
///   GateCurrencyService (Issue222RedemptionGateEvictionTests).
///   already faithful before #274: FaithfulGuardCurrencyService
///   (CurrencyZeroCostRedemptionTests) mirrors both production guards.
///   intentional non-production-shaped stub (documented at its
///   definition): <see cref="Wave14CurrencyService"/> throws
///   NotImplementedException for Add/Remove on ANY amount — a loud stub
///   for the read-only leaderboard controller, never a silent success.
///
/// TransferCurrencyAsync and GiveCurrencyToAllAsync throw
/// NotImplementedException in every fake above (loud, not a silent
/// divergence); #274 scope is the Add/Remove amount&lt;=0 guard.
/// </summary>
public class CurrencyFakeNonPositiveAmountPinTests
{
    private const string User = "alice";
    private const string Platform = "Twitch";
    private const int SeedBalance = 100;

    // ================= Wave2TestCurrencyService =================

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-50)]
    public async Task Wave2_AddNonPositive_ReturnsFalseAndChangesNothing(int amount)
    {
        var data = new Wave2TestDataService();
        var currency = new Wave2TestCurrencyService(data);
        currency.Balances[$"{User}|{Platform}"] = SeedBalance;

        Assert.False(await currency.AddCurrencyAsync(User, Platform, amount, "pin"));
        Assert.Equal(SeedBalance, await currency.GetBalanceAsync(User, Platform));
        Assert.Empty(currency.Adds);
        Assert.Empty(data.Transactions);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-50)]
    public async Task Wave2_RemoveNonPositive_ReturnsFalseAndChangesNothing(int amount)
    {
        var data = new Wave2TestDataService();
        var currency = new Wave2TestCurrencyService(data);
        currency.Balances[$"{User}|{Platform}"] = SeedBalance;

        Assert.False(await currency.RemoveCurrencyAsync(User, Platform, amount, "pin"));
        Assert.Equal(SeedBalance, await currency.GetBalanceAsync(User, Platform));
        Assert.Empty(currency.Removes);
        Assert.Empty(data.Transactions);
    }

    [Fact]
    public async Task Wave2_PositiveAddRemove_StillWork()
    {
        var data = new Wave2TestDataService();
        var currency = new Wave2TestCurrencyService(data);
        currency.Balances[$"{User}|{Platform}"] = SeedBalance;

        Assert.True(await currency.AddCurrencyAsync(User, Platform, 10, "pin"));
        Assert.True(await currency.RemoveCurrencyAsync(User, Platform, 30, "pin"));
        Assert.Equal(80, await currency.GetBalanceAsync(User, Platform));
        Assert.Single(currency.Adds);
        Assert.Single(currency.Removes);
        Assert.Equal(2, data.Transactions.Count);
    }

    // ================= FakeCurrencyService =================

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-50)]
    public async Task Fake_AddNonPositive_ReturnsFalseAndChangesNothing(int amount)
    {
        var currency = new FakeCurrencyService();
        currency.Balances[$"{User}|{Platform}"] = SeedBalance;

        Assert.False(await currency.AddCurrencyAsync(User, Platform, amount, "pin"));
        Assert.Equal(SeedBalance, await currency.GetBalanceAsync(User, Platform));
        Assert.Empty(currency.Adds);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-50)]
    public async Task Fake_RemoveNonPositive_ReturnsFalseAndChangesNothing(int amount)
    {
        var currency = new FakeCurrencyService();
        currency.Balances[$"{User}|{Platform}"] = SeedBalance;

        Assert.False(await currency.RemoveCurrencyAsync(User, Platform, amount, "pin"));
        Assert.Equal(SeedBalance, await currency.GetBalanceAsync(User, Platform));
        Assert.Empty(currency.Removes);
    }

    [Fact]
    public async Task Fake_PositiveAddRemove_StillWork()
    {
        var currency = new FakeCurrencyService();
        currency.Balances[$"{User}|{Platform}"] = SeedBalance;

        Assert.True(await currency.AddCurrencyAsync(User, Platform, 10, "pin"));
        Assert.True(await currency.RemoveCurrencyAsync(User, Platform, 30, "pin"));
        Assert.Equal(80, await currency.GetBalanceAsync(User, Platform));
        Assert.Single(currency.Adds);
        Assert.Single(currency.Removes);
    }

    // ================= Wave14CurrencyService (intentional throw stub) =================

    [Fact]
    public async Task Wave14_AddRemove_ThrowNotImplemented_ByDesign()
    {
        // Intentional divergence, pinned: the read-only leaderboard stub
        // throws on any amount instead of returning production's false.
        // No SUT in the wave-14 tests calls these members.
        ICurrencyService currency = new Wave14CurrencyService();

        await Assert.ThrowsAsync<NotImplementedException>(
            () => currency.AddCurrencyAsync(User, Platform, 0, "pin"));
        await Assert.ThrowsAsync<NotImplementedException>(
            () => currency.RemoveCurrencyAsync(User, Platform, -50, "pin"));
    }
}
