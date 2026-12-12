using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using VyralBot.Core.Services.Alerts;
using VyralBot.Workflows.Models;
using VyralBot.Workflows.Runtime;
using ExecutionContext = VyralBot.Workflows.Runtime.ExecutionContext;

namespace VyralBot.Workflows.Nodes;

/// <summary>
/// Shows an alert overlay via the Core <see cref="IWorkflowAlertService"/>
/// (UI-adapted over the WPF alert service, so the persisted gating —
/// do-not-disturb, master toggle, per-event toggles — and the persisted
/// animation/position/duration all apply exactly like a live event alert).
/// Config: "Title" (required, variable-substituted), optional "Username"
/// (defaults to the triggering user), optional "Message" and "ImageUrl"
/// (all variable-substituted). A suppressed alert (gating off) fails the
/// node so the error branch can route around it — never false success.
/// </summary>
public class ShowAlertNode : INode
{
    public string Type => "show_alert";
    public string Category => "Streaming";
    public string Title => "Show Alert";

    public async Task<NodeResult> ExecuteAsync(WorkflowNode node, ExecutionContext ctx)
    {
        var alerts = ctx.Services.GetService<IWorkflowAlertService>();
        if (alerts is null)
            return NodeResult.Fail("IWorkflowAlertService is not available");

        var title = ctx.Substitute(NodeConfig.Get(node, "Title")).Trim();
        if (string.IsNullOrWhiteSpace(title))
            return NodeResult.Fail("No alert title configured");

        var username = ctx.Substitute(NodeConfig.Get(node, "Username")).Trim();
        if (string.IsNullOrWhiteSpace(username))
            username = ctx.Username ?? string.Empty;

        var message = ctx.Substitute(NodeConfig.Get(node, "Message")).Trim();
        var imageUrl = ctx.Substitute(NodeConfig.Get(node, "ImageUrl")).Trim();

        try
        {
            var outcome = await alerts.ShowAlertAsync(
                title,
                username,
                string.IsNullOrWhiteSpace(message) ? null : message,
                string.IsNullOrWhiteSpace(imageUrl) ? null : imageUrl)
                .ConfigureAwait(false);

            if (!outcome.Shown)
            {
                ctx.Logger.LogInformation(
                    "[workflow] show_alert: '{Title}' - {Username} was not shown: {Message}",
                    title, username, outcome.Message);
                return NodeResult.Fail(outcome.Message);
            }

            ctx.Logger.LogInformation(
                "[workflow] show_alert: {Message}", outcome.Message);
            return NodeResult.Success(outcome.Message);
        }
        catch (OperationCanceledException) when (ctx.CancellationToken.IsCancellationRequested)
        {
            // Run-level cancellation: rethrow so the runtime records "Cancelled"
            // instead of routing the error branch on a dying run (StreamControl
            // nodes pattern).
            throw;
        }
        catch (Exception ex)
        {
            ctx.Logger.LogInformation("[workflow] show_alert: showing '{Title}' failed: {Error}", title, ex.Message);
            return NodeResult.Fail($"Showing alert '{title}' failed: {ex.Message}");
        }
    }
}
