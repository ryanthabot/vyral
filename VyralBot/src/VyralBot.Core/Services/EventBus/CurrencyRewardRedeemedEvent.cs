namespace VyralBot.Core.Services.EventBus;

/// <summary>
/// Event published when a viewer redeems a Vyral currency reward
/// (<c>!redeem</c>) and the redemption is durably saved — immediately for
/// auto-approved rewards, or on moderator approval for approval-gated ones.
/// <see cref="WorkflowTriggerService"/>-side subscribers (in the UI project)
/// dispatch this onto the same canonical "rewardredeemed" workflow key the
/// native Twitch/Kick channel-point redeems use, with the same variable
/// shape ({reward}/{cost}, plus {args} from <see cref="UserInput"/>). No
/// platform user id exists on this path (the currency service keys viewers
/// by username + platform), so no userId is carried. The currency service
/// publishes inside its per-reward gate (issue #129), so same-reward
/// publishes enqueue in durable-save order; downstream EventBus handler
/// and workflow execution remain concurrent by design.
/// </summary>
public record CurrencyRewardRedeemedEvent : EventBase
{
    public required string Username { get; init; }
    public required string Platform { get; init; }
    public required string RewardId { get; init; }
    public required string RewardName { get; init; }
    public required int Cost { get; init; }
    public required string RedemptionId { get; init; }
    public string? UserInput { get; init; }
    public string Status { get; init; } = "Approved";
    public DateTime RedeemedAt { get; init; } = DateTime.UtcNow;

    public CurrencyRewardRedeemedEvent()
    {
        Source = "Currency";
    }
}
