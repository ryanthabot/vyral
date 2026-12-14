using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Currency;
using VyralBot.Data;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #456 reproduction: every <see cref="CurrencyGameService"/> payout site
/// discards the bool from <see cref="ICurrencyService.AddCurrencyAsync"/>
/// (which reports failure by <c>false</c> and never throws) and announces the
/// win anyway. Worst case is the duel: the loser debit is checked, then the
/// winner credit at CurrencyGameService.cs:238 is awaited unchecked and the
/// win is announced at :243-244 — a failed credit destroys escrowed points
/// while chat claims the winner won. The same unchecked shape sits at the
/// slots win (:155), roulette win (:470) and heist winner shares (:412).
/// The slots/roulette loss debits share the shape (announced loss the balance
/// never paid) and are pinned here too.
///
/// The fakes are production-shaped (#274): amount &lt;= 0 is rejected with
/// <c>false</c> before anything is recorded, exactly like CurrencyService.
/// Fault injection fails the next Add attempt(s) by returning false without
/// crediting — the transient-DB-fault shape the real service reports.
/// </summary>
public class CurrencyGamePayoutFailure456Tests
{
    private const string Platform = "Twitch";
    private const int SeedBalance = 1000;
    private const int Bet = 100;

    // ---------- fakes ----------

    private sealed class GameDataService : Wave2TestDataService, IDataService
    {
        public new Task<CurrencyGameSetting?> GetCurrencyGameSettingAsync(string gameType)
            => Task.FromResult<CurrencyGameSetting?>(new CurrencyGameSetting
            {
                GameType = gameType,
                IsEnabled = true,
                MinBet = 1,
                MaxBet = 100000,
                CooldownSeconds = 0,
            });
    }

    private sealed class GameFaultCurrency : ICurrencyService
    {
        public Dictionary<string, int> Balances { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Fail this many upcoming Add attempts (after the guard).</summary>
        public int FailNextAdds { get; set; }
        public bool FailAllAdds { get; set; }
        public bool FailRemoves { get; set; }

        public List<(string Username, string Platform, int Amount, bool Success, string TransactionType)> AttemptedAdds { get; } = new();
        public List<(string Username, string Platform, int Amount, bool Success, string TransactionType)> AttemptedRemoves { get; } = new();

        public void ResetAttempts()
        {
            AttemptedAdds.Clear();
            AttemptedRemoves.Clear();
        }

        public void Seed(string username, int balance) => Balances[$"{username}|{Platform}"] = balance;

        public int BalanceOf(string username)
            => Balances.TryGetValue($"{username}|{Platform}", out var b) ? b : 0;

        private static string Key(string u, string p) => $"{u}|{p}";
        private int GetSync(string u, string p) => Balances.TryGetValue(Key(u, p), out var b) ? b : 0;

        public Task<int> GetBalanceAsync(string username, string platform) => Task.FromResult(GetSync(username, platform));

        public Task<bool> AddCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Earn")
        {
            if (amount <= 0) return Task.FromResult(false); // production guard first (#274)
            var fail = FailAllAdds;
            if (!fail && FailNextAdds > 0) { FailNextAdds--; fail = true; }
            AttemptedAdds.Add((username, platform, amount, !fail, transactionType));
            if (fail) return Task.FromResult(false); // transient DB fault: no credit, no throw
            Balances[Key(username, platform)] = GetSync(username, platform) + amount;
            return Task.FromResult(true);
        }

        public Task<bool> RemoveCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Spend")
        {
            if (amount <= 0) return Task.FromResult(false); // production guard first (#274)
            var fail = FailRemoves || GetSync(username, platform) < amount;
            AttemptedRemoves.Add((username, platform, amount, !fail, transactionType));
            if (fail) return Task.FromResult(false);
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

    private static CurrencyGameService CreateService(GameFaultCurrency currency)
        => new(NullLogger<CurrencyGameService>.Instance, new GameDataService(), currency);

    // ---------- duel: failed winner credit must refund the loser, never announce a win ----------

    [Fact]
    public async Task Duel_WhenWinnerCreditFails_LoserStakeIsRefundedAndWinIsNotAnnounced()
    {
        var currency = new GameFaultCurrency();
        currency.Seed("alice", SeedBalance);
        currency.Seed("bob", SeedBalance);
        using var service = CreateService(currency);

        var challenge = await service.InitiateDuelAsync("alice", Platform, "bob", Bet);
        Assert.Contains("challenges", challenge);

        // The winner credit (first Add) fails; any later Add (the refund) succeeds.
        currency.FailNextAdds = 1;
        var result = await service.AcceptDuelAsync("bob", Platform);

        Assert.False(result.Won,
            $"Duel announced a win although the winner credit failed: {result.Message}");
        Assert.DoesNotContain("defeated", result.Message);
        // Loser stake refunded, winner never credited: no points destroyed.
        Assert.Equal(2 * SeedBalance,
            currency.BalanceOf("alice") + currency.BalanceOf("bob"));
        // A refund Add to the loser was attempted after the failed winner credit.
        Assert.True(currency.AttemptedAdds.Count >= 2,
            $"Expected winner-credit + loser-refund attempts, saw {currency.AttemptedAdds.Count}");
        Assert.False(currency.AttemptedAdds[0].Success);
        Assert.True(currency.AttemptedAdds[1].Success);
        Assert.NotEqual(currency.AttemptedAdds[0].Username, currency.AttemptedAdds[1].Username);
    }

    [Fact]
    public async Task Duel_WhenWinnerCreditAndRefundFail_WinIsNotAnnounced()
    {
        var currency = new GameFaultCurrency();
        currency.Seed("alice", SeedBalance);
        currency.Seed("bob", SeedBalance);
        using var service = CreateService(currency);

        await service.InitiateDuelAsync("alice", Platform, "bob", Bet);
        currency.FailAllAdds = true; // credit and refund both fail
        var result = await service.AcceptDuelAsync("bob", Platform);

        Assert.False(result.Won,
            $"Duel announced a win although the winner credit failed: {result.Message}");
        Assert.DoesNotContain("defeated", result.Message);
        // The refund was still attempted (second Add) even though it also failed.
        Assert.True(currency.AttemptedAdds.Count >= 2,
            $"Expected winner-credit + loser-refund attempts, saw {currency.AttemptedAdds.Count}");
    }

    // ---------- slots: failed win payout must not be announced as a paid win ----------

    [Fact]
    public async Task Slots_WhenWinPayoutFails_WinIsNotAnnouncedAsPaid()
    {
        var currency = new GameFaultCurrency();
        using var service = CreateService(currency);
        var sawFailedPayout = false;

        // A win roll is ~44% per spin; 40 spins make "never rolled" ~1e-10.
        for (var attempt = 0; attempt < 40 && !sawFailedPayout; attempt++)
        {
            currency.Seed("alice", SeedBalance);
            currency.ResetAttempts();
            currency.FailNextAdds = 1;

            var result = await service.PlaySlotsAsync("alice", Platform, Bet);

            if (currency.AttemptedAdds.Any(a => !a.Success))
            {
                sawFailedPayout = true;
                Assert.False(result.Won,
                    $"Slots announced a paid win although the payout failed: {result.Message}");
                Assert.Equal(0, result.AmountChange);
                Assert.Equal(SeedBalance, currency.BalanceOf("alice")); // nothing credited
            }
            else if (result.Won)
            {
                Assert.Equal(SeedBalance + result.AmountChange, currency.BalanceOf("alice"));
            }
        }

        Assert.True(sawFailedPayout, "No winning spin exercised the failed payout (test is vacuous).");
    }

    [Fact]
    public async Task Slots_WhenLossDebitFails_LossIsNotAnnouncedAsCharged()
    {
        var currency = new GameFaultCurrency();
        using var service = CreateService(currency);
        var sawFailedDebit = false;

        for (var attempt = 0; attempt < 40 && !sawFailedDebit; attempt++)
        {
            currency.Seed("alice", SeedBalance);
            currency.ResetAttempts();
            currency.FailRemoves = true;

            var result = await service.PlaySlotsAsync("alice", Platform, Bet);

            if (currency.AttemptedRemoves.Any(r => !r.Success && r.Amount == Bet))
            {
                sawFailedDebit = true;
                Assert.True(result.AmountChange == 0,
                    $"Slots reported a charged loss although the debit failed: {result.Message}");
                Assert.Equal(SeedBalance, currency.BalanceOf("alice"));
            }
        }

        Assert.True(sawFailedDebit, "No losing spin exercised the failed debit (test is vacuous).");
    }

    // ---------- roulette: failed win payout must not be announced as a paid win ----------

    [Fact]
    public async Task Roulette_WhenWinPayoutFails_WinIsNotAnnouncedAsPaid()
    {
        var currency = new GameFaultCurrency();
        using var service = CreateService(currency);
        var sawFailedPayout = false;

        // Red wins 18/37 per spin; 40 spins make "never rolled" ~1e-12.
        for (var attempt = 0; attempt < 40 && !sawFailedPayout; attempt++)
        {
            currency.Seed("alice", SeedBalance);
            currency.ResetAttempts();
            currency.FailNextAdds = 1;

            var result = await service.PlayRouletteAsync("alice", Platform, Bet, "red");

            if (currency.AttemptedAdds.Any(a => !a.Success))
            {
                sawFailedPayout = true;
                Assert.False(result.Won,
                    $"Roulette announced a paid win although the payout failed: {result.Message}");
                Assert.Equal(0, result.AmountChange);
                Assert.Equal(SeedBalance, currency.BalanceOf("alice")); // nothing credited
            }
            else if (result.Won)
            {
                Assert.Equal(SeedBalance + result.AmountChange, currency.BalanceOf("alice"));
            }
        }

        Assert.True(sawFailedPayout, "No winning spin exercised the failed payout (test is vacuous).");
    }

    [Fact]
    public async Task Roulette_WhenLossDebitFails_LossIsNotAnnouncedAsCharged()
    {
        var currency = new GameFaultCurrency();
        using var service = CreateService(currency);
        var sawFailedDebit = false;

        for (var attempt = 0; attempt < 40 && !sawFailedDebit; attempt++)
        {
            currency.Seed("alice", SeedBalance);
            currency.ResetAttempts();
            currency.FailRemoves = true;

            var result = await service.PlayRouletteAsync("alice", Platform, Bet, "red");

            if (currency.AttemptedRemoves.Any(r => !r.Success && r.Amount == Bet))
            {
                sawFailedDebit = true;
                Assert.True(result.AmountChange == 0,
                    $"Roulette reported a charged loss although the debit failed: {result.Message}");
                Assert.Equal(SeedBalance, currency.BalanceOf("alice"));
            }
        }

        Assert.True(sawFailedDebit, "No losing spin exercised the failed debit (test is vacuous).");
    }

    // ---------- heist: failed winner share must be refunded / not claimed paid ----------

    [Fact]
    public async Task Heist_WhenWinnerShareFails_StakeRefundedAndShareNotClaimedPaid()
    {
        var currency = new GameFaultCurrency();
        using var service = CreateService(currency);
        var exercised = false;

        // Two equal bets: a winner share credit is attempted only when exactly
        // one participant wins (~48% per resolution); 30 tries make a miss ~1e-9.
        for (var attempt = 0; attempt < 30 && !exercised; attempt++)
        {
            currency.Seed("alice", SeedBalance);
            currency.Seed("bob", SeedBalance);
            currency.ResetAttempts();

            Assert.Contains("joined", await service.JoinHeistAsync("alice", Platform, Bet));
            Assert.Contains("joined", await service.JoinHeistAsync("bob", Platform, Bet));

            currency.ResetAttempts();
            currency.FailNextAdds = 1; // winner share credit fails; refund Add succeeds
            var result = await service.ResolveHeistAsync(Platform);

            var failed = currency.AttemptedAdds.FirstOrDefault(a => !a.Success);
            if (failed.Username == null) continue; // no share credit attempted this resolution

            exercised = true;
            var winner = failed.Username;
            // Made whole for the failed credit: stake refunded (== the failed
            // diff at equal bets), so the winner is back to the seed balance.
            Assert.Equal(SeedBalance, currency.BalanceOf(winner));
            // The failed share must not be claimed as paid out. Scope the
            // check to the paid "Winners: ... split ..." segment (as in the
            // #474 tests): when both participants win, the other winner's
            // paid split is announced legitimately and this winner is named
            // in the separate stake-refund sentence — a whole-message
            // Contains check flakes on that honest refund mention.
            var splitAt = result.Message.IndexOf(" split", StringComparison.Ordinal);
            var winnersAt = result.Message.IndexOf("Winners:", StringComparison.Ordinal);
            if (winnersAt >= 0 && splitAt > winnersAt)
            {
                var paidSegment = result.Message[winnersAt..splitAt];
                Assert.DoesNotContain($"@{winner}", paidSegment);
            }
            Assert.Contains("refunded", result.Message);
        }

        Assert.True(exercised, "No resolution attempted a winner share credit (test is vacuous).");
    }

    [Fact]
    public async Task Heist_WhenWinnerShareAndRefundFail_ShareNotClaimedPaid()
    {
        var currency = new GameFaultCurrency();
        using var service = CreateService(currency);
        var exercised = false;

        for (var attempt = 0; attempt < 30 && !exercised; attempt++)
        {
            currency.Seed("alice", SeedBalance);
            currency.Seed("bob", SeedBalance);
            currency.ResetAttempts();

            Assert.Contains("joined", await service.JoinHeistAsync("alice", Platform, Bet));
            Assert.Contains("joined", await service.JoinHeistAsync("bob", Platform, Bet));

            currency.ResetAttempts();
            currency.FailAllAdds = true; // share credit and stake refund both fail
            var result = await service.ResolveHeistAsync(Platform);

            var failed = currency.AttemptedAdds.FirstOrDefault(a => !a.Success);
            if (failed.Username == null) continue;

            exercised = true;
            var winner = failed.Username;
            // Every Add fails, so no winner can be paid: no split may be
            // claimed at all (the failed winner is named only in the
            // payout-failure sentence).
            Assert.DoesNotContain("split", result.Message);
            // A stake-refund Add to the failed winner was attempted anyway.
            Assert.True(currency.AttemptedAdds.Count >= 2,
                $"Expected share-credit + stake-refund attempts, saw {currency.AttemptedAdds.Count}");
            Assert.Equal(winner, currency.AttemptedAdds[1].Username);
        }

        Assert.True(exercised, "No resolution attempted a winner share credit (test is vacuous).");
    }
}
