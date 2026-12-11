namespace VyralBot.Core.Services.EventBus.Events;

/// <summary>
/// Published when a redemption of one of Vyral's OWN currency rewards
/// (<c>!redeem</c>) has been durably saved and is ready to fan out.
///
/// Published by <c>CurrencyRewardsService</c> only AFTER the redemption row
/// (and the reward counter) are saved: immediately on redeem for
/// auto-approved rewards, and from <c>ApproveRedemptionAsync</c> for
/// approval-required rewards. Never published on a failed redeem (the
/// deduction is refunded instead), on a rejected redemption, or before
/// approval. <c>WorkflowTriggerService</c> subscribes to this event and
/// dispatches the canonical "rewardredeemed" workflow key with it, so a
/// chat redeem can fire the same workflows/overlays/sounds as a native
/// Twitch/Kick channel-point redemption.
/// </summary>
public record CurrencyRewardRedeemedEvent : EventBase
{
    /// <summary>Saved redemption row ID.</summary>
    public required string RedemptionId { get; init; }

    /// <summary>Currency reward ID that was redeemed.</summary>
    public required string RewardId { get; init; }

    /// <summary>Display name of the redeemed reward.</summary>
    public required string RewardName { get; init; }

    /// <summary>Username that redeemed the reward.</summary>
    public required string Username { get; init; }

    /// <summary>Platform the redeem happened on ("Twitch", "Kick", "YouTube", "Discord", ...).</summary>
    public required string Platform { get; init; }

    /// <summary>Points charged for the redemption.</summary>
    public required int Cost { get; init; }

    /// <summary>Free-form input the viewer typed after the reward name, if any.</summary>
    public string? UserInput { get; init; }

    /// <summary>
    /// Platform user ID when the redeeming identity provides one. The Vyral
    /// currency path only knows the username, so this is null today;
    /// consumers that want a {userId} variable fall back to
    /// <see cref="Username"/>.
    /// </summary>
    public string? UserId { get; init; }
}
