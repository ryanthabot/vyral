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
/// Issue #222 reproduction / regression tests: the per-redemption gates in
/// <see cref="CurrencyRewardsService"/> (_redemptionGates) grew forever —
/// one semaphore per redemption ever processed, never evicted (the defect
/// #130 fixed for CurrencyService._accountGates). The fix mirrors the
/// refcount-pinned holder pattern from CurrencyService.cs:373-496: the
/// redemption (and reward) holder is pinned for the whole
/// issue -> WaitAsync -> work -> Release span, and the sweep may only evict
/// an unpinned holder by CAS-claiming RefCount 0 -> -1, so a just-issued
/// gate can never be orphaned between issue and WaitAsync (which here
/// would let Approve and Reject race on two different semaphores for the
/// same redemption and produce two outcomes).
///
/// The reflection helpers tolerate the pre-fix shape (map of raw
/// SemaphoreSlim, no sweep timestamp, no Acquire seam) so the reproduction
/// fails behaviorally — not with a compile error — before the fix.
/// </summary>
public class Issue222RedemptionGateEvictionTests
{
    private const int EvictionThreshold = 10_000;

    // ==================================================================
    // Shared fakes
    // ==================================================================

    /// <summary>IDataService fake: cloned redemption rows, with an optional
    /// rendezvous on the victim redemption's reads for the gate race.</summary>
    private sealed class GateDataService : Wave2TestDataService, IDataService
    {
        private readonly object _lock = new();
        public Dictionary<string, CurrencyReward> Rewards { get; } = new();
        public Dictionary<string, CurrencyRedemption> Stored { get; } = new();
        public bool ThrowOnSaveRedemption { get; set; }

        // Victim rendezvous (gate race test): reads of the victim row
        // capture their snapshot, signal entry, then wait for release —
        // the way two separate DB materializations would both see the
        // pre-race Pending row if they ran concurrently.
        public string? RendezvousRedemptionId { get; set; }
        public readonly TaskCompletionSource ReleaseVictimReads = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource FirstVictimRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource SecondVictimRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _victimReads;

        private static CurrencyRedemption Clone(CurrencyRedemption r) => new()
        {
            Id = r.Id, RewardId = r.RewardId, RewardName = r.RewardName,
            Username = r.Username, Platform = r.Platform, Cost = r.Cost,
            UserInput = r.UserInput, Status = r.Status, RedeemedAt = r.RedeemedAt,
            ProcessedAt = r.ProcessedAt, ProcessedBy = r.ProcessedBy,
            Notes = r.Notes, CreatedAt = r.CreatedAt,
        };

        public CurrencyRedemption? StoredRow(string id)
        {
            lock (_lock)
            {
                return Stored.TryGetValue(id, out var r) ? Clone(r) : null;
            }
        }

        public new Task<CurrencyReward?> GetCurrencyRewardAsync(string id)
            => Task.FromResult(Rewards.TryGetValue(id, out var r) ? r : null);

        public new Task<IEnumerable<CurrencyRedemption>> GetCurrencyRedemptionsAsync(string? status = null, string? username = null)
        {
            lock (_lock)
            {
                return Task.FromResult<IEnumerable<CurrencyRedemption>>(Stored.Values
                    .Where(r => status == null || r.Status == status)
                    .Where(r => username == null || r.Username.Equals(username, StringComparison.OrdinalIgnoreCase))
                    .Select(Clone).ToList());
            }
        }

        public new async Task<CurrencyRedemption?> GetCurrencyRedemptionAsync(string id)
        {
            CurrencyRedemption? snapshot;
            lock (_lock)
            {
                snapshot = Stored.TryGetValue(id, out var r) ? Clone(r) : null;
            }

            if (RendezvousRedemptionId != null && id == RendezvousRedemptionId)
            {
                var n = Interlocked.Increment(ref _victimReads);
                if (n == 1) FirstVictimRead.TrySetResult();
                if (n >= 2) SecondVictimRead.TrySetResult();
                try { await ReleaseVictimReads.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (TimeoutException) { /* never hang the suite */ }
            }

            return snapshot;
        }

        public new Task SaveCurrencyRedemptionAsync(CurrencyRedemption redemption)
        {
            if (ThrowOnSaveRedemption)
                throw new InvalidOperationException("simulated redemption save failure");
            lock (_lock)
            {
                Stored[redemption.Id] = Clone(redemption);
            }
            return Task.CompletedTask;
        }

        public new Task DeleteCurrencyRedemptionAsync(string id)
        {
            lock (_lock)
            {
                Stored.Remove(id);
            }
            return Task.CompletedTask;
        }

        public new Task SaveCurrencyRewardAsync(CurrencyReward reward)
        {
            Rewards[reward.Id] = reward;
            return Task.CompletedTask;
        }
    }

    private sealed class GateCurrencyService : ICurrencyService
    {
        private readonly object _lock = new();
        public Dictionary<string, int> Balances { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(string Username, string Platform, int Amount, string TransactionType)> SuccessfulAdds { get; } = new();

        private static string Key(string u, string p) => $"{u}|{p}";
        private int GetSync(string u, string p) => Balances.TryGetValue(Key(u, p), out var b) ? b : 0;

        public Task<int> GetBalanceAsync(string username, string platform)
        {
            lock (_lock) { return Task.FromResult(GetSync(username, platform)); }
        }

        public Task<bool> AddCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Earn")
        {
            // #274: production amount<=0 guard (false, no credit/record).
            if (amount <= 0)
                return Task.FromResult(false);
            lock (_lock)
            {
                SuccessfulAdds.Add((username, platform, amount, transactionType));
                Balances[Key(username, platform)] = GetSync(username, platform) + amount;
            }
            return Task.FromResult(true);
        }

        public Task<bool> RemoveCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Spend")
        {
            if (amount <= 0)
                return Task.FromResult(false); // #274: production guard
            lock (_lock)
            {
                if (GetSync(username, platform) < amount) return Task.FromResult(false);
                Balances[Key(username, platform)] = GetSync(username, platform) - amount;
            }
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

    private sealed class CapturingEventBus : IEventBus
    {
        private readonly object _lock = new();
        public List<IEvent> Published { get; } = new();
        public List<T> Of<T>() where T : class, IEvent
        {
            lock (_lock) { return Published.OfType<T>().ToList(); }
        }
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default) where TEvent : IEvent
        {
            lock (_lock) { Published.Add(@event); }
            return Task.CompletedTask;
        }
        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default) where TEvent : IEvent
            => Task.FromResult(Guid.NewGuid());
        public void Unsubscribe(Guid subscriptionId) { }
        public int SubscriptionCount => 0;
    }

    private static (CurrencyRewardsService Service, GateDataService Data, GateCurrencyService Currency, CurrencyReward Reward, CapturingEventBus Bus)
        CreateFixture()
    {
        var data = new GateDataService();
        var reward = new CurrencyReward
        {
            Id = Guid.NewGuid().ToString(), Name = "Hydrate", Cost = 100,
            IsEnabled = true, RequiresApproval = true,
        };
        data.Rewards[reward.Id] = reward;
        var currency = new GateCurrencyService();
        currency.Balances["alice|Twitch"] = 400; // as if the redeem had charged 100 of 500
        var bus = new CapturingEventBus();
        var service = new CurrencyRewardsService(
            NullLogger<CurrencyRewardsService>.Instance, data, currency, bus);
        return (service, data, currency, reward, bus);
    }

    private static CurrencyRedemption SeedPending(GateDataService data, CurrencyReward reward, string id)
    {
        var row = new CurrencyRedemption
        {
            Id = id, RewardId = reward.Id, RewardName = reward.Name, Username = "alice",
            Platform = "Twitch", Cost = 100, Status = "Pending", RedeemedAt = DateTime.UtcNow,
        };
        data.Stored[id] = row;
        return row;
    }

    // ==================================================================
    // Reflection seams (tolerant of the pre-fix raw-semaphore shape)
    // ==================================================================

    private static readonly Type RewardsType = typeof(CurrencyRewardsService);
    private const BindingFlags StaticFlags = BindingFlags.NonPublic | BindingFlags.Static;

    private static FieldInfo StaticField(string name)
        => RewardsType.GetField(name, StaticFlags)
           ?? throw new InvalidOperationException($"CurrencyRewardsService.{name} not found");

    private static object StaticMap(string name) => StaticField(name).GetValue(null)!;

    private static int MapCount(object map)
        => (int)map.GetType().GetProperty("Count")!.GetValue(map)!;

    private static object? MapHolder(object map, string key)
        => ((IDictionary)map).Contains(key) ? ((IDictionary)map)[key] : null;

    private static FieldInfo? RefCountField(object holder)
        => holder.GetType().GetField("RefCount", BindingFlags.Public | BindingFlags.Instance);

    private static int HolderRefCount(object holder)
    {
        var field = RefCountField(holder);
        Assert.True(field != null,
            $"gate holder {holder.GetType().Name} has no RefCount pin field — the #222 holder pattern is missing");
        return (int)field!.GetValue(holder)!;
    }

    private static SemaphoreSlim HolderSemaphore(object holder)
    {
        if (holder is SemaphoreSlim raw) return raw;
        var property = holder.GetType().GetProperty("Semaphore");
        Assert.True(property != null, $"gate holder {holder.GetType().Name} has no Semaphore property");
        return (SemaphoreSlim)property!.GetValue(holder)!;
    }

    private static void AssertHolderBalanced(string mapName, string key)
    {
        var holder = MapHolder(StaticMap(mapName), key);
        Assert.True(holder != null, $"expected a gate holder for '{key}' in {mapName}");
        Assert.Equal(0, HolderRefCount(holder!));        // pin dropped
        Assert.Equal(1, HolderSemaphore(holder!).CurrentCount); // semaphore released, not leaked held
    }

    /// <summary>Sweep-timestamp reset: a no-op pre-fix (field absent), where
    /// no sweep exists to make eligible.</summary>
    private static void TrySetNextSweep(string fieldName, long value)
        => RewardsType.GetField(fieldName, StaticFlags)?.SetValue(null, value);

    /// <summary>Drops the pin a seeding Get*Gate call took (the holder was
    /// issued but never waited on, like a finished caller), so the sweep
    /// may consider it. Pre-fix holders are raw semaphores with no pin.</summary>
    private static void UnpinSeed(object issued)
        => RefCountField(issued)?.SetValue(issued, 0);

    /// <summary>Issues gates for unique filler ids until the named static
    /// map is past the eviction threshold, using the same private accessor
    /// the mutation paths use. The per-minute sweep is parked
    /// (next-sweep = far future) during seeding so it cannot run mid-fill;
    /// callers re-arm it with <see cref="TrySetNextSweep"/>(…, 0) before
    /// the sweep-triggering operation.</summary>
    private static int SeedGateMapPastThreshold(string mapName, string getMethodName, string sweepFieldName, string prefix)
    {
        TrySetNextSweep(sweepFieldName, long.MaxValue);
        var getGate = RewardsType.GetMethod(getMethodName, StaticFlags)
            ?? throw new InvalidOperationException($"{getMethodName} not found");
        var map = StaticMap(mapName);
        var i = 0;
        while (MapCount(map) <= EvictionThreshold + 50 && i < 200_000)
        {
            var issued = getGate.Invoke(null, new object[] { $"{prefix}{i}" })!;
            UnpinSeed(issued);
            i++;
        }
        return MapCount(map);
    }

    // ==================================================================
    // 1. Bounded map: many distinct redemption ids, sweep shrinks it
    // ==================================================================

    [Fact]
    public async Task RedemptionGateMap_AfterManyDistinctIds_SweepEvictsIdleAndMapShrinksBelowThreshold()
    {
        var (service, _, _, _, _) = CreateFixture();

        var before = SeedGateMapPastThreshold(
            "_redemptionGates", "GetRedemptionGate", "_nextRedemptionGateSweepTicksUtc", "issue222bounded-");
        Assert.True(before > EvictionThreshold, $"seeded redemption gate count {before}");

        // Make the next gate issue eligible to run the sweep, then process
        // one (unknown) redemption through the public API — its gate issue
        // is the sweep trigger.
        TrySetNextSweep("_nextRedemptionGateSweepTicksUtc", 0L);
        Assert.False(await service.CompleteRedemptionAsync($"issue222-sweep-trigger-{Guid.NewGuid():N}"));

        var after = MapCount(StaticMap("_redemptionGates"));
        Assert.True(after < before,
            $"redemption gate map did not shrink on sweep: before={before} after={after} (issue #222: unbounded growth)");
        Assert.True(after <= EvictionThreshold,
            $"redemption gate map still past the {EvictionThreshold} eviction threshold after sweep: {after}");
    }

    // ==================================================================
    // 2. Pinned gate never evicted under pressure: Approve+Reject race
    // ==================================================================

    [Fact]
    public async Task ConcurrentApproveAndReject_UnderEvictionPressure_ExactlyOneOutcomeWins()
    {
        var (service, data, currency, reward, bus) = CreateFixture();

        SeedGateMapPastThreshold(
            "_redemptionGates", "GetRedemptionGate", "_nextRedemptionGateSweepTicksUtc", "issue222race-");
        TrySetNextSweep("_nextRedemptionGateSweepTicksUtc", 0L);

        var victimId = $"issue222-victim-{Guid.NewGuid():N}";
        SeedPending(data, reward, victimId);
        data.RendezvousRedemptionId = victimId;

        // Approve issues the victim's gate — the very call that triggers
        // the sweep. The pin must protect that just-issued gate: if the
        // sweep orphaned it, Reject would get a fresh semaphore and both
        // would read the same Pending snapshot and both win.
        var approve = service.ApproveRedemptionAsync(victimId, "mod1");
        await data.FirstVictimRead.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var reject = service.RejectRedemptionAsync(victimId, "mod2");

        // Give Reject every chance to (incorrectly) reach its read, then
        // release both reads.
        try { await data.SecondVictimRead.Task.WaitAsync(TimeSpan.FromMilliseconds(1000)); }
        catch (TimeoutException) { /* correct: Reject is queued on Approve's pinned gate */ }
        data.ReleaseVictimReads.TrySetResult();

        var results = await Task.WhenAll(approve, reject).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Single(results, r => r);
        var refunds = currency.SuccessfulAdds.Count(a => a.TransactionType == "Refund");
        var publishes = bus.Of<CurrencyRewardRedeemedEvent>().Count;
        Assert.True(refunds <= 1 && publishes <= 1, $"refunds={refunds} publishes={publishes}");
        Assert.False(refunds == 1 && publishes == 1, "refund AND publish both happened");

        var stored = data.StoredRow(victimId)!;
        if (results[1]) // reject won
        {
            Assert.Equal("Rejected", stored.Status);
            Assert.Equal(1, refunds);
            Assert.Equal(0, publishes);
            Assert.Equal(500, currency.Balances["alice|Twitch"]);
        }
        else
        {
            Assert.Equal("Approved", stored.Status);
            Assert.Equal(0, refunds);
            Assert.Equal(1, publishes);
            Assert.Equal(400, currency.Balances["alice|Twitch"]);
        }

        // Pin hygiene after the race: redemption pin dropped, semaphore free.
        AssertHolderBalanced("_redemptionGates", victimId);
    }

    // ==================================================================
    // 3. Pin/semaphore balance on success and fault exits (all 3 sites)
    // ==================================================================

    [Fact]
    public async Task GatePinsBalanced_AfterApproveRejectCompleteAndFaultExits()
    {
        var (service, data, _, reward, _) = CreateFixture();

        // Approve success (redemption gate + inner reward gate).
        var approveId = $"issue222-approve-{Guid.NewGuid():N}";
        SeedPending(data, reward, approveId);
        Assert.True(await service.ApproveRedemptionAsync(approveId, "mod1"));
        AssertHolderBalanced("_redemptionGates", approveId);
        AssertHolderBalanced("_rewardGates", reward.Id);

        // Reject success.
        var rejectId = $"issue222-reject-{Guid.NewGuid():N}";
        SeedPending(data, reward, rejectId);
        Assert.True(await service.RejectRedemptionAsync(rejectId, "mod1"));
        AssertHolderBalanced("_redemptionGates", rejectId);

        // Complete success.
        var completeId = $"issue222-complete-{Guid.NewGuid():N}";
        SeedPending(data, reward, completeId);
        Assert.True(await service.CompleteRedemptionAsync(completeId));
        AssertHolderBalanced("_redemptionGates", completeId);

        // Fault exit inside the gates: redemption save throws. Both the
        // redemption pin and the inner reward pin must still balance.
        var faultApproveId = $"issue222-faultapprove-{Guid.NewGuid():N}";
        SeedPending(data, reward, faultApproveId);
        data.ThrowOnSaveRedemption = true;
        Assert.False(await service.ApproveRedemptionAsync(faultApproveId, "mod1"));
        AssertHolderBalanced("_redemptionGates", faultApproveId);
        AssertHolderBalanced("_rewardGates", reward.Id);

        var faultRejectId = $"issue222-faultreject-{Guid.NewGuid():N}";
        SeedPending(data, reward, faultRejectId);
        Assert.False(await service.RejectRedemptionAsync(faultRejectId, "mod1"));
        AssertHolderBalanced("_redemptionGates", faultRejectId);
        data.ThrowOnSaveRedemption = false;

        // Retry after the fault lands exactly once, still balanced.
        Assert.True(await service.ApproveRedemptionAsync(faultApproveId, "mod1"));
        AssertHolderBalanced("_redemptionGates", faultApproveId);
        AssertHolderBalanced("_rewardGates", reward.Id);
    }

    [Fact]
    public async Task AcquireRedemptionGate_WhenWaitThrows_PinIsDropped()
    {
        var getGate = RewardsType.GetMethod("GetRedemptionGate", StaticFlags)
            ?? throw new InvalidOperationException("GetRedemptionGate not found");
        var acquire = RewardsType.GetMethod("AcquireRedemptionGateAsync", StaticFlags);
        Assert.True(acquire != null,
            "AcquireRedemptionGateAsync seam not found — the pinned Acquire/Release pair (issue #222) is missing");

        var id = $"issue222-disposed-{Guid.NewGuid():N}";
        var holder = getGate.Invoke(null, new object[] { id })!; // pins once
        try
        {
            HolderSemaphore(holder).Dispose();

            var wait = (Task)acquire!.Invoke(null, new object[] { id })!;
            await Assert.ThrowsAnyAsync<Exception>(async () => await wait);

            // The failed acquire dropped its own pin; only the seeding
            // Get pin above remains.
            Assert.Equal(1, HolderRefCount(holder));
        }
        finally
        {
            // Remove the disposed holder so it can never poison a later
            // sweep or a reuse of this (unique) id.
            ((IDictionary)StaticMap("_redemptionGates")).Remove(id);
        }
    }

    // ==================================================================
    // 4. Reward gates audited in the same pass: also bounded
    // ==================================================================

    [Fact]
    public async Task RewardGateMap_AfterManyDistinctIds_SweepEvictsIdleAndMapShrinksBelowThreshold()
    {
        var (service, _, _, _, _) = CreateFixture();

        var before = SeedGateMapPastThreshold(
            "_rewardGates", "GetRewardGate", "_nextRewardGateSweepTicksUtc", "issue222reward-");
        Assert.True(before > EvictionThreshold, $"seeded reward gate count {before}");

        TrySetNextSweep("_nextRewardGateSweepTicksUtc", 0L);
        // Unknown reward: Redeem issues (and releases) its reward gate,
        // which is the sweep trigger.
        Assert.Null(await service.RedeemRewardAsync($"issue222-reward-trigger-{Guid.NewGuid():N}", "alice", "Twitch"));

        var after = MapCount(StaticMap("_rewardGates"));
        Assert.True(after < before,
            $"reward gate map did not shrink on sweep: before={before} after={after} (issue #222 audit)");
        Assert.True(after <= EvictionThreshold,
            $"reward gate map still past the {EvictionThreshold} eviction threshold after sweep: {after}");
    }
}
