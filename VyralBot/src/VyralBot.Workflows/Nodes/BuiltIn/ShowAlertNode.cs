using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using VyralBot.Workflows.Abstractions;
using VyralBot.Workflows.Models;
using VyralBot.Workflows.Runtime;
using ExecutionContext = VyralBot.Workflows.Runtime.ExecutionContext;

namespace VyralBot.Workflows.Nodes;

/// <summary>
/// Shows the alert overlay via the UI-registered <see cref="IAlertWorkflowBridge"/>
/// (which adapts <c>IAlertService</c> with its persisted settings applied, so
/// the master toggle, per-event toggles and do-not-disturb gate the alert
/// exactly as they gate live platform alerts). Config: "Title" (required,
/// variable-substituted, e.g. "Reward Redeemed!"), optional "Username"
/// (defaults to "{username}" — the triggering user), optional "Message" and
/// optional "ImageUrl" (both variable-substituted; redemption variables
/// {reward}/{cost}/{username}/{message} are in scope for rewardredeemed flows).
/// A missing bridge, an empty title, a suppressed alert (bridge false) or a
/// bridge failure fails the node so the error branch can route around it —
/// a suppressed alert is never reported as success.
/// </summary>
public class ShowAlertNode : INode
{
    public string Type => "show_alert";
    public string Category => "Streaming";
    public string Title => "Show Alert";

    public async Task<NodeResult> ExecuteAsync(WorkflowNode node, ExecutionContext ctx)
    {
        var title = ctx.Substitute(NodeConfig.Get(node, "Title")).Trim();
        if (string.IsNullOrWhiteSpace(title))
            return NodeResult.Fail("No alert title configured");

        var bridge = ctx.Services.GetService<IAlertWorkflowBridge>();
        if (bridge is null)
            return NodeResult.Fail("show_alert: alert overlay is not available (IAlertWorkflowBridge is not registered)");

        var username = ctx.Substitute(NodeConfig.Get(node, "Username", "{username}")).Trim();
        var messageRaw = ctx.Substitute(NodeConfig.Get(node, "Message")).Trim();
        var imageUrlRaw = ctx.Substitute(NodeConfig.Get(node, "ImageUrl")).Trim();
        string? message = string.IsNullOrWhiteSpace(messageRaw) ? null : messageRaw;
        string? imageUrl = string.IsNullOrWhiteSpace(imageUrlRaw) ? null : imageUrlRaw;

        try
        {
            var shown = await bridge.ShowAlertAsync(title, username, message, imageUrl).ConfigureAwait(false);
            if (!shown)
            {
                ctx.Logger.LogInformation(
                    "[workflow] show_alert: alert '{Title}' for '{Username}' was not shown (alerts disabled, event toggle off, or do-not-disturb active)",
                    title, username);
                return NodeResult.Fail(
                    $"Alert '{title}' was not shown (alerts disabled, event toggle off, or do-not-disturb active)");
            }

            ctx.Logger.LogInformation("[workflow] show_alert: '{Title}' - {Username}", title, username);
            return NodeResult.Success(title);
        }
        catch (OperationCanceledException) when (ctx.CancellationToken.IsCancellationRequested)
        {
            // Run-level cancellation: rethrow so the runtime records "Cancelled"
            // instead of routing the error branch on a dying run (StreamControl pattern).
            throw;
        }
        catch (Exception ex)
        {
            ctx.Logger.LogInformation("[workflow] show_alert: showing '{Title}' failed: {Error}", title, ex.Message);
            return NodeResult.Fail($"Showing alert '{title}' failed: {ex.Message}");
        }
    }
}
