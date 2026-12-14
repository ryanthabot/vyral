using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Currency;
using VyralBot.Data;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Canonical heist share/rounding suite (#519 merge of the former
/// <c>CurrencyGameHeistAllWinners474Tests</c>,
/// <c>CurrencyGameHeistPartialWinner497Tests</c> and
/// <c>CurrencyGameHeistRounding498Tests</c> files: 4 + 3 + 2 = 9 scenarios
/// before, the same 9 scenarios here, with one shared fake/helper set).
///
/// Production semantics pinned (#474/#481, then #508/#498 and #514/#497):
/// winner shares are apportioned by largest remainder — each winner gets
/// their floored proportional share
/// (<c>bet * totalPot / winnerTotalBet</c>) and the leftover points
/// (fewer than the winner count) go one each to the winners with the
/// largest fractional remainders (ties: larger bet, then join order).
/// Credited shares therefore sum to exactly the pot when every share
/// lands, so the announced "split {pot}" matches the money that landed.
/// A failed share credit is never reallocated (including any rounding
/// top-up): that winner is stake-refunded (#456) and the announcement
/// names only the sum actually credited to the paid winners.
///
/// Distinct scenario groups retained from the merged suites:
///   * #474 all-winners (share == stake): equal bets 100/100 and unequal
///     bets 30/14 (pot 44) leave winners whole; single winner takes the
///     whole pot; all-winners share-failure refunds the stake.
///   * #497 example: bets 10/20/7, pot 37 — floors 12 + 24 = 36 would
///     vanish 1 point, largest remainder gives it to bob (20/30 > 10/30):
///     12 + 25 = 37. Also pins both share-failure shapes: the
///     remainder recipient paid (bob 25) and the remainder recipient
///     failing (bob keeps his floored 12, remainder not redistributed).
///   * #498: bets 10/10/11, pot 31 — every 2-winner pair truncates;
///     {alice,bob} tie breaks by join order (16/15), pairs with carol
///     give the bonus to the 10-bet winner (15/16); share-failure keeps
///     the paid winner's own apportioned share.
///
/// Resolution rolls per-participant (30% + 5%/participant survival), so
/// target outcomes are probabilistic; each test loops until its target
/// outcome occurs and asserts it was exercised (never vacuous). Loop
/// counts are preserved from the original suites. The fake currency
/// service is production-shaped: amount &lt;= 0 is rejected with
/// <c>false</c>. The broader #456 payout-failure suite
/// (<c>CurrencyGamePayoutFailure456Tests</c>) is separate and untouched.
/// </summary>
public class CurrencyGameHeistRoundingTests
{
    private const string Platform = "Twitch";
    private const int SeedBalance = 1000;
    private const int Bet = 100; // #474 all-winners/single-winner bets

    // #498 bets: 10 + 10 + 11 = pot 31.
    private const int TotalPot498 = 31;
    private static readonly Dictionary<string, int> Stakes498 = new()
    {
        ["alice"] = 10,
        ["bob"] = 10,
        ["carol"] = 11,
    };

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

    private sealed class HeistCurrency : ICurrencyService
    {
        public Dictionary<string, int> Balances { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int FailNextAdds { get; set; }
        public List<(string Username, string Platform, int Amount, bool Success, string Reason)> AttemptedAdds { get; } = new();

        public void ResetAttempts() => AttemptedAdds.Clear();
        public void Seed(string username, int balance) => Balances[$"{username}|{Platform}"] = balance;
        public int BalanceOf(string username) => Balances.TryGetValue($"{username}|{Platform}", out var b) ? b : 0;
        private static string Key(string u, string p) => $"{u}|{p}";
        private int GetSync(string u, string p) => Balances.TryGetValue(Key(u, p), out var b) ? b : 0;

        public Task<int> GetBalanceAsync(string username, string platform) => Task.FromResult(GetSync(username, platform));

        public Task<bool> AddCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Earn")
        {
            if (amount <= 0) return Task.FromResult(false); // production guard
            var fail = FailNextAdds > 0;
            if (fail) FailNextAdds--;
            AttemptedAdds.Add((username, platform, amount, !fail, reason));
            if (fail) return Task.FromResult(false);
            Balances[Key(username, platform)] = GetSync(username, platform) + amount;
            return Task.FromResult(true);
        }

        public Task<bool> RemoveCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Spend")
        {
            if (amount <= 0) return Task.FromResult(false); // production guard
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

    private static CurrencyGameService CreateService(HeistCurrency currency)
        => new(NullLogger<CurrencyGameService>.Instance, new GameDataService(), currency);

    /// <summary>
    /// Seeds every participant, joins them in the given order (join order
    /// matters for largest-remainder ties), asserts each stake was
    /// deducted, and clears the attempt log so only resolution credits
    /// remain. Callers set <c>FailNextAdds</c> after this returns.
    /// </summary>
    private static async Task JoinAllAsync(
        CurrencyGameService service, HeistCurrency currency,
        params (string Username, int Bet)[] bets)
    {
        currency.FailNextAdds = 0;
        foreach (var (username, _) in bets)
            currency.Seed(username, SeedBalance);
        currency.ResetAttempts();

        foreach (var (username, bet) in bets)
            Assert.Contains("joined", await service.JoinHeistAsync(username, Platform, bet));
        foreach (var (username, bet) in bets)
            Assert.Equal(SeedBalance - bet, currency.BalanceOf(username));

        currency.ResetAttempts();
    }

    private static int AnnouncedSplitAmount(string message)
    {
        var match = Regex.Match(message, @"split ([\d,]+)");
        Assert.True(match.Success, $"Announcement names no split amount: {message}");
        return int.Parse(match.Groups[1].Value.Replace(",", ""));
    }

    /// <summary>
    /// Expected largest-remainder share for the 2-winner outcomes of
    /// the #498 bets {alice 10, bob 10, carol 11} against pot 31:
    /// {alice,bob}: both floor to 15 with remainder 10 — tie broken by
    /// join order, so alice 16, bob 15. {alice|bob,carol}: the 10-bet
    /// floors to 14 with remainder 16, carol floors to 16 with
    /// remainder 5 — bonus to the 10-bet winner, so 15 and carol 16.
    /// </summary>
    private static int ExpectedShare498(IReadOnlySet<string> winners, string username)
    {
        if (winners.Contains("carol"))
        {
            return username == "carol" ? 16 : 15;
        }
        return username == "alice" ? 16 : 15;
    }

    // ---- #474: all-winners (share == stake) --------------------------------

    [Fact]
    public async Task Heist_AllWinners_LeavesWinnersWholeAndAnnouncementMatchesCredit()
    {
        var currency = new HeistCurrency();
        using var service = CreateService(currency);
        var exercised = false;

        // Two equal bets both win ~16% of resolutions (40% survival each);
        // 80 tries make a miss ~1e-6.
        for (var attempt = 0; attempt < 80 && !exercised; attempt++)
        {
            await JoinAllAsync(service, currency, ("alice", Bet), ("bob", Bet));

            var result = await service.ResolveHeistAsync(Platform);

            if (result.Winners != result.Participants || result.Participants != 2)
            {
                continue; // not the all-winners outcome this test pins
            }

            exercised = true;
            // Share == stake for every winner: the deducted stake must be
            // credited back, leaving winners whole.
            Assert.Equal(SeedBalance, currency.BalanceOf("alice"));
            Assert.Equal(SeedBalance, currency.BalanceOf("bob"));
            // Announcement claims the pot was split: the successful credits
            // must actually total the pot (2 * Bet).
            var credited = currency.AttemptedAdds.Where(a => a.Success).Sum(a => a.Amount);
            Assert.Equal(2 * Bet, credited);
            Assert.Contains("split", result.Message);
            Assert.Contains("@alice", result.Message);
            Assert.Contains("@bob", result.Message);
        }

        Assert.True(exercised, "No all-winners resolution occurred (test is vacuous).");
    }

    [Fact]
    public async Task Heist_AllWinnersUnequalBets_LeavesWinnersWholeAndCreditsFullPot()
    {
        var currency = new HeistCurrency();
        using var service = CreateService(currency);
        var exercised = false;

        // Unequal bets 30 + 14 (pot 44): in the old double computation
        // 30/44*44 = 29.999... truncates to 29, shorting alice by 1 and
        // crediting only 43 of the announced 44 pot. Integer share math
        // must return each stake exactly (share == stake when all win).
        for (var attempt = 0; attempt < 80 && !exercised; attempt++)
        {
            await JoinAllAsync(service, currency, ("alice", 30), ("bob", 14));

            var result = await service.ResolveHeistAsync(Platform);

            if (result.Winners != result.Participants || result.Participants != 2)
            {
                continue; // not the all-winners outcome this test pins
            }

            exercised = true;
            Assert.Equal(SeedBalance, currency.BalanceOf("alice"));
            Assert.Equal(SeedBalance, currency.BalanceOf("bob"));
            var credits = currency.AttemptedAdds.Where(a => a.Success).ToList();
            Assert.Equal(44, credits.Sum(a => a.Amount));
            Assert.Equal(30, credits.Single(a => a.Username == "alice").Amount);
            Assert.Equal(14, credits.Single(a => a.Username == "bob").Amount);
            Assert.Contains("split 44", result.Message);
        }

        Assert.True(exercised, "No all-winners resolution occurred (test is vacuous).");
    }

    [Fact]
    public async Task Heist_SingleWinner_CreditedFullShareSoAnnouncementMatchesCredit()
    {
        var currency = new HeistCurrency();
        using var service = CreateService(currency);
        var exercised = false;

        // Exactly one winner: ~48% per resolution (2 participants at 40%).
        for (var attempt = 0; attempt < 40 && !exercised; attempt++)
        {
            await JoinAllAsync(service, currency, ("alice", Bet), ("bob", Bet));

            var result = await service.ResolveHeistAsync(Platform);

            if (result.Winners != 1 || result.Participants != 2)
            {
                continue;
            }

            exercised = true;
            // Sole winner's share is the whole 200 pot. The stake was
            // deducted on join, so the credit must be the full share:
            // winner nets +Bet, loser loses Bet (no unannounced house take).
            var credit = Assert.Single(currency.AttemptedAdds, a => a.Success);
            Assert.Equal(2 * Bet, credit.Amount);
            var winner = credit.Username;
            var loser = winner == "alice" ? "bob" : "alice";
            Assert.Equal(SeedBalance + Bet, currency.BalanceOf(winner));
            Assert.Equal(SeedBalance - Bet, currency.BalanceOf(loser));
            Assert.Contains($"@{winner} split {2 * Bet:N0}", result.Message);
        }

        Assert.True(exercised, "No single-winner resolution occurred (test is vacuous).");
    }

    [Fact]
    public async Task Heist_AllWinners_WhenShareCreditFails_StakeRefundedAndShareNotClaimedPaid()
    {
        var currency = new HeistCurrency();
        using var service = CreateService(currency);
        var exercised = false;

        for (var attempt = 0; attempt < 80 && !exercised; attempt++)
        {
            await JoinAllAsync(service, currency, ("alice", Bet), ("bob", Bet));
            currency.FailNextAdds = 1; // first winner's share credit fails; later Adds (refund / other share) succeed

            var result = await service.ResolveHeistAsync(Platform);

            if (result.Winners != result.Participants || result.Participants != 2)
            {
                continue;
            }

            exercised = true;
            var failed = currency.AttemptedAdds.FirstOrDefault(a => !a.Success);
            Assert.True(failed.Username != null,
                $"All-winners resolution attempted no share credit at all (stakes never returned): {result.Message}");
            // Failed winner made whole via stake refund; the other winner
            // made whole via their share. Neither keeps a deduction.
            Assert.Equal(SeedBalance, currency.BalanceOf("alice"));
            Assert.Equal(SeedBalance, currency.BalanceOf("bob"));
            // The failed share must not be claimed as paid out: the failed
            // winner may appear in the refund sentence, but never in the
            // "Winners: ... split ..." segment.
            var splitAt = result.Message.IndexOf(" split", StringComparison.Ordinal);
            var winnersAt = result.Message.IndexOf("Winners:", StringComparison.Ordinal);
            if (winnersAt >= 0 && splitAt > winnersAt)
            {
                var paidSegment = result.Message[winnersAt..splitAt];
                Assert.DoesNotContain($"@{failed.Username}", paidSegment);
            }
            Assert.Contains("refunded", result.Message);
        }

        Assert.True(exercised, "No all-winners resolution occurred (test is vacuous).");
    }

    // ---- #497: bets 10/20/7, pot 37 -----------------------------------------
    // Alice+bob win, carol loses occurs ~11% of resolutions (45% survival
    // at 3 participants); 150 tries make a miss ~2e-8.

    [Fact]
    public async Task Heist_PartialWinners_RemainderIsDistributedSoCreditedEqualsAnnouncedPot()
    {
        var currency = new HeistCurrency();
        using var service = CreateService(currency);
        var exercised = false;

        // Bets 10 / 20 / 7, pot 37. Target outcome: alice + bob win, carol loses.
        // Floors are 12 + 24 = 36; largest-remainder gives the spare point to
        // bob (fraction 20/30 > alice's 10/30): 12 + 25 = 37 == announced pot.
        for (var attempt = 0; attempt < 150 && !exercised; attempt++)
        {
            await JoinAllAsync(service, currency, ("alice", 10), ("bob", 20), ("carol", 7));

            var result = await service.ResolveHeistAsync(Platform);

            var shareCredits = currency.AttemptedAdds
                .Where(a => a.Reason == "Heist win" && a.Success)
                .ToList();
            if (result.Winners != 2 || result.Participants != 3 ||
                !shareCredits.Select(a => a.Username).OrderBy(u => u, StringComparer.OrdinalIgnoreCase)
                    .SequenceEqual(new[] { "alice", "bob" }))
            {
                continue; // not the alice+bob-winners outcome this test pins
            }

            exercised = true;
            // Credited shares must total the announced pot — no remainder vanishes.
            Assert.Equal(37, shareCredits.Sum(a => a.Amount));
            Assert.Equal(12, shareCredits.Single(a => a.Username == "alice").Amount);
            Assert.Equal(25, shareCredits.Single(a => a.Username == "bob").Amount);
            Assert.Equal(SeedBalance - 10 + 12, currency.BalanceOf("alice"));
            Assert.Equal(SeedBalance - 20 + 25, currency.BalanceOf("bob"));
            Assert.Equal(SeedBalance - 7, currency.BalanceOf("carol")); // loser loses stake
            Assert.Contains("split 37", result.Message);
        }

        Assert.True(exercised, "No alice+bob partial-winner resolution occurred (test is vacuous).");
    }

    [Fact]
    public async Task Heist_PartialWinnerShareFails_AnnouncementStatesAmountActuallyCreditedToPaidWinners()
    {
        var currency = new HeistCurrency();
        using var service = CreateService(currency);
        var exercised = false;

        // Bets 10 / 20 / 7, pot 37. Target: alice + bob win, carol loses, and
        // alice's share credit (first winner, in join order) fails. Alice gets
        // her 10 stake refunded only; bob is paid his 25 share (largest
        // remainder). Alice's would-be 12 share stays undistributed, so the
        // announcement must say bob split the 25 actually credited to paid
        // winners — never the full 37 pot.
        for (var attempt = 0; attempt < 150 && !exercised; attempt++)
        {
            await JoinAllAsync(service, currency, ("alice", 10), ("bob", 20), ("carol", 7));
            currency.FailNextAdds = 1; // first winner share credit fails; refund + other share succeed

            var result = await service.ResolveHeistAsync(Platform);

            var failedShare = currency.AttemptedAdds.FirstOrDefault(a => a.Reason == "Heist win" && !a.Success);
            var paidShares = currency.AttemptedAdds
                .Where(a => a.Reason == "Heist win" && a.Success)
                .ToList();
            var refunds = currency.AttemptedAdds
                .Where(a => a.Reason == "Heist stake refund" && a.Success)
                .ToList();
            if (result.Winners != 2 || result.Participants != 3 ||
                failedShare.Username != "alice" ||
                paidShares.Count != 1 || paidShares[0].Username != "bob")
            {
                continue; // not the target outcome / failure shape
            }

            exercised = true;
            Assert.Single(refunds);
            Assert.Equal("alice", refunds[0].Username);
            Assert.Equal(10, refunds[0].Amount); // stake only, not her share
            Assert.Equal(SeedBalance, currency.BalanceOf("alice")); // made whole via refund
            Assert.Equal(25, paidShares[0].Amount);
            Assert.Equal(SeedBalance - 20 + 25, currency.BalanceOf("bob"));
            Assert.Equal(SeedBalance - 7, currency.BalanceOf("carol"));
            // Announcement honesty: paid amount is 25, not the 37 pot.
            Assert.Contains("split 25", result.Message);
            Assert.DoesNotContain("split 37", result.Message);
            Assert.Contains("refunded", result.Message);
        }

        Assert.True(exercised, "No alice-share-fails partial-winner resolution occurred (test is vacuous).");
    }

    [Fact]
    public async Task Heist_PartialWinnerWhoWouldGetRemainderFails_RemainderFollowsShareLegAndIsNotPaidOrRedistributed()
    {
        var currency = new HeistCurrency();
        using var service = CreateService(currency);
        var exercised = false;

        // Bets 20 / 10 / 7, pot 37. Target: alice + bob win, carol loses, and
        // alice's share credit fails. Exact shares: alice 24.66… (fraction
        // 20/30, largest), bob 12.33… (10/30) — the spare remainder point
        // would go to alice, but her share leg fails, so she gets stake refund
        // only (20) and bob keeps his floored 12 (remainder not redistributed
        // to him). Announcement states the 12 actually credited to paid winners.
        // This deterministic remainder-recipient-fails pin is what the generic
        // #498 share-failure test below cannot guarantee (it stops at the
        // first 2-winner outcome, whichever pair that is).
        for (var attempt = 0; attempt < 150 && !exercised; attempt++)
        {
            await JoinAllAsync(service, currency, ("alice", 20), ("bob", 10), ("carol", 7));
            currency.FailNextAdds = 1;

            var result = await service.ResolveHeistAsync(Platform);

            var failedShare = currency.AttemptedAdds.FirstOrDefault(a => a.Reason == "Heist win" && !a.Success);
            var paidShares = currency.AttemptedAdds
                .Where(a => a.Reason == "Heist win" && a.Success)
                .ToList();
            var refunds = currency.AttemptedAdds
                .Where(a => a.Reason == "Heist stake refund" && a.Success)
                .ToList();
            if (result.Winners != 2 || result.Participants != 3 ||
                failedShare.Username != "alice" ||
                paidShares.Count != 1 || paidShares[0].Username != "bob")
            {
                continue;
            }

            exercised = true;
            Assert.Single(refunds);
            Assert.Equal(20, refunds[0].Amount); // stake only: no share, no remainder top-up
            Assert.Equal(SeedBalance, currency.BalanceOf("alice"));
            Assert.Equal(12, paidShares[0].Amount); // floored share; failed winner's remainder not redistributed
            Assert.Equal(SeedBalance - 10 + 12, currency.BalanceOf("bob"));
            Assert.Equal(SeedBalance - 7, currency.BalanceOf("carol"));
            Assert.Contains("split 12", result.Message);
            Assert.DoesNotContain("split 37", result.Message);
        }

        Assert.True(exercised, "No alice-share-fails remainder-winner resolution occurred (test is vacuous).");
    }

    // ---- #498: bets 10/10/11, pot 31 ----------------------------------------
    // Exactly-2-winners occurs ~33% of resolutions; 100 attempts make a
    // miss negligible.

    [Fact]
    public async Task Heist_PartialWinners_LargestRemainderSharesSumToPotAndAnnouncementMatches()
    {
        var currency = new HeistCurrency();
        using var service = CreateService(currency);
        var exercised = false;

        for (var attempt = 0; attempt < 100 && !exercised; attempt++)
        {
            await JoinAllAsync(service, currency,
                ("alice", Stakes498["alice"]), ("bob", Stakes498["bob"]), ("carol", Stakes498["carol"]));
            var result = await service.ResolveHeistAsync(Platform);

            if (result.Winners != 2 || result.Participants != 3)
            {
                continue; // only the partial-winner outcome truncates for these bets
            }

            exercised = true;
            var winCredits = currency.AttemptedAdds
                .Where(a => a.Success && a.Reason == "Heist win")
                .ToList();
            Assert.Equal(2, winCredits.Count);
            var creditedByUser = winCredits.ToDictionary(a => a.Username, a => a.Amount);
            var winners = creditedByUser.Keys.ToHashSet();

            // Largest-remainder: shares sum to the whole pot (no remainder
            // destroyed) and each share is the pinned apportioned amount.
            Assert.Equal(TotalPot498, winCredits.Sum(a => a.Amount));
            foreach (var (username, amount) in creditedByUser)
            {
                Assert.Equal(ExpectedShare498(winners, username), amount);
            }

            // Balances: stake deducted on join, full share credited back;
            // the loser keeps only the deduction.
            foreach (var (username, stake) in Stakes498)
            {
                var credit = creditedByUser.TryGetValue(username, out var c) ? c : 0;
                Assert.Equal(SeedBalance - stake + credit, currency.BalanceOf(username));
            }

            // Announcement: the split amount named is the money that landed.
            Assert.Equal(TotalPot498, AnnouncedSplitAmount(result.Message));
            foreach (var username in winners)
            {
                Assert.Contains($"@{username}", result.Message);
            }
        }

        Assert.True(exercised, "No partial-winner (2 of 3) resolution occurred (test is vacuous).");
    }

    [Fact]
    public async Task Heist_PartialWinners_WhenShareCreditFails_AnnouncedSplitIsAmountActuallyPaid()
    {
        var currency = new HeistCurrency();
        using var service = CreateService(currency);
        var exercised = false;

        for (var attempt = 0; attempt < 100 && !exercised; attempt++)
        {
            await JoinAllAsync(service, currency,
                ("alice", Stakes498["alice"]), ("bob", Stakes498["bob"]), ("carol", Stakes498["carol"]));
            currency.FailNextAdds = 1; // first winner's share credit fails; refund / other share succeed
            var result = await service.ResolveHeistAsync(Platform);

            if (result.Winners != 2 || result.Participants != 3)
            {
                continue;
            }

            exercised = true;
            var failedWin = Assert.Single(currency.AttemptedAdds, a => !a.Success && a.Reason == "Heist win");
            var paidWin = Assert.Single(currency.AttemptedAdds, a => a.Success && a.Reason == "Heist win");
            var winners = new HashSet<string> { failedWin.Username, paidWin.Username };
            var loser = Assert.Single(Stakes498.Keys.Except(winners));

            // The failed share was the pinned apportioned amount, and its
            // points (incl. any rounding bonus) are NOT reallocated: the
            // paid winner keeps exactly their own apportioned share.
            Assert.Equal(ExpectedShare498(winners, failedWin.Username), failedWin.Amount);
            Assert.Equal(ExpectedShare498(winners, paidWin.Username), paidWin.Amount);

            // Failed winner is made whole by the stake refund only.
            var refund = Assert.Single(currency.AttemptedAdds,
                a => a.Success && a.Reason == "Heist stake refund" && a.Username == failedWin.Username);
            Assert.Equal(Stakes498[failedWin.Username], refund.Amount);
            Assert.Equal(SeedBalance, currency.BalanceOf(failedWin.Username));

            // Paid winner: stake deducted, own share credited. Loser: stake gone.
            Assert.Equal(SeedBalance - Stakes498[paidWin.Username] + paidWin.Amount, currency.BalanceOf(paidWin.Username));
            Assert.Equal(SeedBalance - Stakes498[loser], currency.BalanceOf(loser));

            // Announcement names the sum actually credited to paid winners
            // (not the pot), excludes the failed winner from the paid split,
            // and reports the stake refund.
            Assert.Equal(paidWin.Amount, AnnouncedSplitAmount(result.Message));
            var splitAt = result.Message.IndexOf(" split", StringComparison.Ordinal);
            var winnersAt = result.Message.IndexOf("Winners:", StringComparison.Ordinal);
            Assert.True(winnersAt >= 0 && splitAt > winnersAt, result.Message);
            var paidSegment = result.Message[winnersAt..splitAt];
            Assert.Contains($"@{paidWin.Username}", paidSegment);
            Assert.DoesNotContain($"@{failedWin.Username}", paidSegment);
            Assert.Contains("refunded", result.Message);
        }

        Assert.True(exercised, "No partial-winner (2 of 3) resolution occurred (test is vacuous).");
    }
}
