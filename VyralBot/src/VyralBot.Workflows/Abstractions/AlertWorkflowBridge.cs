namespace VyralBot.Workflows.Abstractions;

/// <summary>
/// Alert-overlay capability bridge consumed by the <c>show_alert</c> workflow
/// node. Same seam as <see cref="IStreamControlWorkflowBridge"/> /
/// <see cref="IDiscordWorkflowBridge"/>: the engine has no UI dependencies, so
/// the UI layer registers an implementation that adapts over
/// <c>IAlertService</c> (VyralBot.UI) — reusing its existing gating (master
/// toggle, per-event toggles, do-not-disturb) instead of bypassing it.
/// Nodes resolve it lazily from <see cref="Runtime.ExecutionContext"/>.Services
/// and must treat a missing registration as a failed node result, never a throw.
/// Implementations are best-effort: they return false (with the reason logged
/// by the implementation) instead of throwing when the alert is suppressed or
/// fails, so flows can route the error branch. Strings only — no WPF types
/// cross this seam (animation/position/duration come from the persisted alert
/// settings inside the UI implementation).
/// </summary>
public interface IAlertWorkflowBridge
{
    /// <summary>
    /// Shows the alert overlay with the given (already variable-substituted)
    /// content. Returns true when the alert was shown or accepted into the
    /// FIFO queue; false when it was suppressed (alerts disabled, the event
    /// toggle for <paramref name="title"/> off, or do-not-disturb active) or
    /// failed to show.
    /// </summary>
    Task<bool> ShowAlertAsync(string title, string username, string? message, string? imageUrl);
}
