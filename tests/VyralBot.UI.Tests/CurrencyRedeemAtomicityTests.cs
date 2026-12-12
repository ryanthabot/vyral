using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Currency;
using VyralBot.Core.Services.EventBus;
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
/// Issue #3: <see cref="CurrencyRewardsService.RedeemRewardAsync"/> must be
/// atomic and fan out.
///
///  • Atomicity — the cost is deducted first, then the redemption row and
///    the reward counter are saved. If either save throws, the viewer is
///    refunded exactly once and no redemption row remains (previously the
///    catch only logged: charged, no row, no refund).
///  • Fan-out — a durably-saved auto-approved redeem publishes exactly one
///    <see cref="CurrencyRewardRedeemedEvent"/>; approval-gated rewards
///    publish nothing at redeem time and exactly one event on
///    ApproveRedemptionAsync. <see cref="WorkflowTriggerService"/>
///    dispatches it onto the canonical "rewardredeemed" workflow key (the
///    end-to-end dispatch test at the bottom pins that seam).
///  • Gates — insufficient balance / cooldown / per-user limit / disabled /
///    not-found: no charge, no row, no event.
///  • Publish ordering (issue #129) — under rapid concurrent redeems of the
///    same reward, the <see cref="CurrencyRewardRedeemedEvent"/> publish
///    order must match the durable-save order, so workflows are not
///    dispatched out of redeem order.
/// </summary>
public class CurrencyRedeemAtomicityTests
{
    private sealed class RedeemDataService : Wave2TestDataService, IDataService
    {
        public Dictionary<string, CurrencyReward> Rewards { get; } = new();
        public List<CurrencyRedemption> Redemptions { get; } = new();
        public bool ThrowOnSaveRedemption { get; set; }
        public bool ThrowOnSaveReward { get; set; }

        // Usernames in the order SaveCurrencyRedemptionAsync calls completed
        // successfully — i.e. durable-save order, including approval re-saves
        // of existing rows. The issue #129 ordering pins compare publish
        // order against this.
        private readonly object _saveOrderGate = new();
        private readonly List<string> _redemptionSaveOrder = new();

        public string[] RedemptionSaveOrderSnapshot()
        {
            lock (_saveOrderGate)
            {
                return _redemptionSaveOrder.ToArray();
            }
        }

        public new Task<CurrencyReward?> GetCurrencyRewardAsync(string id)
            => Task.FromResult(Rewards.TryGetValue(id, out var r) ? r : null);

        public new Task<IEnumerable<CurrencyReward>> GetCurrencyRewardsAsync(bool? enabledOnly = null)
            => Task.FromResult<IEnumerable<CurrencyReward>>(
                Rewards.Values.Where(r => enabledOnly != true || r.IsEnabled).ToList());

        public new Task SaveCurrencyRewardAsync(CurrencyReward reward)
        {
            if (ThrowOnSaveReward)
                throw new InvalidOperationException("simulated reward-counter save failure");
            Rewards[reward.Id] = reward;
            return Task.CompletedTask;
        }

        public new Task DeleteCurrencyRewardAsync(string id)
        {
            Rewards.Remove(id);
            return Task.CompletedTask;
        }

        public new Task<CurrencyRedemption?> GetCurrencyRedemptionAsync(string id)
            => Task.FromResult(Redemptions.FirstOrDefault(r => r.Id == id));

        public new Task<IEnumerable<CurrencyRedemption>> GetCurrencyRedemptionsAsync(string? status = null, string? username = null)
            => Task.FromResult<IEnumerable<CurrencyRedemption>>(Redemptions
                .Where(r => status == null || r.Status == status)
                .Where(r => username == null || r.Username.Equals(username, StringComparison.OrdinalIgnoreCase))
                .ToList());

        public new Task SaveCurrencyRedemptionAsync(CurrencyRedemption redemption)
        {
            if (ThrowOnSaveRedemption)
                throw new InvalidOperationException("simulated redemption save failure");
            if (!Redemptions.Any(r => r.Id == redemption.Id))
            {
                Redemptions.Add(redemption);
            }

            lock (_saveOrderGate)
            {
                _redemptionSaveOrder.Add(redemption.Username);
            }

            return Task.CompletedTask;
        }

        public new Task DeleteCurrencyRedemptionAsync(string id)
        {
            Redemptions.RemoveAll(r => r.Id == id);
            return Task.CompletedTask;
        }
    }

    /// <summary>Recording IEventBus: captures every published event, delivers none.</summary>
    private sealed class CapturingEventBus : IEventBus
    {
        public List<IEvent> Published { get; } = new();

        public List<T> Of<T>() where T : class, IEvent => Published.OfType<T>().ToList();

        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default) where TEvent : IEvent
        {
            Published.Add(@event);
            return Task.CompletedTask;
        }

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default) where TEvent : IEvent
            => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }
        public int SubscriptionCount => 0;
    }

    /// <summary>
    /// Bus whose FIRST <see cref="CurrencyRewardRedeemedEvent"/> publish
    /// blocks until the test releases it; later publishes complete at once.
    /// Records usernames in publish-<i>completion</i> order (the order the
    /// enqueue finishes — what downstream dispatch can observe). Models a
    /// publish that does not complete instantly (e.g. a full EventBus
    /// channel), which is exactly the window in which a rapid second redeem
    /// can overtake the first redeem's publish.
    /// </summary>
    private sealed class GatedFirstPublishBus : IEventBus
    {
        private readonly object _gate = new();
        private readonly List<string> _publishOrder = new();
        private int _currencyPublishes;

        public TaskCompletionSource FirstPublishEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseFirstPublish { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource SecondPublishCompleted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string[] PublishOrderSnapshot()
        {
            lock (_gate)
            {
                return _publishOrder.ToArray();
            }
        }

        public async Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default) where TEvent : IEvent
        {
            if (@event is CurrencyRewardRedeemedEvent currencyEvent)
            {
                var ordinal = Interlocked.Increment(ref _currencyPublishes);
                if (ordinal == 1)
                {
                    FirstPublishEntered.TrySetResult();
                    await ReleaseFirstPublish.Task;
                }

                lock (_gate)
                {
                    _publishOrder.Add(currencyEvent.Username);
                }

                if (ordinal == 2)
                {
                    SecondPublishCompleted.TrySetResult();
                }
            }
        }

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default) where TEvent : IEvent
            => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }
        public int SubscriptionCount => 0;
    }

    private static (CurrencyRewardsService Service, RedeemDataService Data, Wave2TestCurrencyService Currency, CurrencyReward Reward, CapturingEventBus Bus)
        CreateFixture()
    {
        var data = new RedeemDataService();
        var reward = new CurrencyReward
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Hydrate",
            Cost = 100,
            IsEnabled = true,
            RequiresApproval = false,
        };
        data.Rewards[reward.Id] = reward;

        var currency = new Wave2TestCurrencyService(data);
        currency.Balances["alice|Twitch"] = 500;

        var bus = new CapturingEventBus();
        var service = new CurrencyRewardsService(
            NullLogger<CurrencyRewardsService>.Instance, data, currency, bus);
        return (service, data, currency, reward, bus);
    }

    private static void SeedHistoryRow(RedeemDataService data, CurrencyReward reward)
    {
        data.Redemptions.Add(new CurrencyRedemption
        {
            Id = Guid.NewGuid().ToString(),
            RewardId = reward.Id,
            RewardName = reward.Name,
            Username = "alice",
            Platform = "Twitch",
            Cost = reward.Cost,
            Status = "Approved",
            RedeemedAt = DateTime.UtcNow.AddSeconds(-10),
        });
    }

    private static void AssertSingleRefund(Wave2TestCurrencyService currency)
    {
        var refunds = currency.Adds.Where(a => a.TransactionType == "Refund").ToList();
        Assert.Single(refunds);
        Assert.Equal(100, refunds[0].Amount);
        Assert.Equal("alice", refunds[0].Username);
        Assert.Equal("Twitch", refunds[0].Platform);
    }

    // ===== happy path =====

    [Fact]
    public async Task Redeem_Succeeds_WhenSavesSucceed()
    {
        // Harness sanity anchor: the happy path works today and must keep working.
        var (service, data, currency, reward, _) = CreateFixture();

        var redemptionId = await service.RedeemRewardAsync(reward.Id, "alice", "Twitch");

        Assert.NotNull(redemptionId);
        Assert.Equal(400, currency.Balances["alice|Twitch"]);
        Assert.Single(data.Redemptions);
    }

    [Fact]
    public async Task Redeem_Success_PublishesExactlyOneRewardRedeemedEvent()
    {
        var (service, data, currency, reward, bus) = CreateFixture();

        var redemptionId = await service.RedeemRewardAsync(reward.Id, "alice", "Twitch", "hello boosts");

        Assert.NotNull(redemptionId);
        Assert.Equal(400, currency.Balances["alice|Twitch"]);
        Assert.Single(currency.Removes); // charged exactly once
        Assert.Empty(currency.Adds);      // no refund on success
        Assert.Single(data.Redemptions);

        var evt = Assert.Single(bus.Of<CurrencyRewardRedeemedEvent>());
        Assert.Equal("alice", evt.Username);
        Assert.Equal("Twitch", evt.Platform);
        Assert.Equal(reward.Id, evt.RewardId);
        Assert.Equal("Hydrate", evt.RewardName);
        Assert.Equal(100, evt.Cost);
        Assert.Equal("hello boosts", evt.UserInput);
        Assert.Equal(redemptionId, evt.RedemptionId);
        Assert.Equal("Approved", evt.Status);
    }

    // ===== atomicity: refund on save failure (issue #3 defect 1) =====

    [Fact]
    public async Task Redeem_WhenRedemptionSaveFails_RefundsDeduction()
    {
        var (service, data, currency, reward, bus) = CreateFixture();
        data.ThrowOnSaveRedemption = true;

        var redemptionId = await service.RedeemRewardAsync(reward.Id, "alice", "Twitch");

        Assert.Null(redemptionId);
        // Atomicity: the viewer must NOT stay charged for a redemption that
        // was never durably saved.
        Assert.Equal(500, currency.Balances["alice|Twitch"]);
        AssertSingleRefund(currency);
        Assert.Empty(data.Redemptions);
        Assert.Empty(bus.Of<CurrencyRewardRedeemedEvent>());
    }

    [Fact]
    public async Task Redeem_WhenRewardCounterSaveFails_RefundsDeduction()
    {
        var (service, data, currency, reward, bus) = CreateFixture();
        data.ThrowOnSaveReward = true;

        var redemptionId = await service.RedeemRewardAsync(reward.Id, "alice", "Twitch");

        Assert.Null(redemptionId);
        Assert.Equal(500, currency.Balances["alice|Twitch"]);
        AssertSingleRefund(currency);
        // The partially-saved row must not remain counted as a successful redeem.
        Assert.Empty(data.Redemptions);
        Assert.Empty(bus.Of<CurrencyRewardRedeemedEvent>());
    }

    // ===== gates: no charge, no row, no event =====

    [Fact]
    public async Task Redeem_InsufficientBalance_ChargesNothingAndPublishesNothing()
    {
        var (service, data, currency, reward, bus) = CreateFixture();
        currency.Balances["alice|Twitch"] = 50;

        Assert.Null(await service.RedeemRewardAsync(reward.Id, "alice", "Twitch"));
        Assert.Equal(50, currency.Balances["alice|Twitch"]);
        Assert.Empty(currency.Removes);
        Assert.Empty(data.Redemptions);
        Assert.Empty(bus.Published);
    }

    [Fact]
    public async Task Redeem_DisabledReward_ChargesNothingAndPublishesNothing()
    {
        var (service, data, currency, reward, bus) = CreateFixture();
        reward.IsEnabled = false;

        Assert.Null(await service.RedeemRewardAsync(reward.Id, "alice", "Twitch"));
        Assert.Equal(500, currency.Balances["alice|Twitch"]);
        Assert.Empty(data.Redemptions);
        Assert.Empty(bus.Published);
    }

    [Fact]
    public async Task Redeem_RewardNotFound_ChargesNothingAndPublishesNothing()
    {
        var (service, data, currency, _, bus) = CreateFixture();

        Assert.Null(await service.RedeemRewardAsync(Guid.NewGuid().ToString(), "alice", "Twitch"));
        Assert.Equal(500, currency.Balances["alice|Twitch"]);
        Assert.Empty(data.Redemptions);
        Assert.Empty(bus.Published);
    }

    [Fact]
    public async Task Redeem_CooldownActive_ChargesNothingAndPublishesNothing()
    {
        var (service, data, currency, reward, bus) = CreateFixture();
        reward.Cooldown = 60;
        SeedHistoryRow(data, reward); // redeemed 10s ago — inside the 60s cooldown

        Assert.Null(await service.RedeemRewardAsync(reward.Id, "alice", "Twitch"));
        Assert.Equal(500, currency.Balances["alice|Twitch"]);
        Assert.Single(data.Redemptions); // only the seeded history row
        Assert.Empty(bus.Published);
    }

    [Fact]
    public async Task Redeem_PerUserLimitReached_ChargesNothingAndPublishesNothing()
    {
        var (service, data, currency, reward, bus) = CreateFixture();
        reward.MaxRedemptionsPerUser = 1;
        SeedHistoryRow(data, reward);

        Assert.Null(await service.RedeemRewardAsync(reward.Id, "alice", "Twitch"));
        Assert.Equal(500, currency.Balances["alice|Twitch"]);
        Assert.Single(data.Redemptions);
        Assert.Empty(bus.Published);
    }

    // ===== approval-gated rewards: publish on approve, never on redeem/reject =====

    [Fact]
    public async Task Redeem_RequiresApproval_PublishesNothingUntilApproved()
    {
        var (service, data, currency, reward, bus) = CreateFixture();
        reward.RequiresApproval = true;

        var redemptionId = await service.RedeemRewardAsync(reward.Id, "alice", "Twitch", "for the lobby");

        Assert.NotNull(redemptionId);
        Assert.Equal(400, currency.Balances["alice|Twitch"]);
        var row = Assert.Single(data.Redemptions);
        Assert.Equal("Pending", row.Status);
        Assert.Empty(bus.Published);

        Assert.True(await service.ApproveRedemptionAsync(redemptionId!, "mod1"));
        Assert.Equal("Approved", row.Status);

        var evt = Assert.Single(bus.Of<CurrencyRewardRedeemedEvent>());
        Assert.Equal("alice", evt.Username);
        Assert.Equal("Twitch", evt.Platform);
        Assert.Equal("Hydrate", evt.RewardName);
        Assert.Equal(100, evt.Cost);
        Assert.Equal("for the lobby", evt.UserInput);
        Assert.Equal(redemptionId, evt.RedemptionId);

        // A second approval (or completion) must not re-fire the event.
        Assert.False(await service.ApproveRedemptionAsync(redemptionId!, "mod1"));
        Assert.True(await service.CompleteRedemptionAsync(redemptionId!));
        Assert.Single(bus.Of<CurrencyRewardRedeemedEvent>());
    }

    [Fact]
    public async Task Reject_PendingRedemption_RefundsAndPublishesNothing()
    {
        var (service, data, currency, reward, bus) = CreateFixture();
        reward.RequiresApproval = true;
        var row = new CurrencyRedemption
        {
            Id = Guid.NewGuid().ToString(),
            RewardId = reward.Id,
            RewardName = reward.Name,
            Username = "alice",
            Platform = "Twitch",
            Cost = 100,
            UserInput = "nope",
            Status = "Pending",
            RedeemedAt = DateTime.UtcNow,
        };
        data.Redemptions.Add(row);
        currency.Balances["alice|Twitch"] = 400; // as if the redeem had charged

        Assert.True(await service.RejectRedemptionAsync(row.Id, "mod1"));
        Assert.Equal("Rejected", row.Status);
        Assert.Equal(500, currency.Balances["alice|Twitch"]);
        AssertSingleRefund(currency);
        Assert.Empty(bus.Published);
    }

    // ===== publish ordering under concurrent redeems (issue #129) =====

    [Fact]
    public async Task ConcurrentRedeems_PublishOrderMatchesDurableSaveOrder()
    {
        // Two rapid redeems of the SAME reward. Alice's redeem durably saves
        // first, then her publish blocks (gated bus). Bob's redeem starts
        // while Alice's publish is still in flight and gets every chance to
        // complete its save AND its publish first. The contract: workflow
        // dispatch order (publish-completion order) must match durable-save
        // order — [alice, bob] — never [bob, alice].
        var data = new RedeemDataService();
        var reward = new CurrencyReward
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Hydrate",
            Cost = 100,
            IsEnabled = true,
            RequiresApproval = false,
        };
        data.Rewards[reward.Id] = reward;

        var currency = new Wave2TestCurrencyService(data);
        currency.Balances["alice|Twitch"] = 500;
        currency.Balances["bob|Twitch"] = 500;

        var bus = new GatedFirstPublishBus();
        var service = new CurrencyRewardsService(
            NullLogger<CurrencyRewardsService>.Instance, data, currency, bus);

        var redeemAlice = service.RedeemRewardAsync(reward.Id, "alice", "Twitch", "first");
        // Alice is durably saved and inside her (blocked) publish.
        await bus.FirstPublishEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new[] { "alice" }, data.RedemptionSaveOrderSnapshot());

        var redeemBob = service.RedeemRewardAsync(reward.Id, "bob", "Twitch", "second");

        try
        {
            // Give Bob every opportunity to overtake: in the buggy shape his
            // whole redeem (save + publish) completes here, before Alice's
            // blocked publish is released. In the correct shape Bob cannot
            // even save until Alice's publish completes, so this simply
            // elapses.
            _ = await Task.WhenAny(
                bus.SecondPublishCompleted.Task,
                Task.Delay(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            bus.ReleaseFirstPublish.TrySetResult();
        }

        var redemptionIds = await Task.WhenAll(redeemAlice, redeemBob)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(redemptionIds, Assert.NotNull);

        Assert.Equal(new[] { "alice", "bob" }, data.RedemptionSaveOrderSnapshot());
        Assert.Equal(
            data.RedemptionSaveOrderSnapshot(),
            bus.PublishOrderSnapshot());
    }

    [Fact]
    public async Task ConcurrentApprovals_PublishOrderMatchesDurableSaveOrder()
    {
        // Approval twin of the pin above: ApproveRedemptionAsync is the one
        // fan-out for approval-gated rewards, so it holds the same per-reward
        // gate across save + publish (issue #129). Alice's approval durably
        // saves first, then her publish blocks; Bob's approval of a different
        // pending redemption for the same reward starts meanwhile and must
        // not save + publish ahead of her.
        var data = new RedeemDataService();
        var reward = new CurrencyReward
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Hydrate",
            Cost = 100,
            IsEnabled = true,
            RequiresApproval = true,
        };
        data.Rewards[reward.Id] = reward;

        CurrencyRedemption PendingRow(string username) => new()
        {
            Id = Guid.NewGuid().ToString(),
            RewardId = reward.Id,
            RewardName = reward.Name,
            Username = username,
            Platform = "Twitch",
            Cost = reward.Cost,
            Status = "Pending",
            RedeemedAt = DateTime.UtcNow,
        };
        var aliceRow = PendingRow("alice");
        var bobRow = PendingRow("bob");
        data.Redemptions.Add(aliceRow);
        data.Redemptions.Add(bobRow);

        var currency = new Wave2TestCurrencyService(data);
        var bus = new GatedFirstPublishBus();
        var service = new CurrencyRewardsService(
            NullLogger<CurrencyRewardsService>.Instance, data, currency, bus);

        var approveAlice = service.ApproveRedemptionAsync(aliceRow.Id, "mod1");
        // Alice's approval is durably saved and inside her (blocked) publish.
        await bus.FirstPublishEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new[] { "alice" }, data.RedemptionSaveOrderSnapshot());

        var approveBob = service.ApproveRedemptionAsync(bobRow.Id, "mod1");

        try
        {
            _ = await Task.WhenAny(
                bus.SecondPublishCompleted.Task,
                Task.Delay(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            bus.ReleaseFirstPublish.TrySetResult();
        }

        var results = await Task.WhenAll(approveAlice, approveBob)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(results, Assert.True);

        Assert.Equal(new[] { "alice", "bob" }, data.RedemptionSaveOrderSnapshot());
        Assert.Equal(
            data.RedemptionSaveOrderSnapshot(),
            bus.PublishOrderSnapshot());
    }

    // ===== end-to-end: the event reaches the "rewardredeemed" workflow dispatch =====

    [Fact]
    public async Task CurrencyRedeem_DispatchesRewardRedeemedWorkflow_WithRedeemVariables()
    {
        await using var h = new RedeemDispatchHarness();
        h.WorkflowData.WorkflowRows.Add(EventWorkflowRow(
            "rewardredeemed",
            "{username} redeemed {reward} for {cost} on {platform}: {args} ({eventType})"));
        await h.Triggers.StartAsync();

        // The currency service under test shares the harness's real EventBus
        // but keeps its own in-memory stores (same wiring MULTI-member DI
        // would produce: one bus, services over IDataService).
        var data = new RedeemDataService();
        var reward = new CurrencyReward
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Hydrate",
            Cost = 100,
            IsEnabled = true,
        };
        data.Rewards[reward.Id] = reward;
        var currency = new Wave2TestCurrencyService(data);
        currency.Balances["alice|Twitch"] = 500;
        var service = new CurrencyRewardsService(
            NullLogger<CurrencyRewardsService>.Instance, data, currency, h.Bus);

        var redemptionId = await service.RedeemRewardAsync(reward.Id, "alice", "Twitch", "hello boosts");
        Assert.NotNull(redemptionId);

        var sent = await h.Twitch.NextSend.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("alice redeemed Hydrate for 100 on Twitch: hello boosts (rewardredeemed)", sent);
    }

    /// <summary>
    /// Real engine pieces (EventBus, WorkflowRuntime + built-in catalog,
    /// WorkflowMessageSender, WorkflowTriggerService) over the wave-8 fakes —
    /// the same harness shape as Wave17StreamLiveTriggerTests.
    /// </summary>
    private sealed class RedeemDispatchHarness : IAsyncDisposable
    {
        public IntegrationWave8DataService WorkflowData { get; } = new();
        public IntegrationWave8TwitchService Twitch { get; } = new();
        public IntegrationWave8KickService Kick { get; } = new();
        public EventBus Bus { get; } = new(NullLogger<EventBus>.Instance);
        public ServiceProvider Provider { get; }
        public WorkflowTriggerService Triggers { get; }

        public RedeemDispatchHarness()
        {
            var registry = new NodeRegistry();
            BuiltInNodes.RegisterAll(registry);
            var runtime = new WorkflowRuntime(registry);

            var services = new ServiceCollection();
            services.AddSingleton(runtime);
            services.AddSingleton<IDataService>(WorkflowData);
            Provider = services.BuildServiceProvider();

            var sender = new WorkflowMessageSender(
                NullLogger<WorkflowMessageSender>.Instance,
                Twitch,
                Kick,
                new IntegrationWave8DiscordBotManager(),
                new IntegrationWave8DiscordService());

            Triggers = new WorkflowTriggerService(
                NullLogger<WorkflowTriggerService>.Instance,
                WorkflowData,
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
            Name = "Issue3 " + eventType,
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
}
