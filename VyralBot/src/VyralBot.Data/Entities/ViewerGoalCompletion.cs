namespace VyralBot.Data.Entities;

/// <summary>
/// Records that a single viewer completed a SocialGoal (one row per GoalId + ViewerId).
/// </summary>
public class ViewerGoalCompletion
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>The SocialGoal that was completed.</summary>
    public Guid GoalId { get; set; }

    /// <summary>Unified viewer identity of the completer.</summary>
    public string ViewerId { get; set; } = "";

    public string Username { get; set; } = "";

    /// <summary>Platform identity string ("Twitch", "Kick", "YouTube", ...).</summary>
    public string Platform { get; set; } = "";

    public DateTime CompletedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Whether the goal reward has already been granted to this viewer.</summary>
    public bool RewardApplied { get; set; }

    /// <summary>
    /// Durable write-ahead intent marker (issue #518): persisted BEFORE the
    /// currency credit is attempted, and cleared only when
    /// <see cref="RewardApplied"/> is persisted. A row left with
    /// RewardCreditPending=true and RewardApplied=false means a previous
    /// process died somewhere between intent and applied-save; the next
    /// evaluation recovers it exactly once (ledger-checked — see
    /// SocialGoalService) instead of crediting blindly.
    /// </summary>
    public bool RewardCreditPending { get; set; }
}
