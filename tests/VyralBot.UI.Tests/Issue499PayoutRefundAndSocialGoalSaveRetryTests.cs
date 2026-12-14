using System.Reflection;
using Microsoft.Extensions.Logging;
using VyralBot.Core.Services.Currency;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.EventBus.Events;
using VyralBot.Core.Services.Linking;
using VyralBot.Data;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #499 follow-ups to #478/#466:
///
/// 1. !gamble win payout fails but the stake refund succeeds: stake restored
///    exactly once, chat reports the failure (not a win), and no Critical log
///    (Critical is reserved for payout-fails AND refund-fails).
/// 2. SocialGoal currency reward credited but the subsequent
///    RewardApplied=true save throws: a retry must not credit again, and the
///    completion announcement must match the single credit.
/// </summary>
public class Issue499PayoutRefundAndSocialGoalSaveRetryTests
{
    // ---------- fakes ----------

    private sealed class FaultData499 : Wave2TestDataService, IDataService
    {
        public List<LinkedAccount> Linked { get; } = new();
        public List<ViewerPlatformStatus> Statuses { get; } = new();
        public List<SocialGoal> Goals { get; } = new();
        private readonly Dictionary<string, ViewerGoalCompletion> _completions = new();

        /// <summary>Number of upcoming SaveViewerGoalCompletionAsync calls that throw.</summary>
        public int FailNextCompletionSaves { get; set; }
        /// <summary>
        /// Number of upcoming RewardApplied=true saves that throw (issue #518
        /// write-ahead order: the pending-marker save must succeed first, so
        /// the save-retry fault is targeted at the applied save).
        /// </summary>
        public int FailNextAppliedSaves { get; set; }
        public int CompletionSaveAttempts { get; private set; }

        private static string Key(Guid goalId, string viewerId) => $"{goalId}|{viewerId}";

        private static ViewerGoalCompletion Clone(ViewerGoalCompletion c) => new()
        {
            Id = c.Id, GoalId = c.GoalId, ViewerId = c.ViewerId,
            Username = c.Username, Platform = c.Platform,
            CompletedAt = c.CompletedAt, RewardApplied = c.RewardApplied,
            RewardCreditPending = c.RewardCreditPending,
        };

        public ViewerGoalCompletion? StoredCompletion(Guid goalId, string viewerId)
            => _completions.TryGetValue(Key(goalId, viewerId), out var c) ? Clone(c) : null;

        public override Task<IEnumerable<LinkedAccount>> GetLinkedAccountsByViewerIdAsync(string viewerId)
            => Task.FromResult<IEnumerable<LinkedAccount>>(
                Linked.Where(a => a.ViewerId == viewerId).ToList());

        public new Task<IEnumerable<ViewerPlatformStatus>> GetViewerStatusesByViewerIdAsync(string viewerId)
            => Task.FromResult<IEnumerable<ViewerPlatformStatus>>(
                Statuses.Where(s => s.ViewerId == viewerId).ToList());

        public new Task<IEnumerable<SocialGoal>> GetSocialGoalsAsync()
            => Task.FromResult<IEnumerable<SocialGoal>>(Goals.ToList());

        public new Task<ViewerGoalCompletion?> GetViewerGoalCompletionAsync(Guid goalId, string viewerId)
            => Task.FromResult(StoredCompletion(goalId, viewerId));

        public new Task SaveViewerGoalCompletionAsync(ViewerGoalCompletion completion)
        {
            CompletionSaveAttempts++;
            if (FailNextCompletionSaves > 0)
            {
                FailNextCompletionSaves--;
                throw new InvalidOperationException("simulated completion save failure");
            }
            if (completion.RewardApplied && FailNextAppliedSaves > 0)
            {
                FailNextAppliedSaves--;
                throw new InvalidOperationException("simulated completion save failure");
            }
            _completions[Key(completion.GoalId, completion.ViewerId)] = Clone(completion);
            return Task.CompletedTask;
        }

        public new Task<int> GetGoalCompletionCountAsync(Guid goalId)
            => Task.FromResult(_completions.Values.Count(c => c.GoalId == goalId));

        // Gamble: no "Gamble" game-setting row -> legacy min-bet fallback path.
        public new Task<CurrencyGameSetting?> GetCurrencyGameSettingAsync(string gameType)
            => Task.FromResult<CurrencyGameSetting?>(null);
    }

    private sealed class FaultCurrency499 : ICurrencyService
    {
        public Dictionary<string, int> Balances { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Add amounts that report failure by false (never throw).</summary>
        public HashSet<int> FailAddAmounts { get; } = new();
        /// <summary>When true, credits yield before landing so concurrent evaluations interleave.</summary>
        public bool DelayAdds { get; set; }
        public List<(string Username, string Platform, int Amount, string TransactionType)> AddAttempts { get; } = new();
        public List<(string Username, string Platform, int Amount, string TransactionType)> SuccessfulAdds { get; } = new();
        public List<CurrencyTransaction> Transactions { get; } = new();

        private static string Key(string u, string p) => $"{u}|{p}";
        private int GetSync(string u, string p) => Balances.TryGetValue(Key(u, p), out var b) ? b : 0;
        public int Balance(string u, string p) => GetSync(u, p);

        public Task<int> GetBalanceAsync(string username, string platform) => Task.FromResult(GetSync(username, platform));

        public Task<CurrencySetting?> GetSettingsAsync()
            => Task.FromResult<CurrencySetting?>(new CurrencySetting { CurrencyName = "Points" });

        public async Task<bool> AddCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Earn")
        {
            if (amount <= 0) return false; // production guard
            AddAttempts.Add((username, platform, amount, transactionType));
            if (DelayAdds) await Task.Yield();
            if (FailAddAmounts.Contains(amount)) return false; // transient fault: no credit, no throw
            SuccessfulAdds.Add((username, platform, amount, transactionType));
            Balances[Key(username, platform)] = GetSync(username, platform) + amount;
            Transactions.Add(new CurrencyTransaction
            {
                Username = username, Platform = platform, Amount = amount,
                TransactionType = transactionType, Reason = reason, Timestamp = DateTime.UtcNow,
            });
            return true;
        }

        public Task<bool> RemoveCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Spend")
        {
            if (amount <= 0) return Task.FromResult(false); // production guard
            if (GetSync(username, platform) < amount) return Task.FromResult(false);
            Balances[Key(username, platform)] = GetSync(username, platform) - amount;
            return Task.FromResult(true);
        }

        public Task SaveSettingsAsync(CurrencySetting settings) => Task.CompletedTask;
        public Task<IEnumerable<UserCurrency>> GetAllBalancesAsync(string username) => throw new NotImplementedException();
        public Task<bool> TransferCurrencyAsync(string fromUsername, string fromPlatform, string toUsername, string toPlatform, int amount) => throw new NotImplementedException();
        public Task<IEnumerable<UserCurrency>> GetLeaderboardAsync(int limit = 10, string? platform = null) => throw new NotImplementedException();
        public Task<IEnumerable<CurrencyTransaction>> GetTransactionHistoryAsync(string username, string? platform = null, int limit = 50)
            => Task.FromResult<IEnumerable<CurrencyTransaction>>(Transactions
                .Where(t => string.Equals(t.Username, username, StringComparison.OrdinalIgnoreCase)
                    && (platform == null || string.Equals(t.Platform, platform, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(t => t.Timestamp)
                .Take(limit)
                .ToList());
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

    private sealed class CapturingLogger499<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class CapturingEventBus499 : IEventBus
    {
        public List<IEvent> Published { get; } = new();
        public List<T> Of<T>() where T : class, IEvent => Published.OfType<T>().ToList();
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default) where TEvent : IEvent
        { Published.Add(@event); return Task.CompletedTask; }
        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default) where TEvent : IEvent
            => Task.FromResult(Guid.NewGuid());
        public void Unsubscribe(Guid subscriptionId) { }
        public int SubscriptionCount => 0;
    }

    public class DefaultProxyHandler499 : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => ProxyDefaults499.For(targetMethod?.ReturnType);
    }

    private static class ProxyDefaults499
    {
        public static object? For(Type? returnType)
        {
            if (returnType == null || returnType == typeof(void))
                return null;
            if (returnType == typeof(Task))
                return Task.CompletedTask;
            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var resultType = returnType.GetGenericArguments()[0];
                var fromResult = typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(resultType);
                return fromResult.Invoke(null, new object?[] { resultType.IsValueType ? Activator.CreateInstance(resultType) : null });
            }
            return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
        }
    }

    private static T Proxy<T>() where T : class
        => DispatchProxy.Create<T, DefaultProxyHandler499>();

    // ---------- !gamble: payout fails, refund succeeds ----------

    [Fact]
    public async Task Gamble_WhenPayoutFailsButRefundSucceeds_StakeRestoredOnceAndFailureReportedWithoutCritical()
    {
        var data = new FaultData499();
        var currency = new FaultCurrency499();
        // Win payout on a 100 bet is 200; the 100 stake refund must succeed.
        currency.FailAddAmounts.Add(200);
        var logger = new CapturingLogger499<CurrencyCommandService>();
        var service = new CurrencyCommandService(
            logger, currency,
            Proxy<ICurrencyRewardsService>(), Proxy<ICurrencyGameService>(),
            Proxy<ILoyaltyTierService>(), Proxy<ICurrencyBoostService>(),
            Proxy<ICurrencyAuctionService>(), Proxy<ICurrencyBankService>(),
            Proxy<ILinkCodeService>(), Proxy<IViewerStatusService>(),
            Proxy<ISocialGoalService>(), Proxy<IMultiPlatformBonusService>(),
            Proxy<ISeasonService>(), data);

        // The win flip is Random.Shared (50%): loop until a 200 payout attempt
        // is observed; the lose path never calls Add. 64 tries -> 2^-64 spurious.
        string? reply = null;
        var attempted = false;
        var addsBeforeWin = 0;
        for (var i = 0; i < 64 && !attempted; i++)
        {
            currency.Balances["alice|Twitch"] = 1000;
            var before = currency.AddAttempts.Count;
            reply = await service.ProcessCommandAsync("!gamble 100", "alice", "Twitch", false);
            if (currency.AddAttempts.Skip(before).Any(a => a.Amount == 200))
            {
                attempted = true;
                addsBeforeWin = before;
            }
        }

        Assert.True(attempted, "expected a win flip (payout attempt) within 64 tries");
        // Chat reports the payout failure + refund, never a win.
        Assert.Contains("payout failed", reply!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("refunded", reply!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("won 100", reply!, StringComparison.OrdinalIgnoreCase);
        // Stake restored exactly once: 1000 - 100 escrow + 100 refund.
        Assert.Equal(1000, currency.Balance("alice", "Twitch"));
        var winAdds = currency.AddAttempts.Skip(addsBeforeWin).ToList();
        Assert.Equal(new[] { 200, 100 }, winAdds.Select(a => a.Amount).ToArray());
        Assert.Single(currency.SuccessfulAdds, a => a.Amount == 100);
        // Refund-succeeded branch logs Warning, not Critical (Critical = both failed).
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Critical);
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning && e.Message.Contains("refunded", StringComparison.OrdinalIgnoreCase));
    }

    // ---------- SocialGoal: credit succeeds, save throws ----------

    private sealed record GoalFixture499(
        SocialGoalService Service, FaultData499 Data, FaultCurrency499 Currency,
        SocialGoal Goal, CapturingEventBus499 Bus, CapturingLogger499<SocialGoalService> Logger);

    private static GoalFixture499 CreateGoalFixture()
    {
        var data = new FaultData499();
        var goal = new SocialGoal
        {
            Name = "Bridge Builder",
            Description = "Link 2 platforms.",
            GoalType = "LinkedPlatforms",
            TargetCount = 2,
            RewardType = "Currency",
            RewardValue = 500,
            IsEnabled = true,
        };
        data.Goals.Add(goal);
        data.Linked.Add(new LinkedAccount { ViewerId = "viewer-1", Username = "alice", Platform = "Twitch" });
        data.Linked.Add(new LinkedAccount { ViewerId = "viewer-1", Username = "alice2", Platform = "Kick" });

        var currency = new FaultCurrency499();
        currency.Balances["alice|Twitch"] = 0;
        var bus = new CapturingEventBus499();
        var logger = new CapturingLogger499<SocialGoalService>();
        var service = new SocialGoalService(
            logger, data, Proxy<IViewerStatusService>(), currency,
            Proxy<ILinkedAccountService>(), bus);
        return new GoalFixture499(service, data, currency, goal, bus, logger);
    }

    private static async Task EvaluateToleratingSaveFaultAsync(GoalFixture499 f)
    {
        try
        {
            await f.Service.EvaluateViewerAsync("viewer-1", "alice", "Twitch");
        }
        catch (InvalidOperationException)
        {
            // Pre-fix behaviour propagates the save fault; the fix may contain
            // it per-goal. Either way the credit/ledger assertions below are
            // what pin the double-pay edge.
        }
    }

    [Fact]
    public async Task SocialGoal_WhenCreditSucceedsButSaveThrows_RetryDoesNotCreditAgainAndAnnouncesOnce()
    {
        var f = CreateGoalFixture();
        // Issue #518 order: the pending-marker save happens before the credit,
        // so the interrupted save is the RewardApplied=true one.
        f.Data.FailNextAppliedSaves = 1;

        await EvaluateToleratingSaveFaultAsync(f);

        // The credit landed even though persisting RewardApplied=true failed.
        Assert.Equal(500, f.Currency.Balance("alice", "Twitch"));
        Assert.Single(f.Currency.SuccessfulAdds, a => a.Amount == 500);
        Assert.Empty(f.Bus.Of<ViewerGoalCompletedEvent>());
        Assert.Contains(f.Logger.Entries, e =>
            e.Level == LogLevel.Critical
            && e.Message.Contains("will not credit again", StringComparison.OrdinalIgnoreCase));
        var stored = f.Data.StoredCompletion(f.Goal.Id, "viewer-1");
        Assert.True(stored == null || !stored.RewardApplied,
            "the failed save must not have persisted RewardApplied=true");
        // The durable pending marker (not just the in-memory mark) is held.
        Assert.True(stored is { RewardCreditPending: true });

        // Fault clears: retry must complete the reward WITHOUT crediting again,
        // and the announcement must match the single credit.
        await f.Service.EvaluateViewerAsync("viewer-1", "alice", "Twitch");

        Assert.Equal(500, f.Currency.Balance("alice", "Twitch")); // no double pay
        Assert.Single(f.Currency.SuccessfulAdds, a => a.Amount == 500);
        Assert.Single(f.Currency.AddAttempts, a => a.Amount == 500); // not even re-attempted
        Assert.True(f.Data.StoredCompletion(f.Goal.Id, "viewer-1")!.RewardApplied);
        var events = f.Bus.Of<ViewerGoalCompletedEvent>();
        Assert.Single(events);
        Assert.Equal("Bridge Builder", events[0].GoalName);

        // A further evaluation stays idempotent.
        await f.Service.EvaluateViewerAsync("viewer-1", "alice", "Twitch");
        Assert.Equal(500, f.Currency.Balance("alice", "Twitch"));
        Assert.Single(f.Bus.Of<ViewerGoalCompletedEvent>());
    }

    [Fact]
    public async Task SocialGoal_WhenEvaluationsRunConcurrently_CreditsAndAnnouncesExactlyOnce()
    {
        var f = CreateGoalFixture();
        f.Currency.DelayAdds = true;

        // Both evaluations start before either credit lands; the second must
        // re-check under the gate and observe the persisted completion.
        var first = f.Service.EvaluateViewerAsync("viewer-1", "alice", "Twitch");
        var second = f.Service.EvaluateViewerAsync("viewer-1", "alice", "Twitch");
        await Task.WhenAll(first, second);

        Assert.Equal(500, f.Currency.Balance("alice", "Twitch"));
        Assert.Single(f.Currency.SuccessfulAdds, a => a.Amount == 500);
        Assert.Single(f.Bus.Of<ViewerGoalCompletedEvent>());
        Assert.True(f.Data.StoredCompletion(f.Goal.Id, "viewer-1")!.RewardApplied);
    }

    [Fact]
    public async Task SocialGoal_WhenSaveThrowsTwice_RetriesStillCreditOnlyOnce()
    {
        var f = CreateGoalFixture();
        f.Data.FailNextAppliedSaves = 2;

        await EvaluateToleratingSaveFaultAsync(f);
        await EvaluateToleratingSaveFaultAsync(f);

        Assert.Equal(500, f.Currency.Balance("alice", "Twitch"));
        Assert.Single(f.Currency.SuccessfulAdds, a => a.Amount == 500);
        Assert.Empty(f.Bus.Of<ViewerGoalCompletedEvent>());

        await f.Service.EvaluateViewerAsync("viewer-1", "alice", "Twitch");

        Assert.Equal(500, f.Currency.Balance("alice", "Twitch"));
        Assert.Single(f.Currency.SuccessfulAdds, a => a.Amount == 500);
        Assert.Single(f.Bus.Of<ViewerGoalCompletedEvent>());
        Assert.True(f.Data.StoredCompletion(f.Goal.Id, "viewer-1")!.RewardApplied);
    }
}
