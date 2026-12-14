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
/// Issue #518 (#513 follow-up): SocialGoal currency reward durability across
/// a process restart. The credit lands but persisting RewardApplied=true is
/// interrupted and the process restarts (simulated by a NEW SocialGoalService
/// instance over the same data/currency stores, so the in-memory
/// _creditedAwaitingPersist mark from issue #499 is gone). The reward must
/// not be credited a second time after the restart.
/// </summary>
public class Issue518SocialGoalRestartDurabilityTests
{
    // ---------- fakes (modelled on Issue499 fixtures) ----------

    private sealed class RestartData518 : Wave2TestDataService, IDataService
    {
        public List<LinkedAccount> Linked { get; } = new();
        public List<ViewerPlatformStatus> Statuses { get; } = new();
        public List<SocialGoal> Goals { get; } = new();
        private readonly Dictionary<string, ViewerGoalCompletion> _completions = new();

        /// <summary>Number of upcoming RewardApplied=true saves that throw.</summary>
        public int FailNextAppliedSaves { get; set; }
        /// <summary>Number of upcoming saves of any kind that throw (write-ahead fault).</summary>
        public int FailNextCompletionSaves { get; set; }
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

        /// <summary>Seeds a completion row directly (recovery fixtures).</summary>
        public void SeedCompletion(ViewerGoalCompletion completion)
            => _completions[Key(completion.GoalId, completion.ViewerId)] = Clone(completion);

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
    }

    private sealed class RestartCurrency518 : ICurrencyService
    {
        public Dictionary<string, int> Balances { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(string Username, string Platform, int Amount, string TransactionType)> AddAttempts { get; } = new();
        public List<(string Username, string Platform, int Amount, string TransactionType)> SuccessfulAdds { get; } = new();
        public List<CurrencyTransaction> Transactions { get; } = new();
        /// <summary>When true, history reads fail (ledger-unavailable recovery path).</summary>
        public bool ThrowOnHistory { get; set; }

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
            SuccessfulAdds.Add((username, platform, amount, transactionType));
            Balances[Key(username, platform)] = GetSync(username, platform) + amount;
            Transactions.Add(new CurrencyTransaction
            {
                Username = username,
                Platform = platform,
                Amount = amount,
                TransactionType = transactionType,
                Reason = reason,
                Timestamp = DateTime.UtcNow,
            });
            return Task.FromResult(true);
        }

        public Task<bool> RemoveCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Spend")
        {
            if (amount <= 0) return Task.FromResult(false);
            if (GetSync(username, platform) < amount) return Task.FromResult(false);
            Balances[Key(username, platform)] = GetSync(username, platform) - amount;
            return Task.FromResult(true);
        }

        public Task<IEnumerable<CurrencyTransaction>> GetTransactionHistoryAsync(string username, string? platform = null, int limit = 50)
            => ThrowOnHistory
                ? throw new InvalidOperationException("simulated ledger read failure")
                : Task.FromResult<IEnumerable<CurrencyTransaction>>(Transactions
                .Where(t => string.Equals(t.Username, username, StringComparison.OrdinalIgnoreCase)
                    && (platform == null || string.Equals(t.Platform, platform, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(t => t.Timestamp)
                .Take(limit)
                .ToList());

        public Task SaveSettingsAsync(CurrencySetting settings) => Task.CompletedTask;
        public Task<IEnumerable<UserCurrency>> GetAllBalancesAsync(string username) => throw new NotImplementedException();
        public Task<bool> TransferCurrencyAsync(string fromUsername, string fromPlatform, string toUsername, string toPlatform, int amount) => throw new NotImplementedException();
        public Task<IEnumerable<UserCurrency>> GetLeaderboardAsync(int limit = 10, string? platform = null) => throw new NotImplementedException();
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

    private sealed class CapturingLogger518<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class CapturingEventBus518 : IEventBus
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

    public class DefaultProxyHandler518 : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => ProxyDefaults518.For(targetMethod?.ReturnType);
    }

    private static class ProxyDefaults518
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
        => DispatchProxy.Create<T, DefaultProxyHandler518>();

    // ---------- fixture ----------

    private sealed record RestartFixture(
        RestartData518 Data, RestartCurrency518 Currency, SocialGoal Goal);

    private static RestartFixture CreateFixture()
    {
        var data = new RestartData518();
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

        var currency = new RestartCurrency518();
        currency.Balances["alice|Twitch"] = 0;
        return new RestartFixture(data, currency, goal);
    }

    private static SocialGoalService CreateService(RestartFixture f, CapturingEventBus518 bus,
        CapturingLogger518<SocialGoalService>? logger = null)
        => new(logger ?? new CapturingLogger518<SocialGoalService>(), f.Data,
            Proxy<IViewerStatusService>(), f.Currency,
            Proxy<ILinkedAccountService>(), bus);

    // ---------- restart after credit, save interrupted ----------

    [Fact]
    public async Task SocialGoal_RestartAfterCreditWithInterruptedSave_DoesNotCreditAgain()
    {
        var f = CreateFixture();
        f.Data.FailNextAppliedSaves = 1;

        // First process: credit lands, persisting RewardApplied=true fails.
        var bus1 = new CapturingEventBus518();
        var service1 = CreateService(f, bus1);
        await service1.EvaluateViewerAsync("viewer-1", "alice", "Twitch");

        Assert.Equal(500, f.Currency.Balance("alice", "Twitch"));
        Assert.Single(f.Currency.SuccessfulAdds, a => a.Amount == 500);
        Assert.Empty(bus1.Of<ViewerGoalCompletedEvent>());
        // The durable write-ahead marker is what survives the restart.
        var pending = f.Data.StoredCompletion(f.Goal.Id, "viewer-1");
        Assert.NotNull(pending);
        Assert.False(pending!.RewardApplied);
        Assert.True(pending.RewardCreditPending);

        // Restart: a NEW service instance over the same stores — the #499
        // in-memory credited mark is gone with the old process.
        var bus2 = new CapturingEventBus518();
        var service2 = CreateService(f, bus2);
        await service2.EvaluateViewerAsync("viewer-1", "alice", "Twitch");

        // No double-pay across the restart; exactly one credit overall.
        Assert.Equal(500, f.Currency.Balance("alice", "Twitch"));
        Assert.Single(f.Currency.SuccessfulAdds, a => a.Amount == 500);
        Assert.Single(f.Currency.AddAttempts, a => a.Amount == 500);
        Assert.True(f.Data.StoredCompletion(f.Goal.Id, "viewer-1")!.RewardApplied);
        Assert.False(f.Data.StoredCompletion(f.Goal.Id, "viewer-1")!.RewardCreditPending);
        Assert.Single(bus2.Of<ViewerGoalCompletedEvent>());
    }

    // ---------- pending-marker recovery paths ----------

    private void SeedPendingCompletion(RestartFixture f)
        => f.Data.SeedCompletion(new ViewerGoalCompletion
        {
            GoalId = f.Goal.Id,
            ViewerId = "viewer-1",
            Username = "alice",
            Platform = "Twitch",
            RewardApplied = false,
            RewardCreditPending = true,
        });

    [Fact]
    public async Task SocialGoal_PendingMarkerButCreditNeverLanded_RecoveryCreditsExactlyOnce()
    {
        var f = CreateFixture();
        // Previous process died after the write-ahead marker, before the credit.
        SeedPendingCompletion(f);
        Assert.Equal(0, f.Currency.Balance("alice", "Twitch"));
        Assert.Empty(f.Currency.Transactions);

        var bus = new CapturingEventBus518();
        var service = CreateService(f, bus);
        await service.EvaluateViewerAsync("viewer-1", "alice", "Twitch");

        // Ledger shows no credit, so recovery discharges the intent exactly once.
        Assert.Equal(500, f.Currency.Balance("alice", "Twitch"));
        Assert.Single(f.Currency.AddAttempts, a => a.Amount == 500);
        Assert.Single(f.Currency.SuccessfulAdds, a => a.Amount == 500);
        var stored = f.Data.StoredCompletion(f.Goal.Id, "viewer-1")!;
        Assert.True(stored.RewardApplied);
        Assert.False(stored.RewardCreditPending);
        Assert.Single(bus.Of<ViewerGoalCompletedEvent>());

        // And it stays idempotent afterwards.
        await service.EvaluateViewerAsync("viewer-1", "alice", "Twitch");
        Assert.Equal(500, f.Currency.Balance("alice", "Twitch"));
        Assert.Single(bus.Of<ViewerGoalCompletedEvent>());
    }

    [Fact]
    public async Task SocialGoal_PendingMarkerWithLedgerUnavailable_FinalizesWithoutCrediting()
    {
        var f = CreateFixture();
        SeedPendingCompletion(f);
        // Credit landed before the restart (balance moved) but the ledger
        // cannot be read now: recovery must never guess-credit.
        f.Currency.Balances["alice|Twitch"] = 500;
        f.Currency.ThrowOnHistory = true;

        var bus = new CapturingEventBus518();
        var service = CreateService(f, bus);
        await service.EvaluateViewerAsync("viewer-1", "alice", "Twitch");

        Assert.Equal(500, f.Currency.Balance("alice", "Twitch"));
        Assert.Empty(f.Currency.AddAttempts);
        var stored = f.Data.StoredCompletion(f.Goal.Id, "viewer-1")!;
        Assert.True(stored.RewardApplied);
        Assert.False(stored.RewardCreditPending);
        Assert.Single(bus.Of<ViewerGoalCompletedEvent>());
    }

    [Fact]
    public async Task SocialGoal_WriteAheadMarkerSaveFails_NoCreditAttemptedAndRetryPaysOnce()
    {
        var f = CreateFixture();
        f.Data.FailNextCompletionSaves = 1; // the write-ahead save throws
        var bus = new CapturingEventBus518();
        var logger = new CapturingLogger518<SocialGoalService>();
        var service = CreateService(f, bus, logger);

        await service.EvaluateViewerAsync("viewer-1", "alice", "Twitch");

        // No durable intent → no credit attempt at all (never credit blind).
        Assert.Equal(0, f.Currency.Balance("alice", "Twitch"));
        Assert.Empty(f.Currency.AddAttempts);
        Assert.Empty(bus.Of<ViewerGoalCompletedEvent>());
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Critical
            && e.Message.Contains("was NOT credited", StringComparison.OrdinalIgnoreCase));

        // Fault clears: the retry writes the marker, credits once, announces once.
        await service.EvaluateViewerAsync("viewer-1", "alice", "Twitch");

        Assert.Equal(500, f.Currency.Balance("alice", "Twitch"));
        Assert.Single(f.Currency.AddAttempts, a => a.Amount == 500);
        Assert.Single(f.Currency.SuccessfulAdds, a => a.Amount == 500);
        Assert.True(f.Data.StoredCompletion(f.Goal.Id, "viewer-1")!.RewardApplied);
        Assert.Single(bus.Of<ViewerGoalCompletedEvent>());
    }
}
