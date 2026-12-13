using System.Collections;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Currency;
using VyralBot.Core.Services.EventBus;
using VyralBot.Data;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #222: <see cref="CurrencyRewardsService"/>._redemptionGates (and
/// _rewardGates) grew forever — one SemaphoreSlim per redemption/reward ever
/// processed, never evicted, the exact defect #130 fixed for
/// CurrencyService._accountGates. The fix mirrors the proven holder pattern
/// (CurrencyService.cs:373-496): RefCount pin across the whole
/// issue -> WaitAsync -> work -> release span, CAS claim 0 -> -1 by the
/// evictor, threshold + per-minute sweep.
///
/// These tests drive the PUBLIC API (Approve / Redeem on missing rows — they
/// still issue and release a gate) so they fail on the unbounded-growth
/// behavior itself, not on private shape: pre-fix the seeded entries are
/// still in the map after a sweep trigger; post-fix idle entries are evicted
/// and pinned/just-issued holders are never split across two semaphores.
/// </summary>
public class Issue222RedemptionGateEvictionTests
{
    /// <summary>Minimal data fake: reward/redemption lookups miss (null), so
    /// every public call issues + releases a gate and returns quickly.</summary>
    private sealed class Gate222DataService : Wave2TestDataService, IDataService
    {
        public new Task<CurrencyReward?> GetCurrencyRewardAsync(string id)
            => Task.FromResult<CurrencyReward?>(null);

        public new Task<CurrencyRedemption?> GetCurrencyRedemptionAsync(string id)
            => Task.FromResult<CurrencyRedemption?>(null);
    }

    private static (CurrencyRewardsService Service, Gate222DataService Data) CreateFixture()
    {
        var data = new Gate222DataService();
        var currency = new Wave2TestCurrencyService(data);
        var service = new CurrencyRewardsService(
            NullLogger<CurrencyRewardsService>.Instance, data, currency);
        return (service, data);
    }

    // ===== reflection helpers (shape-tolerant: work pre-fix SemaphoreSlim
    // values and post-fix holder values; the eviction asserts are the pin) =====

    private static readonly Type RewardsType = typeof(CurrencyRewardsService);

    private static FieldInfo StaticField(string name)
        => RewardsType.GetField(name, BindingFlags.NonPublic | BindingFlags.Static)
           ?? throw new InvalidOperationException($"CurrencyRewardsService.{name} not found");

    private static IDictionary StaticMap(string name) => (IDictionary)StaticField(name).GetValue(null)!;

    private static int GateThreshold(string constFieldName, int fallback = 10_000)
    {
        var field = RewardsType.GetField(constFieldName,
            BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Public);
        return field != null ? (int)field.GetValue(null)! : fallback;
    }

    /// <summary>Make the per-minute sweep eligible again. Tolerates the field
    /// not existing yet (pre-fix): the eviction assert then fails on the
    /// unbounded map, which is exactly the reported defect.</summary>
    private static void TryResetSweepTick(string fieldName)
    {
        RewardsType.GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Static)
            ?.SetValue(null, 0L);
    }

    private static object? MapValue(IDictionary map, string key)
        => map.Contains(key) ? map[key] : null;

    private static int HolderRefCount(object holder)
        => (int)(holder.GetType().GetField("RefCount", BindingFlags.Public | BindingFlags.Instance)
                 ?? throw new InvalidOperationException(
                     "gate value has no RefCount pin field (holder pattern not applied)"))
            .GetValue(holder)!;

    private static void SetHolderRefCount(object holder, int value)
        => (holder.GetType().GetField("RefCount", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException("RefCount not found")).SetValue(holder, value);

    private static SemaphoreSlim HolderSemaphore(object holder)
        => holder is SemaphoreSlim semaphore
            ? semaphore
            : (SemaphoreSlim)holder.GetType().GetProperty("Semaphore")!.GetValue(holder)!;

    // ===== 1. _redemptionGates: idle entries must be evicted (bounded) =====

    [Fact]
    public async Task RedemptionGates_IdleEntriesEvictedPastThreshold_BoundedGrowth()
    {
        var (service, _) = CreateFixture();
        var map = StaticMap("_redemptionGates");
        var threshold = GateThreshold("RedemptionGateEvictionThreshold");
        var target = threshold + 50;
        const string prefix = "issue222redfiller";

        // Seed past the eviction threshold through the public API. Every call
        // misses its row, but still issues and releases a per-redemption gate,
        // leaving an idle map entry behind (pre-fix: forever).
        var seeded = 0;
        while (map.Count <= target && seeded < 300_000)
        {
            await service.ApproveRedemptionAsync($"{prefix}{seeded}", "mod222");
            seeded++;
        }

        var seededCount = map.Count;
        Assert.True(seededCount > threshold,
            $"seed precondition failed: map count {seededCount} never passed threshold {threshold}");

        // Pick a filler that is present right before the sweep trigger.
        string? victim = null;
        for (var i = 0; i < seeded; i++)
        {
            if (map.Contains($"{prefix}{i}"))
            {
                victim = $"{prefix}{i}";
                break;
            }
        }
        Assert.NotNull(victim);

        // Make the sweep eligible and issue one more gate — the issue path is
        // what runs the sweep (mirrors CurrencyService.GetAccountGate).
        TryResetSweepTick("_nextRedemptionGateSweepTicksUtc");
        await service.ApproveRedemptionAsync("issue222redtrigger", "mod222");

        var afterCount = map.Count;
        Assert.True(afterCount < seededCount,
            $"_redemptionGates is unbounded: seeded {seededCount} idle entries, " +
            $"count after sweep trigger still {afterCount} (issue #222)");
        Assert.False(map.Contains(victim!),
            $"idle redemption gate {victim} was never evicted (count {seededCount} -> {afterCount}, issue #222)");
    }

    // ===== 2. _rewardGates: same audit/fix (streamer-defined, but bounded) =====

    [Fact]
    public async Task RewardGates_IdleEntriesEvictedPastThreshold_BoundedGrowth()
    {
        var (service, _) = CreateFixture();
        var map = StaticMap("_rewardGates");
        var threshold = GateThreshold("RewardGateEvictionThreshold");
        var target = threshold + 50;
        const string prefix = "issue222rewfiller";

        var seeded = 0;
        while (map.Count <= target && seeded < 300_000)
        {
            // Reward not found: gate issued/released, no charge, no row.
            await service.RedeemRewardAsync($"{prefix}{seeded}", "alice222", "Twitch");
            seeded++;
        }

        var seededCount = map.Count;
        Assert.True(seededCount > threshold,
            $"seed precondition failed: reward gate count {seededCount} never passed threshold {threshold}");

        string? victim = null;
        for (var i = 0; i < seeded; i++)
        {
            if (map.Contains($"{prefix}{i}"))
            {
                victim = $"{prefix}{i}";
                break;
            }
        }
        Assert.NotNull(victim);

        TryResetSweepTick("_nextRewardGateSweepTicksUtc");
        await service.RedeemRewardAsync("issue222rewtrigger", "alice222", "Twitch");

        var afterCount = map.Count;
        Assert.True(afterCount < seededCount,
            $"_rewardGates is unbounded: seeded {seededCount} idle entries, " +
            $"count after sweep trigger still {afterCount} (issue #222 audit)");
        Assert.False(map.Contains(victim!),
            $"idle reward gate {victim} was never evicted (count {seededCount} -> {afterCount}, issue #222 audit)");
    }

    // ===== 3. Just-issued/pinned gates are never split across two semaphores =====

    [Fact]
    public async Task RedemptionGate_ConcurrentIssuersShareOnePinnedHolder()
    {
        var getGate = RewardsType.GetMethod("GetRedemptionGate",
                BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("GetRedemptionGate not found");

        const string victimId = "issue222victimpinned";
        var holders = new System.Collections.Concurrent.ConcurrentBag<object>();
        using var start = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 32).Select(_ => Task.Run(() =>
        {
            start.Wait();
            holders.Add(getGate.Invoke(null, new object[] { victimId })!);
        })).ToArray();
        start.Set();
        await Task.WhenAll(tasks);

        // CAS pinning: every concurrent issuer gets the SAME holder and the
        // refcount counts exactly the 32 pins — a sweep can never claim it
        // (0 -> -1) out from under a pinned caller, so Approve and Reject can
        // never race on two different semaphores for one redemption.
        Assert.Equal(32, holders.Count);
        var only = holders.First();
        Assert.All(holders, h => Assert.Same(only, h));
        Assert.Equal(32, HolderRefCount(only));

        // Leave the static map clean: drop the pins (never waited on).
        SetHolderRefCount(only, 0);
    }

    // ===== 5. Approve vs Reject under eviction pressure: exactly one outcome =====

    /// <summary>Race fake: redemption reads for the victim rendezvous so the
    /// first caller's critical section stays open while the second caller is
    /// given every chance to enter concurrently (the split-gate window).</summary>
    private sealed class Gate222RaceDataService : Wave2TestDataService, IDataService
    {
        public Dictionary<string, CurrencyRedemption> Rows { get; } = new();
        public string? RendezvousId { get; set; }
        private int _victimReads;

        public TaskCompletionSource FirstReadEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondReadEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseReads { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public new async Task<CurrencyRedemption?> GetCurrencyRedemptionAsync(string id)
        {
            if (id == RendezvousId)
            {
                var ordinal = Interlocked.Increment(ref _victimReads);
                if (ordinal == 1)
                {
                    FirstReadEntered.TrySetResult();
                }
                else if (ordinal == 2)
                {
                    SecondReadEntered.TrySetResult();
                }

                await ReleaseReads.Task;
            }

            return Rows.TryGetValue(id, out var row) ? row : null;
        }

        public new Task<CurrencyReward?> GetCurrencyRewardAsync(string id)
            => Task.FromResult<CurrencyReward?>(null);

        public new Task SaveCurrencyRedemptionAsync(CurrencyRedemption redemption)
        {
            Rows[redemption.Id] = redemption;
            return Task.CompletedTask;
        }
    }

    private sealed class Gate222CapturingBus : IEventBus
    {
        public List<IEvent> Published { get; } = new();

        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            Published.Add(@event);
            return Task.CompletedTask;
        }

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
            => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }
        public int SubscriptionCount => 0;
    }

    [Fact]
    public async Task ApproveVsReject_UnderEvictionPressure_ExactlyOneOutcome()
    {
        // Seed the static redemption-gate map past the threshold (public API,
        // missing rows) and make the next issue eligible to run the sweep.
        var (seedService, _) = CreateFixture();
        var map = StaticMap("_redemptionGates");
        var threshold = GateThreshold("RedemptionGateEvictionThreshold");
        var seeded = 0;
        while (map.Count <= threshold + 50 && seeded < 300_000)
        {
            await seedService.ApproveRedemptionAsync($"issue222racefiller{seeded}", "mod222");
            seeded++;
        }
        Assert.True(map.Count > threshold, $"seed precondition failed: count {map.Count}");
        TryResetSweepTick("_nextRedemptionGateSweepTicksUtc");

        // Victim: one Pending redemption. Approve is the call that issues the
        // victim's gate — the very call that triggers the sweep. If the sweep
        // could evict that just-issued (pinned, WaitAsync not yet returned)
        // gate, Reject would get a FRESH gate, both racers would pass the
        // Pending guard concurrently, and the redemption would be both
        // refunded (Reject) and published (Approve) — or refunded once and
        // published into a Rejected row.
        var data = new Gate222RaceDataService();
        var row = new CurrencyRedemption
        {
            Id = "issue222racevictim",
            RewardId = "issue222racereward",
            RewardName = "Hydrate",
            Username = "alice222",
            Platform = "Twitch",
            Cost = 100,
            Status = "Pending",
            RedeemedAt = DateTime.UtcNow,
        };
        data.Rows[row.Id] = row;
        data.RendezvousId = row.Id;

        var currency = new Wave2TestCurrencyService(data);
        currency.Balances["alice222|Twitch"] = 400; // as if the redeem had charged
        var bus = new Gate222CapturingBus();
        var service = new CurrencyRewardsService(
            NullLogger<CurrencyRewardsService>.Instance, data, currency, bus);

        var approve = service.ApproveRedemptionAsync(row.Id, "modA");
        await data.FirstReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var reject = service.RejectRedemptionAsync(row.Id, "modB");
        try { await data.SecondReadEntered.Task.WaitAsync(TimeSpan.FromMilliseconds(1000)); }
        catch (TimeoutException) { /* correct: Reject is queued on Approve's pinned gate */ }
        finally { data.ReleaseReads.TrySetResult(); }

        var results = await Task.WhenAll(approve, reject).WaitAsync(TimeSpan.FromSeconds(10));
        var (approveWon, rejectWon) = (results[0], results[1]);

        // Exactly one outcome may win — never both, never neither-attempted.
        Assert.True(approveWon ^ rejectWon,
            $"expected exactly one winner, got approve={approveWon} reject={rejectWon}, status={row.Status}");
        var refunds = currency.Adds.Where(a => a.TransactionType == "Refund").ToList();
        var publishes = bus.Published.OfType<CurrencyRewardRedeemedEvent>().ToList();
        if (approveWon)
        {
            Assert.Equal("Approved", row.Status);
            Assert.Empty(refunds);
            Assert.Single(publishes);
            Assert.Equal(400, currency.Balances["alice222|Twitch"]);
        }
        else
        {
            Assert.Equal("Rejected", row.Status);
            Assert.Single(refunds);
            Assert.Empty(publishes);
            Assert.Equal(500, currency.Balances["alice222|Twitch"]);
        }
    }

    // ===== 4. Pin hygiene through the public API: refcount balanced after use =====

    [Fact]
    public async Task RedemptionGate_RefCountBalancedAfterPublicApproveUse()
    {
        var (service, _) = CreateFixture();
        const string redemptionId = "issue222balancecheck";

        Assert.False(await service.ApproveRedemptionAsync(redemptionId, "mod222"));

        var map = StaticMap("_redemptionGates");
        var holder = MapValue(map, redemptionId);
        Assert.NotNull(holder);
        Assert.Equal(0, HolderRefCount(holder!));        // pin dropped on release
        Assert.Equal(1, HolderSemaphore(holder!).CurrentCount); // semaphore released, not leaked held
    }
}
