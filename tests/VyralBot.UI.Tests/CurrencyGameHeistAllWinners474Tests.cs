using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Currency;
using VyralBot.Data;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #474 reproduction: in the heist all-winners outcome every winner's
/// share equals their stake (totalPot / winnerTotalBet == 1), so the
/// <c>share &lt;= winner.Amount</c> shortcut in
/// <see cref="CurrencyGameService.ResolveHeistCoreAsync"/> treats the share
/// as settled with no credit — but the stake was already deducted on join
/// (<c>RemoveCurrencyAsync</c> in JoinHeistAsync), so winners lose their
/// stake and are announced as having split the pot anyway. All-winners must
/// leave winners whole (stake round-trip) and the announcement must match
/// the credit that actually landed.
///
/// Resolution rolls per-participant against a survival chance
/// (30% + 5%/participant), so all-winners is probabilistic: two equal bets
/// both win ~16% of resolutions; 80 tries make a miss ~1e-6 (same loop style
/// as CurrencyGamePayoutFailure456Tests). The fake currency service is
/// production-shaped: amount &lt;= 0 is rejected with <c>false</c>.
/// </summary>
public class CurrencyGameHeistAllWinners474Tests
{
    private const string Platform = "Twitch";
    private const int SeedBalance = 1000;
    private const int Bet = 100;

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
        public List<(string Username, string Platform, int Amount, bool Success, string TransactionType)> AttemptedAdds { get; } = new();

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
            AttemptedAdds.Add((username, platform, amount, !fail, transactionType));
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

    [Fact]
    public async Task Heist_AllWinners_LeavesWinnersWholeAndAnnouncementMatchesCredit()
    {
        var currency = new HeistCurrency();
        using var service = CreateService(currency);
        var exercised = false;

        for (var attempt = 0; attempt < 80 && !exercised; attempt++)
        {
            currency.Seed("alice", SeedBalance);
            currency.Seed("bob", SeedBalance);
            currency.ResetAttempts();

            Assert.Contains("joined", await service.JoinHeistAsync("alice", Platform, Bet));
            Assert.Contains("joined", await service.JoinHeistAsync("bob", Platform, Bet));
            // Stakes deducted on join.
            Assert.Equal(SeedBalance - Bet, currency.BalanceOf("alice"));
            Assert.Equal(SeedBalance - Bet, currency.BalanceOf("bob"));

            currency.ResetAttempts();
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
            currency.Seed("alice", SeedBalance);
            currency.Seed("bob", SeedBalance);
            currency.ResetAttempts();

            Assert.Contains("joined", await service.JoinHeistAsync("alice", Platform, 30));
            Assert.Contains("joined", await service.JoinHeistAsync("bob", Platform, 14));
            Assert.Equal(SeedBalance - 30, currency.BalanceOf("alice"));
            Assert.Equal(SeedBalance - 14, currency.BalanceOf("bob"));

            currency.ResetAttempts();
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
            currency.Seed("alice", SeedBalance);
            currency.Seed("bob", SeedBalance);
            currency.ResetAttempts();

            Assert.Contains("joined", await service.JoinHeistAsync("alice", Platform, Bet));
            Assert.Contains("joined", await service.JoinHeistAsync("bob", Platform, Bet));

            currency.ResetAttempts();
            var result = await service.ResolveHeistAsync(Platform);

            if (result.Winners != 1 || result.Participants != 2)
            {
                continue;
            }

            exercised = true;
            // Sole winner's share is the whole 200 pot. The stake was
            // deducted on join, so the credit must be the full share:
            // winner nets +Bet, loser loses Bet (no unannounced house take).
            var credit = Assert.Single(currency.AttemptedAdds.Where(a => a.Success));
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
            currency.Seed("alice", SeedBalance);
            currency.Seed("bob", SeedBalance);
            currency.ResetAttempts();

            Assert.Contains("joined", await service.JoinHeistAsync("alice", Platform, Bet));
            Assert.Contains("joined", await service.JoinHeistAsync("bob", Platform, Bet));

            currency.ResetAttempts();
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
}
