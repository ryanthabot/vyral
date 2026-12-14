using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Currency;
using VyralBot.Data;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #498: heist winner shares were floored integer divisions
/// (<c>(int)((long)winner.Amount * totalPot / winnerTotalBet)</c>), so in a
/// partial-winner outcome the shares summed to less than the pot and the
/// rounding remainder silently vanished — while the announcement claimed
/// the winners "split {totalPot}".
///
/// Pinned semantics: largest-remainder apportionment. Each winner gets
/// their floored proportional share; the leftover points (fewer than the
/// winner count) go one each to the winners with the largest fractional
/// remainders (ties: larger bet, then join order). Credited shares sum to
/// exactly the pot when every share lands, so the announced split matches
/// the money that landed. A failed share credit is not reallocated: that
/// winner is stake-refunded (#456) and the announcement names only the sum
/// actually credited to the paid winners.
///
/// Bets 10 + 10 + 11 = pot 31 truncate for every 2-winner outcome
/// ({10,10} floors 15+15 with remainder 10 each; {10,11} floors 14+16
/// with remainders 16 and 5). Largest-remainder outcomes (remainder 1):
/// {alice,bob} -> alice 16 (tied remainders, join order breaks the tie),
/// bob 15; any pair including carol -> the 10-bet winner 15 (remainder 16
/// beats carol's 5), carol 16. Resolution rolls per-participant (45% survival
/// at 3 participants), so exactly-2-winners occurs ~33% of resolutions;
/// looping to 100 attempts makes a miss negligible (same loop style as the
/// #474 tests). The fake currency service is production-shaped: amount
/// &lt;= 0 is rejected with <c>false</c>.
/// </summary>
public class CurrencyGameHeistRounding498Tests
{
    private const string Platform = "Twitch";
    private const int SeedBalance = 1000;
    private const int TotalPot = 31; // 10 + 10 + 11

    private static readonly Dictionary<string, int> Stakes = new()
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

    private static int AnnouncedSplitAmount(string message)
    {
        var match = Regex.Match(message, @"split ([\d,]+)");
        Assert.True(match.Success, $"Announcement names no split amount: {message}");
        return int.Parse(match.Groups[1].Value.Replace(",", ""));
    }

    /// <summary>
    /// Expected largest-remainder share for the 2-winner outcomes of
    /// bets {alice 10, bob 10, carol 11} against pot 31:
    /// {alice,bob}: both floor to 15 with remainder 10 — tie broken by join
    /// order, so alice 16, bob 15. {alice|bob,carol}: the 10-bet floors to
    /// 14 with remainder 16, carol floors to 16 with remainder 5 — bonus to
    /// the 10-bet winner, so 15 and carol 16.
    /// </summary>
    private static int ExpectedShare(IReadOnlySet<string> winners, string username)
    {
        if (winners.Contains("carol"))
        {
            return username == "carol" ? 16 : 15;
        }
        return username == "alice" ? 16 : 15;
    }

    private async Task JoinAllAsync(CurrencyGameService service, HeistCurrency currency)
    {
        currency.Seed("alice", SeedBalance);
        currency.Seed("bob", SeedBalance);
        currency.Seed("carol", SeedBalance);
        currency.ResetAttempts();

        Assert.Contains("joined", await service.JoinHeistAsync("alice", Platform, Stakes["alice"]));
        Assert.Contains("joined", await service.JoinHeistAsync("bob", Platform, Stakes["bob"]));
        Assert.Contains("joined", await service.JoinHeistAsync("carol", Platform, Stakes["carol"]));
        Assert.Equal(SeedBalance - Stakes["alice"], currency.BalanceOf("alice"));
        Assert.Equal(SeedBalance - Stakes["bob"], currency.BalanceOf("bob"));
        Assert.Equal(SeedBalance - Stakes["carol"], currency.BalanceOf("carol"));

        currency.ResetAttempts();
    }

    [Fact]
    public async Task Heist_PartialWinners_LargestRemainderSharesSumToPotAndAnnouncementMatches()
    {
        var currency = new HeistCurrency();
        using var service = CreateService(currency);
        var exercised = false;

        for (var attempt = 0; attempt < 100 && !exercised; attempt++)
        {
            await JoinAllAsync(service, currency);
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
            Assert.Equal(TotalPot, winCredits.Sum(a => a.Amount));
            foreach (var (username, amount) in creditedByUser)
            {
                Assert.Equal(ExpectedShare(winners, username), amount);
            }

            // Balances: stake deducted on join, full share credited back;
            // the loser keeps only the deduction.
            foreach (var (username, stake) in Stakes)
            {
                var credit = creditedByUser.TryGetValue(username, out var c) ? c : 0;
                Assert.Equal(SeedBalance - stake + credit, currency.BalanceOf(username));
            }

            // Announcement: the split amount named is the money that landed.
            Assert.Equal(TotalPot, AnnouncedSplitAmount(result.Message));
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
            await JoinAllAsync(service, currency);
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
            var loser = Assert.Single(Stakes.Keys.Except(winners));

            // The failed share was the pinned apportioned amount, and its
            // points (incl. any rounding bonus) are NOT reallocated: the
            // paid winner keeps exactly their own apportioned share.
            Assert.Equal(ExpectedShare(winners, failedWin.Username), failedWin.Amount);
            Assert.Equal(ExpectedShare(winners, paidWin.Username), paidWin.Amount);

            // Failed winner is made whole by the stake refund only.
            var refund = Assert.Single(currency.AttemptedAdds,
                a => a.Success && a.Reason == "Heist stake refund" && a.Username == failedWin.Username);
            Assert.Equal(Stakes[failedWin.Username], refund.Amount);
            Assert.Equal(SeedBalance, currency.BalanceOf(failedWin.Username));

            // Paid winner: stake deducted, own share credited. Loser: stake gone.
            Assert.Equal(SeedBalance - Stakes[paidWin.Username] + paidWin.Amount, currency.BalanceOf(paidWin.Username));
            Assert.Equal(SeedBalance - Stakes[loser], currency.BalanceOf(loser));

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
