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
/// Issue #466: two AddCurrencyAsync call sites outside CurrencyGameService
/// discard the bool (production reports a failed credit as false and never
/// throws for DB faults):
///
/// 1. CurrencyCommandService.HandleGamble win path escrows the stake (checked),
///    then discards the payout result and still announces
///    "won ... New balance: ..." — a failed credit destroys the stake while
///    chat announces the win.
/// 2. SocialGoalService persists the completion with RewardApplied=true BEFORE
///    the credit, discards the credit result, logs completion and publishes
///    ViewerGoalCompletedEvent regardless — a failed credit permanently loses
///    the reward because the completion row claims it was applied.
///
/// Desired behaviour (house pattern, #130/#456): check the bool; never announce
/// success on a failed credit; a failed goal reward stays retryable
/// (no RewardApplied=true row claiming a credit that never landed).
/// </summary>
public class Issue466DiscardedCreditFailureTests
{
    // ---------- fakes ----------

    private sealed class FaultData466 : Wave2TestDataService, IDataService
    {
        public List<LinkedAccount> Linked { get; } = new();
        public List<ViewerPlatformStatus> Statuses { get; } = new();
        public List<SocialGoal> Goals { get; } = new();
        private readonly Dictionary<string, ViewerGoalCompletion> _completions = new();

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
            _completions[Key(completion.GoalId, completion.ViewerId)] = Clone(completion);
            return Task.CompletedTask;
        }

        public new Task<int> GetGoalCompletionCountAsync(Guid goalId)
            => Task.FromResult(_completions.Values.Count(c => c.GoalId == goalId));

        // Gamble: no "Gamble" game-setting row -> legacy min-bet fallback path.
        public new Task<CurrencyGameSetting?> GetCurrencyGameSettingAsync(string gameType)
            => Task.FromResult<CurrencyGameSetting?>(null);
    }

    private sealed class FaultCurrency466 : ICurrencyService
    {
        public Dictionary<string, int> Balances { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>When true, every AddCurrencyAsync reports failure by false (never throws).</summary>
        public bool FailAdds { get; set; }
        public List<(string Username, string Platform, int Amount, string TransactionType)> AddAttempts { get; } = new();
        public List<(string Username, string Platform, int Amount, string TransactionType)> SuccessfulAdds { get; } = new();

        private static string Key(string u, string p) => $"{u}|{p}";
        private int GetSync(string u, string p) => Balances.TryGetValue(Key(u, p), out var b) ? b : 0;
        public int Balance(string u, string p) => GetSync(u, p);

        public Task<int> GetBalanceAsync(string username, string platform) => Task.FromResult(GetSync(username, platform));

        public Task<CurrencySetting?> GetSettingsAsync()
            => Task.FromResult<CurrencySetting?>(new CurrencySetting { CurrencyName = "Points" });

        public Task<bool> AddCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Earn")
        {
            if (amount <= 0) return Task.FromResult(false); // production guard
            AddAttempts.Add((username, platform, amount, transactionType));
            if (FailAdds) return Task.FromResult(false); // transient DB fault: no credit, no throw
            SuccessfulAdds.Add((username, platform, amount, transactionType));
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

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class CapturingEventBus466 : IEventBus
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

    /// <summary>Untouched dependencies return defaults (Task.FromResult(default)).</summary>
    public class DefaultProxyHandler : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => ProxyDefaults.For(targetMethod?.ReturnType);
    }

    private static class ProxyDefaults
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
        => DispatchProxy.Create<T, DefaultProxyHandler>();

    // ---------- !gamble ----------

    private static (CurrencyCommandService Service, FaultCurrency466 Currency, CapturingLogger<CurrencyCommandService> Logger)
        CreateGambleFixture()
    {
        var data = new FaultData466();
        var currency = new FaultCurrency466();
        var logger = new CapturingLogger<CurrencyCommandService>();
        var service = new CurrencyCommandService(
            logger, currency,
            Proxy<ICurrencyRewardsService>(), Proxy<ICurrencyGameService>(),
            Proxy<ILoyaltyTierService>(), Proxy<ICurrencyBoostService>(),
            Proxy<ICurrencyAuctionService>(), Proxy<ICurrencyBankService>(),
            Proxy<ILinkCodeService>(), Proxy<IViewerStatusService>(),
            Proxy<ISocialGoalService>(), Proxy<IMultiPlatformBonusService>(),
            Proxy<ISeasonService>(), data);
        return (service, currency, logger);
    }

    /// <summary>
    /// The win flip is Random.Shared (50%), so loop until an AddCurrencyAsync
    /// payout attempt (200 on a 100 bet) is observed; the lose path never calls
    /// Add. Balance is reset before every try. 64 tries make a spurious
    /// no-win outcome a 2^-64 event.
    /// </summary>
    private static async Task<(string? Reply, bool WinAttempted)> GambleUntilWinAttemptAsync(
        CurrencyCommandService service, FaultCurrency466 currency, string username)
    {
        for (var i = 0; i < 64; i++)
        {
            currency.Balances[$"{username}|Twitch"] = 1000;
            var before = currency.AddAttempts.Count;
            var reply = await service.ProcessCommandAsync("!gamble 100", username, "Twitch", false);
            if (currency.AddAttempts.Skip(before).Any(a => a.Amount == 200))
                return (reply, true);
        }
        return (null, false);
    }

    [Fact]
    public async Task Gamble_WhenWinPayoutCreditFails_DoesNotAnnounceAWin()
    {
        var (service, currency, _) = CreateGambleFixture();
        currency.FailAdds = true; // payout (and any compensating credit) reports false

        var (reply, attempted) = await GambleUntilWinAttemptAsync(service, currency, "alice");

        Assert.True(attempted, "expected a win flip (payout attempt) within 64 tries");
        // Honest failure, not "won 100 ... New balance: 900".
        Assert.Contains("fail", reply!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(900, currency.Balance("alice", "Twitch")); // stake escrowed, no credit landed
        Assert.Empty(currency.SuccessfulAdds);
    }

    [Fact]
    public async Task Gamble_WhenWinPayoutSucceeds_AnnouncesWinAndCreditsPayout()
    {
        var (service, currency, _) = CreateGambleFixture();
        currency.FailAdds = false;

        var (reply, attempted) = await GambleUntilWinAttemptAsync(service, currency, "alice");

        Assert.True(attempted, "expected a win flip (payout attempt) within 64 tries");
        Assert.Contains("won 100", reply!);
        Assert.Equal(1100, currency.Balance("alice", "Twitch")); // 1000 - 100 stake + 200 payout
        Assert.Single(currency.SuccessfulAdds, a => a.Amount == 200);
    }

    // ---------- SocialGoal reward ----------

    private sealed record GoalFixture(
        SocialGoalService Service, FaultData466 Data, FaultCurrency466 Currency,
        SocialGoal Goal, CapturingEventBus466 Bus, CapturingLogger<SocialGoalService> Logger);

    private static GoalFixture CreateGoalFixture()
    {
        var data = new FaultData466();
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

        var currency = new FaultCurrency466();
        currency.Balances["alice|Twitch"] = 0;
        var bus = new CapturingEventBus466();
        var logger = new CapturingLogger<SocialGoalService>();
        var service = new SocialGoalService(
            logger, data, Proxy<IViewerStatusService>(), currency,
            Proxy<ILinkedAccountService>(), bus);
        return new GoalFixture(service, data, currency, goal, bus, logger);
    }

    [Fact]
    public async Task SocialGoal_WhenRewardCreditFails_StaysRetryableAndRetryPaysExactlyOnce()
    {
        var f = CreateGoalFixture();
        f.Currency.FailAdds = true;

        await f.Service.EvaluateViewerAsync("viewer-1", "alice", "Twitch");

        Assert.Equal(0, f.Currency.Balance("alice", "Twitch")); // nothing credited
        Assert.Empty(f.Currency.SuccessfulAdds);
        // The completion must not claim a reward that never landed.
        var stored = f.Data.StoredCompletion(f.Goal.Id, "viewer-1");
        Assert.True(stored == null || !stored.RewardApplied,
            "failed credit must not persist RewardApplied=true — the reward would never be retried");
        Assert.Empty(f.Bus.Of<ViewerGoalCompletedEvent>());
        Assert.Contains(f.Logger.Entries, e =>
            (e.Level == LogLevel.Critical || e.Level == LogLevel.Error)
            && e.Message.Contains("reward", StringComparison.OrdinalIgnoreCase));

        // Transient fault clears: the next evaluation must complete the reward once.
        f.Currency.FailAdds = false;
        await f.Service.EvaluateViewerAsync("viewer-1", "alice", "Twitch");

        Assert.Equal(500, f.Currency.Balance("alice", "Twitch"));
        Assert.Single(f.Currency.SuccessfulAdds, a => a.Amount == 500);
        Assert.True(f.Data.StoredCompletion(f.Goal.Id, "viewer-1")!.RewardApplied);
        Assert.Single(f.Bus.Of<ViewerGoalCompletedEvent>());
    }

    [Fact]
    public async Task SocialGoal_WhenRewardCreditSucceeds_PaysOnceAndIsIdempotent()
    {
        var f = CreateGoalFixture();
        f.Currency.FailAdds = false;

        await f.Service.EvaluateViewerAsync("viewer-1", "alice", "Twitch");
        Assert.Equal(500, f.Currency.Balance("alice", "Twitch"));
        Assert.True(f.Data.StoredCompletion(f.Goal.Id, "viewer-1")!.RewardApplied);
        Assert.Single(f.Bus.Of<ViewerGoalCompletedEvent>());

        await f.Service.EvaluateViewerAsync("viewer-1", "alice", "Twitch");
        Assert.Equal(500, f.Currency.Balance("alice", "Twitch")); // no double pay
        Assert.Single(f.Bus.Of<ViewerGoalCompletedEvent>());
    }
}
