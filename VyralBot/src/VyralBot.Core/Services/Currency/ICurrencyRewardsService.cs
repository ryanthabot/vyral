using VyralBot.Data.Entities;

namespace VyralBot.Core.Services.Currency;

/// <summary>
/// Service for managing currency rewards and redemptions.
/// </summary>
public interface ICurrencyRewardsService
{
    /// <summary>
    /// Get all available rewards.
    /// </summary>
    Task<IEnumerable<CurrencyReward>> GetRewardsAsync(bool enabledOnly = true);

    /// <summary>
    /// Get a specific reward by ID.
    /// </summary>
    Task<CurrencyReward?> GetRewardAsync(string rewardId);

    /// <summary>
    /// Create or update a reward.
    /// </summary>
    Task SaveRewardAsync(CurrencyReward reward);

    /// <summary>
    /// Delete a reward.
    /// </summary>
    Task DeleteRewardAsync(string rewardId);

    /// <summary>
    /// Redeem a reward for a user. Atomic: when the cost has been deducted
    /// but a save then fails, the cost is refunded exactly once and any
    /// partially-saved redemption row is removed. On durable success of an
    /// auto-approved reward, exactly one CurrencyRewardRedeemedEvent is
    /// published (dispatched as "rewardredeemed" workflows); approval-gated
    /// rewards publish nothing until <see cref="ApproveRedemptionAsync"/>.
    /// The publish happens inside the per-reward gate (issue #129), so for
    /// rapid concurrent redeems of the same reward, publish order matches
    /// durable-save order.
    /// </summary>
    /// <returns>Redemption ID if successful, null if failed</returns>
    Task<string?> RedeemRewardAsync(string rewardId, string username, string platform, string? userInput = null);

    /// <summary>
    /// Get all redemptions (optionally filtered by status or username).
    /// </summary>
    Task<IEnumerable<CurrencyRedemption>> GetRedemptionsAsync(string? status = null, string? username = null);

    /// <summary>
    /// Get a specific redemption by ID.
    /// </summary>
    Task<CurrencyRedemption?> GetRedemptionAsync(string redemptionId);

    /// <summary>
    /// Approve a redemption (moderator action). On success publishes exactly
    /// one CurrencyRewardRedeemedEvent — the single "rewardredeemed" fan-out
    /// for an approval-gated redeem — while holding the per-reward gate, so
    /// racing approvals publish in durable-save order (issue #129).
    /// </summary>
    Task<bool> ApproveRedemptionAsync(string redemptionId, string approvedBy, string? notes = null);

    /// <summary>
    /// Reject a pending redemption and refund currency (moderator action).
    /// Only Pending rows can be rejected. The Rejected claim is saved before
    /// the refund and the refund's bool result is checked: when the refund
    /// reports failure the claim is reverted to Pending (CRITICAL-logged) and
    /// false is returned, so the rejection stays retryable and a refund is
    /// never claimed when none landed. Approve/Reject/Complete are serialized
    /// per redemption, so exactly one outcome wins a race.
    /// </summary>
    Task<bool> RejectRedemptionAsync(string redemptionId, string rejectedBy, string? notes = null);

    /// <summary>
    /// Mark a redemption as completed.
    /// </summary>
    Task<bool> CompleteRedemptionAsync(string redemptionId, string? notes = null);

    /// <summary>
    /// Check if a user can redeem a reward (cooldown, limits, balance).
    /// A negative <c>Cost</c> (corrupt legacy/imported row) is rejected
    /// explicitly, mirroring <see cref="RedeemRewardAsync"/>; a zero cost
    /// stays redeemable (its charge step is a no-op success, #253/#312).
    /// </summary>
    Task<(bool CanRedeem, string? Reason)> CanRedeemAsync(string rewardId, string username, string platform);

    /// <summary>
    /// Get rewards filtered by category.
    /// </summary>
    Task<IEnumerable<CurrencyReward>> GetRewardsByCategoryAsync(string category);

    /// <summary>
    /// Get currently available rewards (respecting time-limited availability).
    /// </summary>
    Task<IEnumerable<CurrencyReward>> GetAvailableRewardsAsync(string? category = null);

    /// <summary>
    /// Get paginated store listing for chat command.
    /// </summary>
    Task<(IEnumerable<CurrencyReward> Rewards, int TotalPages)> GetStorePageAsync(int page = 1, int pageSize = 5, string? category = null);
}
