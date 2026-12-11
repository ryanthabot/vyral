using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using VyralBot.Core.Services.StreamEffects;
using VyralBot.Workflows.Models;
using VyralBot.Workflows.Runtime;
using ExecutionContext = VyralBot.Workflows.Runtime.ExecutionContext;

namespace VyralBot.Workflows.Nodes;

/// <summary>
/// Flashes the configured smart lights (Philips Hue / generic webhook, via
/// the Core <see cref="ILightsService"/>) — the physical-device effect a
/// reward-redemption or event flow fires. Config: "Color" (#RRGGBB, block
/// default #FF00AA; empty passes null so the provider default applies),
/// "Times" (default 5, clamped 1–20), "IntervalMs" (default 250, clamped
/// 50–5000); every value is variable-substituted and unparsable numbers fall
/// back to the defaults rather than failing the flow. Lights not configured,
/// bridge offline or another effect already running fails the node so the
/// error branch can route around it.
/// </summary>
public class LightsFlashNode : INode
{
    public string Type => "lights_flash";
    public string Category => "Lights";
    public string Title => "Lights: Flash";

    public async Task<NodeResult> ExecuteAsync(WorkflowNode node, ExecutionContext ctx)
    {
        var color = ctx.Substitute(NodeConfig.Get(node, "Color", "#FF00AA")).Trim();
        var times = ParseClamped(ctx.Substitute(NodeConfig.Get(node, "Times", "5")), fallback: 5, min: 1, max: 20);
        var intervalMs = ParseClamped(ctx.Substitute(NodeConfig.Get(node, "IntervalMs", "250")), fallback: 250, min: 50, max: 5000);

        return await LightsNodeHelper.RunAsync(ctx, "lights_flash",
            lights => lights.FlashAsync(color.Length == 0 ? null : color, times, intervalMs, ctx.CancellationToken))
            .ConfigureAwait(false);
    }

    private static int ParseClamped(string raw, int fallback, int min, int max) =>
        int.TryParse(raw, out var parsed) ? Math.Clamp(parsed, min, max) : fallback;
}

/// <summary>
/// Turns the configured smart lights on or off (via the Core
/// <see cref="ILightsService"/>). Config: "Action" — "On" (block default) or
/// "Off", variable-substituted. Anything else fails the node without touching
/// the lights (stricter than the chat/deck anything-not-off-means-on parsing:
/// a physical-device block should never guess). Lights not configured or
/// bridge offline fails the node so the error branch can route around it.
/// </summary>
public class LightsPowerNode : INode
{
    public string Type => "lights_power";
    public string Category => "Lights";
    public string Title => "Lights: Power";

    public async Task<NodeResult> ExecuteAsync(WorkflowNode node, ExecutionContext ctx)
    {
        var action = ctx.Substitute(NodeConfig.Get(node, "Action", "On")).Trim();

        return action.ToLowerInvariant() switch
        {
            "on" => await LightsNodeHelper.RunAsync(ctx, "lights_power:on",
                lights => lights.SetPowerAsync(true, ctx.CancellationToken)).ConfigureAwait(false),
            "off" => await LightsNodeHelper.RunAsync(ctx, "lights_power:off",
                lights => lights.SetPowerAsync(false, ctx.CancellationToken)).ConfigureAwait(false),
            _ => NodeResult.Fail($"Unknown lights power action '{action}' (use On or Off)")
        };
    }
}

/// <summary>
/// Shared runner for the lights nodes: resolves the Core lights service,
/// executes one action and maps the outcome onto <see cref="NodeResult"/>
/// without ever throwing. Run-level cancellation is rethrown so the runtime
/// records "Cancelled" (see <see cref="WaitNode"/>'s cancellation handling).
/// </summary>
internal static class LightsNodeHelper
{
    public static async Task<NodeResult> RunAsync(
        ExecutionContext ctx,
        string what,
        Func<ILightsService, Task<LightsResult>> action)
    {
        var lights = ctx.Services.GetService<ILightsService>();
        if (lights is null)
            return NodeResult.Fail($"{what}: lights are not available (ILightsService is not registered)");

        try
        {
            var outcome = await action(lights).ConfigureAwait(false);
            if (!outcome.Success)
            {
                ctx.Logger.LogInformation("[workflow] {What} failed: {Message}", what, outcome.Message);
                return NodeResult.Fail(outcome.Message);
            }

            ctx.Logger.LogInformation("[workflow] {What}: {Message}", what, outcome.Message);
            return NodeResult.Success(outcome.Message);
        }
        catch (OperationCanceledException) when (ctx.CancellationToken.IsCancellationRequested)
        {
            // Run-level cancellation: rethrow so the runtime records "Cancelled"
            // instead of routing the error branch / error handler on a dying run.
            throw;
        }
        catch (Exception ex)
        {
            ctx.Logger.LogInformation("[workflow] {What} failed: {Error}", what, ex.Message);
            return NodeResult.Fail($"{what} failed: {ex.Message}");
        }
    }
}
