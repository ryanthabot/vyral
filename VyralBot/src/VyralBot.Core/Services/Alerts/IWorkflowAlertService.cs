namespace VyralBot.Core.Services.Alerts;

/// <summary>
/// Outcome of one workflow alert request: <see cref="Shown"/> plus a human
/// message that doubles as the node's failure reason / success output.
/// Mirrors the non-throwing <c>StreamControlOutcome</c> contract the
/// OBS/clip workflow nodes use.
/// </summary>
public sealed record WorkflowAlertOutcome(bool Shown, string Message);

/// <summary>
/// Alert-overlay capability consumed by the <c>show_alert</c> workflow node.
/// Same seam as <see cref="VyralBot.Core.Services.Audio.ISoundService"/> for
/// <c>play_sound</c>: the workflow engine resolves this Core service lazily
/// from the execution context, and the UI layer registers an implementation
/// that adapts over the WPF alert service (<c>IAlertService</c>) — the engine
/// itself has no UI dependencies and must not reference WPF alert types
/// (animation/position enums), so this contract is string-only.
///
/// Implementations MUST apply the persisted alert settings exactly like a
/// live event alert (master enable toggle, per-event toggles,
/// do-not-disturb — i.e. the UI service's apply-settings path), never bypass
/// them. They are best-effort and must never throw: a suppressed or failed
/// alert comes back as <see cref="WorkflowAlertOutcome.Shown"/> false with a
/// helpful message instead of a throw, so the node can fail onto its error
/// branch instead of reporting false success. An alert accepted into the
/// bounded FIFO queue while another alert is on screen counts as shown.
/// </summary>
public interface IWorkflowAlertService
{
    /// <summary>
    /// Shows an alert overlay (or queues it behind the current one).
    /// <see cref="WorkflowAlertOutcome.Shown"/> is false when the alert was
    /// suppressed by the persisted gating (do-not-disturb, master toggle or
    /// per-event toggle) or could not be shown.
    /// </summary>
    Task<WorkflowAlertOutcome> ShowAlertAsync(string title, string username, string? message, string? imageUrl);
}
