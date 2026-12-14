using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Currency;
using VyralBot.Data;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #497 reproduction: in a partial-winner heist the proportional shares
/// are floored (<c>share = bet * totalPot / winnerTotalBet</c>), so whenever
/// the division is not exact the credited shares sum to less than the pot and
/// the remainder (always &lt; number of winners) is credited to nobody — yet
/// the announcement tells chat the paid winners "split {totalPot}".
///
/// Example pinned here: bets alice 10 / bob 20 / carol 7, pot 37. When alice
/// and bob win (winnerTotal 30): exact shares are 12.33… and 24.66…, floors
/// 12 + 24 = 36, remainder 1 vanishes but the announcement claims 37 was split.
/// The remainder must reach a winner deterministically (largest-remainder:
/// bob's fraction 20/30 &gt; alice's 10/30, so bob gets the extra point:
/// 12 + 25 = 37 == announced). When a winner's share credit fails, that
/// winner gets stake refund only — their would-be share (including any
/// remainder top-up) follows the same rule and is not paid to anyone — and
/// the announcement must state the amount actually credited to paid winners,
/// not the full pot.
///
/// Resolution rolls per-participant (30% + 5%/participant = 45% for 3
/// participants), so the target subset (alice+bob win, carol loses) occurs
/// ~11% of resolutions; 150 tries make a miss ~2e-8 (same loop style as
/// CurrencyGameHeistAllWinners474Tests). The fake is production-shaped:
/// amount &lt;= 0 is rejected with <c>false</c>.
/// </summary>
public class CurrencyGameHeistPartialWinner497Tests
{
    private const string Platform = "Twitch";
    private const int SeedBalance = 1000;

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

    private static async Task JoinAllAsync(CurrencyGameService service, HeistCurrency currency, int aliceBet, int bobBet, int carolBet)
    {
        currency.Seed("alice", SeedBalance);
        currency.Seed("bob", SeedBalance);
        currency.Seed("carol", SeedBalance);
        currency.FailNextAdds = 0;
        currency.ResetAttempts();

        Assert.Contains("joined", await service.JoinHeistAsync("alice", Platform, aliceBet));
        Assert.Contains("joined", await service.JoinHeistAsync("bob", Platform, bobBet));
        Assert.Contains("joined", await service.JoinHeistAsync("carol", Platform, carolBet));
        Assert.Equal(SeedBalance - aliceBet, currency.BalanceOf("alice"));
        Assert.Equal(SeedBalance - bobBet, currency.BalanceOf("bob"));
        Assert.Equal(SeedBalance - carolBet, currency.BalanceOf("carol"));

        currency.ResetAttempts();
    }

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
            await JoinAllAsync(service, currency, aliceBet: 10, bobBet: 20, carolBet: 7);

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
        // her 10 stake refunded only; bob is paid his 25-key share (largest
        // remainder). Alice's would-be 12 share stays undistributed, so the
        // announcement must say bob split the 25 actually credited to paid
        // winners — never the full 37 pot.
        for (var attempt = 0; attempt < 150 && !exercised; attempt++)
        {
            await JoinAllAsync(service, currency, aliceBet: 10, bobBet: 20, carolBet: 7);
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
        for (var attempt = 0; attempt < 150 && !exercised; attempt++)
        {
            await JoinAllAsync(service, currency, aliceBet: 20, bobBet: 10, carolBet: 7);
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
}
