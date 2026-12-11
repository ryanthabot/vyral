using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Currency;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.EventBus.Events;
using VyralBot.Data;
using VyralBot.Data.Entities;
using VyralBot.UI.Services;
using VyralBot.Workflows.Models;
using VyralBot.Workflows.Nodes;
using VyralBot.Workflows.Persistence;
using VyralBot.Workflows.Runtime;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #3: make !redeem atomic and fan it out.
///  • CurrencyRewardsService.RedeemRewardAsync deducts BEFORE saving; if a
///    save throws, the viewer must be refunded exactly once, no redemption
///    row may remain counted as a success, and no event may be published.
///  • A successful auto-approved redeem publishes exactly one
///    CurrencyRewardRedeemedEvent AFTER the durable saves; an
///    approval-required reward publishes exactly one, from
///    ApproveRedemptionAsync. WorkflowTriggerService dispatches both as
///    the canonical "rewardredeemed" workflow key (same shape as the
///    native Twitch/Kick redeems).
/// </summary>
public class CurrencyRedeemAtomicityTests
{
    private static CurrencyReward MakeReward() => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Name = "Hydrate",
        Cost = 100,
        IsEnabled = true,
        RequiresApproval = false,
        Cooldown = 0,
        MaxRedemptionsPerUser = 0,
        MaxRedemptionsTotal = 0,
        CurrentRedemptions = 0
    };

    private static (CurrencyRewardsService Service, RedeemAtomicityDataService Data, RedeemAtomicityCurrencyService Currency)
        MakeService(CurrencyReward reward, IEventBus? bus = null)
    {
        var data = new RedeemAtomicityDataService { Reward = reward };
        var currency = new RedeemAtomicityCurrencyService();
        currency.Balances["alice|Twitch"] = 500;
        var service = new CurrencyRewardsService(
            NullLogger<CurrencyRewardsService>.Instance, data, currency, bus);
        return (service, data, currency);
    }

    // ==================================================================
    // Atomicity: refund + cleanup on post-deduction save failures
    // ==================================================================

    [Fact]
    public async Task Redeem_WhenRedemptionSaveThrows_RefundsViewerAndReturnsNull()
    {
        var reward = MakeReward();
        var bus = new CurrencyRedeemRecordingBus();
        var (service, data, currency) = MakeService(reward, bus);
        data.ThrowOnSaveRedemption = true;

        var result = await service.RedeemRewardAsync(reward.Id, "alice", "Twitch", "still water");

        Assert.Null(result);
        // Refunded exactly once: 500 - 100 (spend) + 100 (refund) = 500.
        Assert.Equal(500, currency.Balances["alice|Twitch"]);
        Assert.Single(currency.Removes);
        var refund = Assert.Single(currency.Adds);
        Assert.Equal(100, refund.Amount);
        Assert.Equal("Refund", refund.TransactionType);
        Assert.Empty(data.Redemptions);
        Assert.Empty(bus.Published);
    }

    [Fact]
    public async Task Redeem_WhenRewardCounterSaveThrows_RefundsDeletesRowAndReturnsNull()
    {
        var reward = MakeReward();
        var bus = new CurrencyRedeemRecordingBus();
        var (service, data, currency) = MakeService(reward, bus);
        data.ThrowOnSaveReward = true; // redemption row saves, counter save throws

        var result = await service.RedeemRewardAsync(reward.Id, "alice", "Twitch", "still water");

        Assert.Null(result);
        Assert.Equal(500, currency.Balances["alice|Twitch"]);
        Assert.Single(currency.Removes);
        Assert.Single(currency.Adds); // exactly one compensating refund
        Assert.Equal(0, reward.CurrentRedemptions);
        // The half-saved row must not remain counted as a successful redeem.
        Assert.Empty(data.Redemptions);
        Assert.Empty(bus.Published);
    }

    // ==================================================================
    // Success: charged once, saved once, published exactly once
    // ==================================================================

    [Fact]
    public async Task Redeem_WhenSavesSucceed_ChargesOnceSavesRedemptionAndPublishesOnce()
    {
        var reward = MakeReward();
        var bus = new CurrencyRedeemRecordingBus();
        var (service, data, currency) = MakeService(reward, bus);

        var result = await service.RedeemRewardAsync(reward.Id, "alice", "Twitch", "still water");

        Assert.NotNull(result);
        Assert.Equal(400, currency.Balances["alice|Twitch"]);
        Assert.Single(currency.Removes);
        Assert.Empty(currency.Adds);
        var saved = Assert.Single(data.Redemptions);
        Assert.Equal(result, saved.Id);
        Assert.Equal(1, reward.CurrentRedemptions);

        var evt = Assert.Single(bus.Published);
        Assert.Equal(reward.Id, evt.RewardId);
        Assert.Equal(result, evt.RedemptionId);
        Assert.Equal("Hydrate", evt.RewardName);
        Assert.Equal("alice", evt.Username);
        Assert.Equal("Twitch", evt.Platform);
        Assert.Equal("Twitch", evt.Source);
        Assert.Equal(100, evt.Cost);
        Assert.Equal("still water", evt.UserInput);
    }

    // ==================================================================
    // Gates: no charge, no row, no event
    // ==================================================================

    [Fact]
    public async Task Redeem_InsufficientBalance_NoChargeNoRowNoEvent()
    {
        var reward = MakeReward();
        var bus = new CurrencyRedeemRecordingBus();
        var (service, data, currency) = MakeService(reward, bus);
        currency.Balances["alice|Twitch"] = 50;

        var result = await service.RedeemRewardAsync(reward.Id, "alice", "Twitch");

        Assert.Null(result);
        Assert.Equal(50, currency.Balances["alice|Twitch"]);
        Assert.Empty(currency.Removes);
        Assert.Empty(currency.Adds);
        Assert.Empty(data.Redemptions);
        Assert.Empty(bus.Published);
    }

    [Fact]
    public async Task Redeem_DisabledReward_NoChargeNoRowNoEvent()
    {
        var reward = MakeReward();
        reward.IsEnabled = false;
        var bus = new CurrencyRedeemRecordingBus();
        var (service, data, currency) = MakeService(reward, bus);

        var result = await service.RedeemRewardAsync(reward.Id, "alice", "Twitch");

        Assert.Null(result);
        Assert.Equal(500, currency.Balances["alice|Twitch"]);
        Assert.Empty(currency.Removes);
        Assert.Empty(data.Redemptions);
        Assert.Empty(bus.Published);
    }

    [Fact]
    public async Task Redeem_RewardNotFound_NoChargeNoRowNoEvent()
    {
        var reward = MakeReward();
        var bus = new CurrencyRedeemRecordingBus();
        var (service, data, currency) = MakeService(reward, bus);

        var result = await service.RedeemRewardAsync("no-such-reward", "alice", "Twitch");

        Assert.Null(result);
        Assert.Equal(500, currency.Balances["alice|Twitch"]);
        Assert.Empty(currency.Removes);
        Assert.Empty(data.Redemptions);
        Assert.Empty(bus.Published);
    }

    [Fact]
    public async Task Redeem_CooldownActive_NoChargeNoRowNoEvent()
    {
        var reward = MakeReward();
        reward.Cooldown = 60;
        var bus = new CurrencyRedeemRecordingBus();
        var (service, data, currency) = MakeService(reward, bus);
        data.Redemptions.Add(SeedRedemption(reward));

        var result = await service.RedeemRewardAsync(reward.Id, "alice", "Twitch");

        Assert.Null(result);
        Assert.Equal(500, currency.Balances["alice|Twitch"]);
        Assert.Empty(currency.Removes);
        Assert.Single(data.Redemptions); // only the seed row
        Assert.Empty(bus.Published);
    }

    [Fact]
    public async Task Redeem_PerUserLimitReached_NoChargeNoRowNoEvent()
    {
        var reward = MakeReward();
        reward.MaxRedemptionsPerUser = 1;
        var bus = new CurrencyRedeemRecordingBus();
        var (service, data, currency) = MakeService(reward, bus);
        data.Redemptions.Add(SeedRedemption(reward));

        var result = await service.RedeemRewardAsync(reward.Id, "alice", "Twitch");

        Assert.Null(result);
        Assert.Equal(500, currency.Balances["alice|Twitch"]);
        Assert.Empty(currency.Removes);
        Assert.Single(data.Redemptions); // only the seed row
        Assert.Empty(bus.Published);
    }

    private static CurrencyRedemption SeedRedemption(CurrencyReward reward) => new()
    {
        RewardId = reward.Id,
        RewardName = reward.Name,
        Username = "alice",
        Platform = "Twitch",
        Cost = reward.Cost,
        Status = "Approved",
        RedeemedAt = DateTime.UtcNow
    };

    // ==================================================================
    // Approval-required rewards: publish on approve only, never on reject
    // ==================================================================

    [Fact]
    public async Task Redeem_RequiresApproval_NoEventOnRedeem_ExactlyOneOnApprove()
    {
        var reward = MakeReward();
        reward.RequiresApproval = true;
        var bus = new CurrencyRedeemRecordingBus();
        var (service, data, currency) = MakeService(reward, bus);

        var result = await service.RedeemRewardAsync(reward.Id, "alice", "Twitch", "still water");

        Assert.NotNull(result);
        Assert.Equal(400, currency.Balances["alice|Twitch"]);
        Assert.Equal("Pending", Assert.Single(data.Redemptions).Status);
        Assert.Empty(bus.Published);

        Assert.True(await service.ApproveRedemptionAsync(result!, "mod1"));

        var evt = Assert.Single(bus.Published);
        Assert.Equal(result, evt.RedemptionId);
        Assert.Equal("Hydrate", evt.RewardName);
        Assert.Equal("alice", evt.Username);
        Assert.Equal("Twitch", evt.Platform);
        Assert.Equal(100, evt.Cost);
        Assert.Equal("still water", evt.UserInput);

        // Second approval is a no-op (status guard): no duplicate event.
        Assert.False(await service.ApproveRedemptionAsync(result!, "mod1"));
        Assert.Single(bus.Published);
    }

    [Fact]
    public async Task RejectRedemption_NoEvent_AndRefundUnchanged()
    {
        var reward = MakeReward();
        reward.RequiresApproval = true;
        var bus = new CurrencyRedeemRecordingBus();
        var (service, _, currency) = MakeService(reward, bus);

        var result = await service.RedeemRewardAsync(reward.Id, "alice", "Twitch");

        Assert.NotNull(result);
        Assert.True(await service.RejectRedemptionAsync(result!, "mod1"));

        Assert.Equal(500, currency.Balances["alice|Twitch"]); // existing reject refund
        Assert.Empty(bus.Published);
    }

    // ==================================================================
    // End-to-end: the published event reaches the workflow dispatch as
    // the canonical "rewardredeemed" key with the native variable shape.
    // ==================================================================

    [Fact]
    public async Task SuccessfulRedeem_FiresRewardRedeemedWorkflow_WithNativeVariables()
    {
        await using var h = new RedeemWorkflowHarness();
        var reward = MakeReward();
        h.Data.Reward = reward;
        var currency = new RedeemAtomicityCurrencyService();
        currency.Balances["alice|Twitch"] = 500;
        h.Data.WorkflowRows.Add(EventWorkflowRow(
            "rewardredeemed", "{username}|{platform}|{reward}|{cost}|{args}|{userId}|{eventType}"));
        await h.Triggers.StartAsync();

        var service = new CurrencyRewardsService(
            NullLogger<CurrencyRewardsService>.Instance, h.Data, currency, h.Bus);
        var result = await service.RedeemRewardAsync(reward.Id, "alice", "Twitch", "still water");

        Assert.NotNull(result);
        var sent = await h.Twitch.NextSend.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("alice|Twitch|Hydrate|100|still water|alice|rewardredeemed", sent);
    }

    [Fact]
    public async Task ApprovalRequiredRedeem_FiresWorkflowOnlyAfterApproval()
    {
        await using var h = new RedeemWorkflowHarness();
        var reward = MakeReward();
        reward.RequiresApproval = true;
        h.Data.Reward = reward;
        var currency = new RedeemAtomicityCurrencyService();
        currency.Balances["alice|Twitch"] = 500;
        h.Data.WorkflowRows.Add(EventWorkflowRow(
            "rewardredeemed", "{username}|{platform}|{reward}|{cost}|{args}|{userId}|{eventType}"));
        await h.Triggers.StartAsync();

        var service = new CurrencyRewardsService(
            NullLogger<CurrencyRewardsService>.Instance, h.Data, currency, h.Bus);
        var result = await service.RedeemRewardAsync(reward.Id, "alice", "Twitch", "still water");

        Assert.NotNull(result);
        // Bounded negative window: no workflow fires before approval.
        await Task.Delay(300);
        Assert.Empty(h.Twitch.SentMessages);

        Assert.True(await service.ApproveRedemptionAsync(result!, "mod1"));
        var sent = await h.Twitch.NextSend.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("alice|Twitch|Hydrate|100|still water|alice|rewardredeemed", sent);
    }

    private static WorkflowEntity EventWorkflowRow(string eventType, string text)
    {
        var send = new WorkflowNode
        {
            Type = "send_message",
            Config = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["text"] = text
            }
        };
        var workflow = new Workflow
        {
            Name = "Redeem " + eventType,
            Trigger = new WorkflowTrigger
            {
                Type = WorkflowTriggerTypes.Event,
                EventType = eventType
            },
            Nodes = { send },
            EntryNodeId = send.Id
        };
        return WorkflowJson.ToRow(workflow);
    }

    /// <summary>Real EventBus + WorkflowRuntime + WorkflowTriggerService over the fakes (wave-17 harness shape).</summary>
    private sealed class RedeemWorkflowHarness : IAsyncDisposable
    {
        public RedeemAtomicityDataService Data { get; } = new();
        public IntegrationWave8TwitchService Twitch { get; } = new();
        public IntegrationWave8KickService Kick { get; } = new();
        public EventBus Bus { get; } = new(NullLogger<EventBus>.Instance);
        public ServiceProvider Provider { get; }
        public WorkflowTriggerService Triggers { get; }

        public RedeemWorkflowHarness()
        {
            var registry = new NodeRegistry();
            BuiltInNodes.RegisterAll(registry);
            var runtime = new WorkflowRuntime(registry);

            var services = new ServiceCollection();
            services.AddSingleton(runtime);
            services.AddSingleton<IDataService>(Data);
            Provider = services.BuildServiceProvider();

            var sender = new WorkflowMessageSender(
                NullLogger<WorkflowMessageSender>.Instance,
                Twitch,
                Kick,
                new IntegrationWave8DiscordBotManager(),
                new IntegrationWave8DiscordService());

            Triggers = new WorkflowTriggerService(
                NullLogger<WorkflowTriggerService>.Instance,
                Data,
                Bus,
                Provider,
                sender,
                Twitch,
                Kick);
        }

        public async ValueTask DisposeAsync()
        {
            await Triggers.StopAsync();
            Provider.Dispose();
            Bus.Dispose();
        }
    }
}

/// <summary>Capturing IEventBus: records every CurrencyRewardRedeemedEvent.</summary>
public sealed class CurrencyRedeemRecordingBus : IEventBus
{
    public List<CurrencyRewardRedeemedEvent> Published { get; } = new();

    public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        if (@event is CurrencyRewardRedeemedEvent currencyEvent)
        {
            Published.Add(currencyEvent);
        }
        return Task.CompletedTask;
    }

    public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default) where TEvent : IEvent
        => Task.FromResult(Guid.NewGuid());

    public void Unsubscribe(Guid subscriptionId)
    {
    }

    public int SubscriptionCount => 0;
}

/// <summary>
/// In-memory IDataService for the redeem tests: real currency-reward /
/// redemption behavior layered over the wave-8 skeleton (interface
/// REIMPLEMENTATION — the `new` members rebind through IDataService).
/// SaveCurrencyRedemptionAsync / SaveCurrencyRewardAsync can be made to
/// throw, simulating the disk / SQLite failures the issue describes.
/// </summary>
public sealed class RedeemAtomicityDataService : IntegrationWave8DataService, IDataService
{
    public CurrencyReward? Reward { get; set; }

    public List<CurrencyRedemption> Redemptions { get; } = new();

    public bool ThrowOnSaveRedemption { get; set; }
    public bool ThrowOnSaveReward { get; set; }

    public new Task<CurrencyReward?> GetCurrencyRewardAsync(string id)
        => Task.FromResult(Reward != null && Reward.Id == id ? Reward : null);

    public new Task<IEnumerable<CurrencyReward>> GetCurrencyRewardsAsync(bool? enabledOnly = null)
        => Task.FromResult<IEnumerable<CurrencyReward>>(
            Reward == null ? Array.Empty<CurrencyReward>() : new[] { Reward });

    public new Task SaveCurrencyRewardAsync(CurrencyReward reward)
    {
        if (ThrowOnSaveReward)
        {
            throw new InvalidOperationException("Simulated reward-counter save failure (disk full / SQLite busy).");
        }

        Reward = reward;
        return Task.CompletedTask;
    }

    public new Task<CurrencyRedemption?> GetCurrencyRedemptionAsync(string id)
        => Task.FromResult(Redemptions.FirstOrDefault(r => r.Id == id));

    public new Task<IEnumerable<CurrencyRedemption>> GetCurrencyRedemptionsAsync(string? status = null, string? username = null)
        => Task.FromResult<IEnumerable<CurrencyRedemption>>(Redemptions
            .Where(r => status == null || r.Status == status)
            .Where(r => username == null || string.Equals(r.Username, username, StringComparison.OrdinalIgnoreCase))
            .ToList());

    public new Task SaveCurrencyRedemptionAsync(CurrencyRedemption redemption)
    {
        if (ThrowOnSaveRedemption)
        {
            throw new InvalidOperationException("Simulated redemption save failure (disk full / SQLite busy).");
        }

        var existing = Redemptions.FirstOrDefault(r => r.Id == redemption.Id);
        if (existing != null)
        {
            Redemptions.Remove(existing);
        }
        Redemptions.Add(redemption);
        return Task.CompletedTask;
    }

    public new Task DeleteCurrencyRedemptionAsync(string id)
    {
        Redemptions.RemoveAll(r => r.Id == id);
        return Task.CompletedTask;
    }
}

/// <summary>Minimal ICurrencyService fake: real in-memory balances, records adds/removes.</summary>
public sealed class RedeemAtomicityCurrencyService : ICurrencyService
{
    private const string NotImplemented = "Not needed for redeem atomicity tests.";

    public Dictionary<string, int> Balances { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<(string Username, string Platform, int Amount, string Reason, string TransactionType)> Adds { get; } = new();
    public List<(string Username, string Platform, int Amount, string Reason, string TransactionType)> Removes { get; } = new();

    private static string Key(string username, string platform) => $"{username}|{platform}";

    private int GetSync(string username, string platform)
        => Balances.TryGetValue(Key(username, platform), out var balance) ? balance : 0;

    public Task<int> GetBalanceAsync(string username, string platform)
        => Task.FromResult(GetSync(username, platform));

    public Task<bool> AddCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Earn")
    {
        Adds.Add((username, platform, amount, reason, transactionType));
        Balances[Key(username, platform)] = GetSync(username, platform) + amount;
        return Task.FromResult(true);
    }

    public Task<bool> RemoveCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Spend")
    {
        if (GetSync(username, platform) < amount)
        {
            return Task.FromResult(false);
        }

        Removes.Add((username, platform, amount, reason, transactionType));
        Balances[Key(username, platform)] = GetSync(username, platform) - amount;
        return Task.FromResult(true);
    }

    public Task<CurrencySetting?> GetSettingsAsync() => Task.FromResult<CurrencySetting?>(null);
    public Task SaveSettingsAsync(CurrencySetting settings) => throw new NotImplementedException(NotImplemented);
    public Task<IEnumerable<UserCurrency>> GetAllBalancesAsync(string username) => throw new NotImplementedException(NotImplemented);
    public Task<bool> TransferCurrencyAsync(string fromUsername, string fromPlatform, string toUsername, string toPlatform, int amount) => throw new NotImplementedException(NotImplemented);
    public Task<IEnumerable<UserCurrency>> GetLeaderboardAsync(int limit = 10, string? platform = null) => throw new NotImplementedException(NotImplemented);
    public Task<IEnumerable<CurrencyTransaction>> GetTransactionHistoryAsync(string username, string? platform = null, int limit = 50) => throw new NotImplementedException(NotImplemented);
    public Task AwardChatActivityAsync(string username, string platform, string? channelId = null) => throw new NotImplementedException(NotImplemented);
    public Task AwardWatchTimeAsync(string username, string platform) => throw new NotImplementedException(NotImplemented);
    public Task AwardEventBonusAsync(string username, string platform, string eventType, int multiplier = 1) => throw new NotImplementedException(NotImplemented);
    public Task<(bool Success, int Amount, int Streak, string Message)> ClaimDailyBonusAsync(string username, string platform) => throw new NotImplementedException(NotImplemented);
    public Task AwardFirstChatBonusAsync(string username, string platform) => throw new NotImplementedException(NotImplemented);
    public Task<double> GetEffectiveMultiplierAsync(string username, string platform, bool isSubscriber = false, bool isVip = false, bool isModerator = false) => throw new NotImplementedException(NotImplemented);
    public Task<int> GiveCurrencyToAllAsync(string platform, int amount, string reason) => throw new NotImplementedException(NotImplemented);
    public Task<EconomyStats> GetEconomyStatsAsync() => throw new NotImplementedException(NotImplemented);
    public Task ConsolidateViewerBalancesAsync(string viewerId) => throw new NotImplementedException(NotImplemented);
    public Task<IReadOnlyList<(string Platform, long Earned, long Spent)>> GetPerPlatformEarningsAsync(string viewerId) => throw new NotImplementedException(NotImplemented);
}
