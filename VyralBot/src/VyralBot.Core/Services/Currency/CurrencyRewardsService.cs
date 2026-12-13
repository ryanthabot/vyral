using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using VyralBot.Core.Services.EventBus;
using VyralBot.Data;
using VyralBot.Data.Entities;

namespace VyralBot.Core.Services.Currency;

/// <summary>
/// Service for managing currency rewards and redemptions.
/// </summary>
public class CurrencyRewardsService : ICurrencyRewardsService
{
    private readonly ILogger<CurrencyRewardsService> _logger;
    private readonly IDataService _dataService;
    private readonly ICurrencyService _currencyService;
    private readonly IEventBus? _eventBus;

    // Redemptions are check-then-act sequences (per-user limit, cooldown,
    // MaxRedemptionsTotal, CurrentRedemptions++ all read state that the
    // redemption itself writes). Two rapid !redeem commands from the same
    // viewer would both pass every check before either row is saved and
    // double-spend. These per-reward gates serialize redemptions of the same
    // reward (different rewards proceed in parallel). The gate is also held
    // across the post-save CurrencyRewardRedeemedEvent publish (issue #129),
    // so same-reward publish order matches durable-save order: a rapid
    // second redeem cannot save + publish ahead of the first redeem's
    // still-in-flight publish and dispatch workflows out of redeem order.
    // Bounded eviction (issue #222, mirroring CurrencyService._accountGates
    // from issue #130): both gate maps are static, so a raw
    // ConcurrentDictionary<string, SemaphoreSlim> would grow forever — one
    // semaphore per redemption ever processed (and per reward), held for
    // the app's lifetime. Each entry is therefore a holder whose RefCount
    // pins it while any caller has issued it and not yet finished (the
    // whole Get*Gate -> WaitAsync -> work -> Release*Gate span, not just
    // while the semaphore is held). The sweep may only evict a holder by
    // CAS-claiming RefCount 0 -> -1; a concurrent pin either wins first
    // (RefCount >= 1, claim fails) or observes the claim (its increment
    // returns <= 0) and retries on a fresh holder — so a just-issued gate
    // can never be orphaned between GetOrAdd and WaitAsync and split one
    // redemption across two semaphores (Approve and Reject racing on
    // different semaphores would both win). An evicted idle redemption or
    // reward simply gets a fresh gate on its next operation.
    private sealed class GateHolder
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        /// <summary>0 = mapped and unpinned (evictable), &gt; 0 = pinned by that
        /// many callers between issue and release, -1 = claimed by the evictor.</summary>
        public int RefCount;
    }

    private static readonly ConcurrentDictionary<string, GateHolder> _rewardGates = new();
    private const int RewardGateEvictionThreshold = 10_000;
    private static long _nextRewardGateSweepTicksUtc;

    // Approve/Reject/Complete are check-then-act sequences over one redemption
    // row (status guard -> refund/publish -> status save). Without holding a
    // per-redemption gate across the whole sequence, two moderators racing
    // (Approve + Reject, or Reject + Reject) both pass the status guard and
    // the redemption is refunded AND published, or refunded twice. Serializing
    // per redemption guarantees exactly one outcome wins.
    private static readonly ConcurrentDictionary<string, GateHolder> _redemptionGates = new();
    private const int RedemptionGateEvictionThreshold = 10_000;
    private static long _nextRedemptionGateSweepTicksUtc;

    private static readonly long GateSweepIntervalTicks = TimeSpan.FromMinutes(1).Ticks;

    /// <summary>Shared pin/evict core for both gate maps (the CAS logic is
    /// identical to CurrencyService.GetAccountGate /
    /// EvictIdleAccountGatesIfNeeded); the per-map wrappers below keep the
    /// issue/acquire/release/evict seams named per map.</summary>
    private static GateHolder GetGate(
        ConcurrentDictionary<string, GateHolder> gates, string key, int evictionThreshold, ref long nextSweepTicksUtc)
    {
        while (true)
        {
            var holder = gates.GetOrAdd(key, static _ => new GateHolder());
            if (Interlocked.Increment(ref holder.RefCount) > 0)
            {
                EvictIdleGates(gates, evictionThreshold, ref nextSweepTicksUtc);
                return holder;
            }

            // The evictor claimed this holder (-1) between GetOrAdd and the
            // pin: undo the increment and retry — the retry either joins the
            // fresh holder the evictor is about to leave room for, or spins
            // briefly (Thread.Yield) until the removal lands.
            Interlocked.Decrement(ref holder.RefCount);
            Thread.Yield();
        }
    }

    /// <summary>Waits on an already-pinned holder; on a wait failure drops
    /// the pin so the holder does not leak pinned. (Not generic over the
    /// maps: an async method cannot take the sweep timestamp by ref, so the
    /// per-map Acquire wrappers below call this with their pinned holder.)</summary>
    private static async Task<GateHolder> WaitGateAsync(GateHolder holder)
    {
        try
        {
            await holder.Semaphore.WaitAsync();
            return holder;
        }
        catch
        {
            Interlocked.Decrement(ref holder.RefCount);
            throw;
        }
    }

    /// <summary>Releases the semaphore, then drops the pin so the holder
    /// becomes evictable once its last caller finishes. Semaphore first:
    /// while the pin is still held the sweep cannot claim the holder.</summary>
    private static void ReleaseGate(GateHolder holder)
    {
        holder.Semaphore.Release();
        Interlocked.Decrement(ref holder.RefCount);
    }

    /// <summary>Trims a gate map when it grows past its eviction threshold:
    /// at most one sweep per minute (Interlocked claim on the next-sweep
    /// timestamp), removing only holders nobody has pinned — claimed
    /// atomically via CAS RefCount 0 -&gt; -1 so a just-issued or in-flight
    /// gate is never evicted (issue #222, mirroring issue #130).
    /// Best-effort and allocation-free when idle.</summary>
    private static void EvictIdleGates(
        ConcurrentDictionary<string, GateHolder> gates, int evictionThreshold, ref long nextSweepTicksUtc)
    {
        if (gates.Count <= evictionThreshold)
        {
            return;
        }

        var now = DateTime.UtcNow.Ticks;
        var next = Interlocked.Read(ref nextSweepTicksUtc);
        if (now < next)
        {
            return;
        }

        // Claim the sweep slot; concurrent callers keep using their gates.
        if (Interlocked.CompareExchange(ref nextSweepTicksUtc, now + GateSweepIntervalTicks, next) != next)
        {
            return;
        }

        foreach (var pair in gates)
        {
            // Claim-then-remove: only the CAS winner (RefCount was 0) may
            // remove, and no new pin can land on a claimed holder (its
            // increment returns <= 0 and the caller retries instead). The
            // conditional KeyValuePair remove guards the same-key remap.
            if (Interlocked.CompareExchange(ref pair.Value.RefCount, -1, 0) == 0)
            {
                ((System.Collections.Generic.ICollection<KeyValuePair<string, GateHolder>>)gates).Remove(pair);
            }
        }
    }

    /// <summary>Issues and pins the reward's gate holder; balance every pin
    /// with <see cref="ReleaseRewardGate"/> (normally via
    /// <see cref="AcquireRewardGateAsync"/>).</summary>
    private static GateHolder GetRewardGate(string rewardId)
        => GetGate(_rewardGates, rewardId, RewardGateEvictionThreshold, ref _nextRewardGateSweepTicksUtc);

    /// <summary>Waits on the reward's pinned gate and returns the holder to
    /// pass to <see cref="ReleaseRewardGate"/>. On a wait failure the pin is
    /// dropped here so it never leaks.</summary>
    private static Task<GateHolder> AcquireRewardGateAsync(string rewardId)
        => WaitGateAsync(GetRewardGate(rewardId));

    /// <summary>Releases the reward gate's semaphore, then drops its pin.</summary>
    private static void ReleaseRewardGate(GateHolder holder) => ReleaseGate(holder);

    /// <summary>Sweeps idle reward gates past
    /// <see cref="RewardGateEvictionThreshold"/> (issue #222).</summary>
    private static void EvictIdleRewardGatesIfNeeded()
        => EvictIdleGates(_rewardGates, RewardGateEvictionThreshold, ref _nextRewardGateSweepTicksUtc);

    /// <summary>Issues and pins the redemption's gate holder; balance every
    /// pin with <see cref="ReleaseRedemptionGate"/> (normally via
    /// <see cref="AcquireRedemptionGateAsync"/>).</summary>
    private static GateHolder GetRedemptionGate(string redemptionId)
        => GetGate(_redemptionGates, redemptionId, RedemptionGateEvictionThreshold, ref _nextRedemptionGateSweepTicksUtc);

    /// <summary>Waits on the redemption's pinned gate and returns the holder
    /// to pass to <see cref="ReleaseRedemptionGate"/>. On a wait failure the
    /// pin is dropped here so it never leaks.</summary>
    private static Task<GateHolder> AcquireRedemptionGateAsync(string redemptionId)
        => WaitGateAsync(GetRedemptionGate(redemptionId));

    /// <summary>Releases the redemption gate's semaphore, then drops its pin.</summary>
    private static void ReleaseRedemptionGate(GateHolder holder) => ReleaseGate(holder);

    /// <summary>Sweeps idle redemption gates past
    /// <see cref="RedemptionGateEvictionThreshold"/> (issue #222).</summary>
    private static void EvictIdleRedemptionGatesIfNeeded()
        => EvictIdleGates(_redemptionGates, RedemptionGateEvictionThreshold, ref _nextRedemptionGateSweepTicksUtc);

    public CurrencyRewardsService(
        ILogger<CurrencyRewardsService> logger,
        IDataService dataService,
        ICurrencyService currencyService,
        // Optional (null-tolerant, keeps old construction sites compiling):
        // when present, a durably-saved redeem/approval publishes
        // CurrencyRewardRedeemedEvent so workflows can react to !redeem the
        // same way they react to native platform redeems.
        IEventBus? eventBus = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _dataService = dataService ?? throw new ArgumentNullException(nameof(dataService));
        _currencyService = currencyService ?? throw new ArgumentNullException(nameof(currencyService));
        _eventBus = eventBus;
    }

    public async Task<IEnumerable<CurrencyReward>> GetRewardsAsync(bool enabledOnly = true)
    {
        return await _dataService.GetCurrencyRewardsAsync(enabledOnly);
    }

    public async Task<CurrencyReward?> GetRewardAsync(string rewardId)
    {
        return await _dataService.GetCurrencyRewardAsync(rewardId);
    }

    public async Task SaveRewardAsync(CurrencyReward reward)
    {
        await _dataService.SaveCurrencyRewardAsync(reward);
        _logger.LogInformation("Saved reward: {RewardName} ({Cost} points)", reward.Name, reward.Cost);
    }

    public async Task DeleteRewardAsync(string rewardId)
    {
        await _dataService.DeleteCurrencyRewardAsync(rewardId);
        _logger.LogInformation("Deleted reward: {RewardId}", rewardId);
    }

    public async Task<string?> RedeemRewardAsync(string rewardId, string username, string platform, string? userInput = null)
    {
        // Serialize redemptions of the same reward so the cooldown, per-user
        // limit and MaxRedemptionsTotal checks cannot be beaten by two rapid
        // concurrent !redeem commands (both would pass before either row is saved).
        var gate = await AcquireRewardGateAsync(rewardId);
        CurrencyReward? reward = null;
        CurrencyRedemption? redemption = null;
        var charged = false;
        try
        {
            // Check if user can redeem
            var (canRedeem, reason) = await CanRedeemAsync(rewardId, username, platform);
            if (!canRedeem)
            {
                _logger.LogWarning("User {Username} cannot redeem reward {RewardId}: {Reason}",
                    username, rewardId, reason);
                return null;
            }

            reward = await _dataService.GetCurrencyRewardAsync(rewardId);
            if (reward == null)
            {
                return null;
            }

            // Deduct currency. A zero-cost reward (legacy/imported row) was
            // never charged, so its charge is a no-op success — short-circuit
            // before RemoveCurrencyAsync, whose <= 0 guard returns false by
            // design (other callers rely on it); treating that false as a
            // failed charge would silently fail every zero-cost redeem even
            // though CanRedeemAsync passed (issue #253, mirroring the
            // reject/refund short-circuits for #169). A negative cost is
            // corrupt data: reject explicitly here instead of relying on
            // that same guard incidentally blocking the charge.
            if (reward.Cost < 0)
            {
                _logger.LogWarning(
                    "User {Username} cannot redeem reward {RewardId}: reward has negative cost {Cost}",
                    username, rewardId, reward.Cost);
                return null;
            }

            if (reward.Cost == 0)
            {
                // Treated as charged so a failed post-charge save still runs
                // RefundFailedRedeemAsync's partial-row cleanup; that path
                // skips the (never-owed) refund itself for Cost <= 0.
                charged = true;
            }
            else
            {
                var removed = await _currencyService.RemoveCurrencyAsync(
                    username, platform, reward.Cost, $"Redeemed: {reward.Name}", "Spend");

                if (!removed)
                {
                    return null;
                }
                charged = true;
            }

            // Create redemption record
            redemption = new CurrencyRedemption
            {
                RewardId = rewardId,
                RewardName = reward.Name,
                Username = username,
                Platform = platform,
                Cost = reward.Cost,
                UserInput = userInput,
                Status = reward.RequiresApproval ? "Pending" : "Approved",
                RedeemedAt = DateTime.UtcNow
            };

            await _dataService.SaveCurrencyRedemptionAsync(redemption);

            // Update reward redemption count
            reward.CurrentRedemptions++;
            await _dataService.SaveCurrencyRewardAsync(reward);

            _logger.LogInformation("User {Username} redeemed reward {RewardName} (ID: {RedemptionId})",
                username, reward.Name, redemption.Id);

            // Fan out only now that the charge AND both saves are durable —
            // and still INSIDE the per-reward gate (issue #129). Publishing
            // after releasing the gate let a rapid second redeem of the same
            // reward durable-save second but publish first whenever this
            // publish did not complete instantly, dispatching rewardredeemed
            // workflows out of durable-save order. Holding the gate across
            // the publish serializes save+publish per reward, so publish
            // order matches save order. PublishRewardRedeemedAsync swallows
            // publish failures (logs only), so a failed publish can never
            // fall into the refund catch for an already-durable redeem; the
            // real EventBus publish is a DropOldest channel enqueue, so
            // holding the gate across it does not materially extend the hold.
            // Approval-gated rewards publish nothing here —
            // ApproveRedemptionAsync publishes exactly once when a moderator
            // approves.
            if (!reward.RequiresApproval)
            {
                await PublishRewardRedeemedAsync(redemption);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to redeem reward {RewardId} for user {Username}",
                rewardId, username);
            // Atomicity: the deduction already landed, so a failed save must
            // not leave the viewer charged for a redemption that never
            // durably happened — refund exactly once (and remove any
            // partially-saved row) before reporting failure.
            if (charged && reward != null)
            {
                await RefundFailedRedeemAsync(username, platform, reward, redemption);
            }
            return null;
        }
        finally
        {
            ReleaseRewardGate(gate);
        }

        return redemption!.Id;
    }

    /// <summary>
    /// Compensating refund for a redeem whose post-deduction saves failed:
    /// adds the cost back exactly once, then best-effort deletes any
    /// partially-saved redemption row so no row counts as a successful redeem.
    /// </summary>
    private async Task RefundFailedRedeemAsync(string username, string platform, CurrencyReward reward, CurrencyRedemption? redemption)
    {
        // Zero/non-positive cost: nothing was ever deducted, so there is
        // nothing to refund. Skip the credit entirely — AddCurrencyAsync
        // rejects amount <= 0 by design (other callers rely on that guard),
        // and its false here must not become a false CRITICAL for a refund
        // that was never owed (issue #169).
        if (reward.Cost > 0)
        {
            try
            {
                // AddCurrencyAsync reports failure by returning false (it never
                // throws) — the bool MUST be checked: only claim "Refunded" when
                // the credit actually landed.
                var refunded = await _currencyService.AddCurrencyAsync(
                    username, platform, reward.Cost,
                    $"Refund: {reward.Name} (redeem failed)", "Refund");
                if (refunded)
                {
                    _logger.LogWarning("Refunded {Cost} to {Username} ({Platform}) after failed redeem of {RewardName}",
                        reward.Cost, username, platform, reward.Name);
                }
                else
                {
                    _logger.LogCritical(
                        "CRITICAL: refund of {Cost} to {Username} ({Platform}) failed after a failed redeem of {RewardName} — manual adjustment may be needed",
                        reward.Cost, username, platform, reward.Name);
                }
            }
            catch (Exception refundEx)
            {
                _logger.LogCritical(refundEx,
                    "CRITICAL: refund of {Cost} to {Username} ({Platform}) failed after a failed redeem of {RewardName} — manual adjustment may be needed",
                    reward.Cost, username, platform, reward.Name);
            }
        }

        if (redemption != null)
        {
            try
            {
                await _dataService.DeleteCurrencyRedemptionAsync(redemption.Id);
            }
            catch (Exception deleteEx)
            {
                _logger.LogError(deleteEx,
                    "Failed to delete redemption {RedemptionId} after refunding its failed redeem",
                    redemption.Id);
            }
        }
    }

    /// <summary>
    /// Best-effort fan-out of a durably-saved redemption onto the event bus
    /// (subscribers dispatch it as the canonical "rewardredeemed" workflow
    /// key). A publish failure never rolls the redeem back — the charge and
    /// row are already durable — it is only logged. Callers invoke this
    /// while holding the per-reward gate (issue #129), so for redeems of the
    /// same reward, publish order matches durable-save order.
    /// </summary>
    private async Task PublishRewardRedeemedAsync(CurrencyRedemption redemption)
    {
        if (_eventBus == null)
        {
            return;
        }

        try
        {
            await _eventBus.PublishAsync(new CurrencyRewardRedeemedEvent
            {
                Source = "Currency",
                Username = redemption.Username,
                Platform = redemption.Platform,
                RewardId = redemption.RewardId,
                RewardName = redemption.RewardName,
                Cost = redemption.Cost,
                RedemptionId = redemption.Id,
                UserInput = redemption.UserInput,
                Status = redemption.Status,
                RedeemedAt = redemption.RedeemedAt,
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to publish rewardredeemed for redemption {RedemptionId}", redemption.Id);
        }
    }

    public async Task<IEnumerable<CurrencyRedemption>> GetRedemptionsAsync(string? status = null, string? username = null)
    {
        return await _dataService.GetCurrencyRedemptionsAsync(status, username);
    }

    public async Task<CurrencyRedemption?> GetRedemptionAsync(string redemptionId)
    {
        return await _dataService.GetCurrencyRedemptionAsync(redemptionId);
    }

    public async Task<bool> ApproveRedemptionAsync(string redemptionId, string approvedBy, string? notes = null)
    {
        // Held across read -> guard -> save -> publish so a concurrent Reject
        // cannot also process this redemption (refund + publish). The holder
        // stays pinned for the whole span (issue #222), so the eviction
        // sweep can never orphan it onto a second semaphore.
        var gate = await AcquireRedemptionGateAsync(redemptionId);
        try
        {
            var redemption = await _dataService.GetCurrencyRedemptionAsync(redemptionId);
            if (redemption == null)
            {
                return false;
            }

            // Only pending redemptions can be approved — a second click (or two
            // moderators racing) must not re-process an already handled row.
            if (redemption.Status != "Pending")
            {
                _logger.LogInformation("Redemption {RedemptionId} not approved: status is {Status}, not Pending",
                    redemptionId, redemption.Status);
                return false;
            }

            // Also hold the per-reward gate across save + publish (issue #129)
            // so racing approvals of DIFFERENT redemptions for the same reward
            // publish in durable-save order — the per-redemption gate above
            // cannot order those. Lock order is redemption gate -> reward
            // gate; no path acquires them in the opposite order (the redeem
            // path holds the reward gate only and never takes a redemption
            // gate), so this cannot deadlock.
            var rewardGate = await AcquireRewardGateAsync(redemption.RewardId);
            try
            {
                redemption.Status = "Approved";
                redemption.ProcessedAt = DateTime.UtcNow;
                redemption.ProcessedBy = approvedBy;
                redemption.Notes = notes;

                try
                {
                    await _dataService.SaveCurrencyRedemptionAsync(redemption);
                }
                catch (Exception ex)
                {
                    // Nothing is durable and nothing was published: retryable.
                    _logger.LogError(ex, "Failed to save approval for redemption {RedemptionId} — not approved, no event published",
                        redemptionId);
                    return false;
                }

                _logger.LogInformation("Redemption {RedemptionId} approved by {ApprovedBy}",
                    redemptionId, approvedBy);

                // The approval is durable — this is the one fan-out for an
                // approval-gated redeem (nothing was published at redeem time),
                // published while still holding the per-reward gate so dispatch
                // order matches durable-save order (issue #129).
                await PublishRewardRedeemedAsync(redemption);

                return true;
            }
            finally
            {
                ReleaseRewardGate(rewardGate);
            }
        }
        finally
        {
            ReleaseRedemptionGate(gate);
        }
    }

    public async Task<bool> RejectRedemptionAsync(string redemptionId, string rejectedBy, string? notes = null)
    {
        // Held across read -> claim -> refund so a concurrent Approve/Reject
        // cannot also process this redemption (double refund, or refund +
        // publish). The holder stays pinned for the whole span (issue #222),
        // so the eviction sweep can never orphan it onto a second semaphore.
        var gate = await AcquireRedemptionGateAsync(redemptionId);
        try
        {
            var redemption = await _dataService.GetCurrencyRedemptionAsync(redemptionId);
            if (redemption == null)
            {
                return false;
            }

            // Guard the refund: rejecting an already-rejected redemption refunded
            // the cost EVERY time, so spamming the reject button minted points.
            // Only Pending rows can be rejected (symmetric with Approve): an
            // already-Approved redemption has been published — its effects
            // fired — so refunding it would hand the viewer the reward AND
            // their points back, and a Reject racing an Approve would then
            // produce both outcomes instead of exactly one.
            if (redemption.Status != "Pending")
            {
                _logger.LogInformation("Redemption {RedemptionId} not rejected: status is {Status}, not Pending",
                    redemptionId, redemption.Status);
                return false;
            }

            // Claim the transition FIRST (the per-redemption gate makes this
            // the CAS: only one caller can hold it and save Rejected). The
            // refund happens only after the claim is durable, so a failed
            // save refunds nothing and a retry cannot mint a second refund.
            var previousStatus = redemption.Status;
            var previousProcessedAt = redemption.ProcessedAt;
            var previousProcessedBy = redemption.ProcessedBy;
            var previousNotes = redemption.Notes;

            redemption.Status = "Rejected";
            redemption.ProcessedAt = DateTime.UtcNow;
            redemption.ProcessedBy = rejectedBy;
            redemption.Notes = notes;

            try
            {
                await _dataService.SaveCurrencyRedemptionAsync(redemption);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save rejection for redemption {RedemptionId} — no refund issued, retry is safe",
                    redemptionId);
                return false;
            }

            // AddCurrencyAsync reports failure by returning false (it never
            // throws) — the bool MUST be checked before claiming the refund.
            // Exception: a zero/non-positive cost (legacy/imported reward)
            // was never charged, so its refund is a no-op success. Short-
            // circuit before calling AddCurrencyAsync, whose <= 0 guard
            // returns false by design (other callers rely on it); treating
            // that false as a failed refund would revert this claim to
            // Pending forever and CRITICAL-log every retry (issue #169).
            bool refunded;
            if (redemption.Cost <= 0)
            {
                refunded = true;
            }
            else
            {
                try
                {
                    refunded = await _currencyService.AddCurrencyAsync(
                        redemption.Username, redemption.Platform, redemption.Cost,
                        $"Refund: {redemption.RewardName} (rejected)", "Refund");
                }
                catch (Exception ex)
                {
                    _logger.LogCritical(ex,
                        "CRITICAL: refund of {Cost} to {Username} ({Platform}) threw for rejected redemption {RedemptionId} — reverting claim",
                        redemption.Cost, redemption.Username, redemption.Platform, redemptionId);
                    refunded = false;
                }
            }

            if (!refunded)
            {
                _logger.LogCritical(
                    "CRITICAL: refund of {Cost} to {Username} ({Platform}) failed for rejected redemption {RedemptionId} — reverting to {PreviousStatus} so the rejection stays retryable",
                    redemption.Cost, redemption.Username, redemption.Platform, redemptionId, previousStatus);

                redemption.Status = previousStatus;
                redemption.ProcessedAt = previousProcessedAt;
                redemption.ProcessedBy = previousProcessedBy;
                redemption.Notes = previousNotes;
                try
                {
                    await _dataService.SaveCurrencyRedemptionAsync(redemption);
                }
                catch (Exception revertEx)
                {
                    _logger.LogCritical(revertEx,
                        "CRITICAL: could not revert redemption {RedemptionId} after its refund failed — row is Rejected without a refund, manual adjustment may be needed",
                        redemptionId);
                }
                return false;
            }

            _logger.LogInformation("Redemption {RedemptionId} rejected by {RejectedBy}, currency refunded",
                redemptionId, rejectedBy);

            return true;
        }
        finally
        {
            ReleaseRedemptionGate(gate);
        }
    }

    public async Task<bool> CompleteRedemptionAsync(string redemptionId, string? notes = null)
    {
        // Same per-redemption gate as Approve/Reject: completing must not race
        // a reject (completed-vs-refunded) or an approve (double outcome).
        // The holder stays pinned for the whole span (issue #222), so the
        // eviction sweep can never orphan it onto a second semaphore.
        var gate = await AcquireRedemptionGateAsync(redemptionId);
        try
        {
            var redemption = await _dataService.GetCurrencyRedemptionAsync(redemptionId);
            if (redemption == null)
            {
                return false;
            }

            // Completing a rejected redemption (already refunded) would make the
            // audit trail claim the reward was fulfilled — refuse instead.
            if (redemption.Status == "Rejected" || redemption.Status == "Completed")
            {
                _logger.LogInformation("Redemption {RedemptionId} not completed: status is {Status}",
                    redemptionId, redemption.Status);
                return false;
            }

            redemption.Status = "Completed";
            redemption.ProcessedAt = DateTime.UtcNow;
            redemption.Notes = notes;

            try
            {
                await _dataService.SaveCurrencyRedemptionAsync(redemption);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save completion for redemption {RedemptionId} — not completed, retry is safe",
                    redemptionId);
                return false;
            }

            // No publish here: the "rewardredeemed" event fired exactly once —
            // at redeem time (auto-approved) or at approval — never again.
            _logger.LogInformation("Redemption {RedemptionId} marked as completed", redemptionId);

            return true;
        }
        finally
        {
            ReleaseRedemptionGate(gate);
        }
    }

    public async Task<(bool CanRedeem, string? Reason)> CanRedeemAsync(string rewardId, string username, string platform)
    {
        var reward = await _dataService.GetCurrencyRewardAsync(rewardId);
        if (reward == null)
        {
            return (false, "Reward not found");
        }

        if (!reward.IsEnabled)
        {
            return (false, "Reward is currently disabled");
        }

        // A negative cost is corrupt data (legacy/imported row): reject
        // explicitly here, mirroring RedeemRewardAsync's charge-step guard
        // (issue #253), instead of letting it pass the balance check below
        // (balance < negative Cost is always false). Without this,
        // CanRedeemAsync returned true and chat surfaced only the generic
        // redeem failure after RedeemRewardAsync rejected it (issue #312).
        // Zero cost stays redeemable: its charge step is a no-op success.
        if (reward.Cost < 0)
        {
            return (false, $"Reward has a negative cost ({reward.Cost})");
        }

        // Check time-limited availability
        var now = DateTime.UtcNow;
        if (reward.AvailableFrom.HasValue && now < reward.AvailableFrom.Value)
        {
            return (false, "This reward is not yet available");
        }
        if (reward.AvailableUntil.HasValue && now > reward.AvailableUntil.Value)
        {
            return (false, "This reward is no longer available");
        }

        // Check balance
        var balance = await _currencyService.GetBalanceAsync(username, platform);
        if (balance < reward.Cost)
        {
            return (false, $"Insufficient balance (need {reward.Cost}, have {balance})");
        }

        // Check total redemptions limit
        if (reward.MaxRedemptionsTotal > 0 && reward.CurrentRedemptions >= reward.MaxRedemptionsTotal)
        {
            return (false, "Reward has reached maximum redemptions");
        }

        // The per-user limit and cooldown both read the viewer's non-rejected
        // history for THIS reward — fetch it once when either check is enabled
        // (previously this ran two full-history queries per redemption).
        List<CurrencyRedemption>? userRewardRedemptions = null;
        if (reward.MaxRedemptionsPerUser > 0 || reward.Cooldown > 0)
        {
            userRewardRedemptions = (await _dataService.GetCurrencyRedemptionsAsync(null, username))
                .Where(r => r.RewardId == rewardId && r.Status != "Rejected")
                .ToList();
        }

        // Check per-user redemptions limit
        if (reward.MaxRedemptionsPerUser > 0 &&
            userRewardRedemptions!.Count >= reward.MaxRedemptionsPerUser)
        {
            return (false, $"You have reached the maximum redemptions for this reward ({reward.MaxRedemptionsPerUser})");
        }

        // Check cooldown
        if (reward.Cooldown > 0)
        {
            var lastRedemption = userRewardRedemptions!
                .OrderByDescending(r => r.RedeemedAt)
                .FirstOrDefault();

            if (lastRedemption != null)
            {
                var timeSinceLastRedemption = DateTime.UtcNow - lastRedemption.RedeemedAt;
                if (timeSinceLastRedemption.TotalSeconds < reward.Cooldown)
                {
                    var remainingSeconds = (int)(reward.Cooldown - timeSinceLastRedemption.TotalSeconds);
                    return (false, $"Reward is on cooldown ({remainingSeconds}s remaining)");
                }
            }
        }

        // Check required loyalty tier (Phase 5)
        if (!string.IsNullOrEmpty(reward.RequiredLoyaltyTier))
        {
            var tiers = (await _dataService.GetLoyaltyTiersAsync()).OrderBy(t => t.MinPoints).ToList();
            var requiredTier = tiers.FirstOrDefault(t =>
                t.Name.Equals(reward.RequiredLoyaltyTier, StringComparison.OrdinalIgnoreCase));

            if (requiredTier != null)
            {
                var userCurrency = await _dataService.GetUserCurrencyAsync(username, platform);
                var totalEarned = userCurrency?.TotalEarned ?? 0;
                if (totalEarned < requiredTier.MinPoints)
                {
                    return (false, $"Requires loyalty tier '{requiredTier.Name}' ({requiredTier.MinPoints:N0} total earned)");
                }
            }
        }

        return (true, null);
    }

    public async Task<IEnumerable<CurrencyReward>> GetRewardsByCategoryAsync(string category)
    {
        var rewards = await _dataService.GetCurrencyRewardsAsync(true);
        return rewards.Where(r => r.Category != null &&
            r.Category.Equals(category, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<IEnumerable<CurrencyReward>> GetAvailableRewardsAsync(string? category = null)
    {
        var rewards = await _dataService.GetCurrencyRewardsAsync(true);
        var now = DateTime.UtcNow;

        var available = rewards.Where(r =>
            (!r.AvailableFrom.HasValue || now >= r.AvailableFrom.Value) &&
            (!r.AvailableUntil.HasValue || now <= r.AvailableUntil.Value));

        if (!string.IsNullOrEmpty(category))
        {
            available = available.Where(r => r.Category != null &&
                r.Category.Equals(category, StringComparison.OrdinalIgnoreCase));
        }

        return available;
    }

    public async Task<(IEnumerable<CurrencyReward> Rewards, int TotalPages)> GetStorePageAsync(
        int page = 1, int pageSize = 5, string? category = null)
    {
        var all = (await GetAvailableRewardsAsync(category)).ToList();
        var totalPages = Math.Max(1, (int)Math.Ceiling((double)all.Count / pageSize));
        page = Math.Clamp(page, 1, totalPages);

        var pageItems = all
            .Skip((page - 1) * pageSize)
            .Take(pageSize);

        return (pageItems, totalPages);
    }
}
