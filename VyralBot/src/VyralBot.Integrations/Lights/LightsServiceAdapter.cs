using VyralBot.Core.Services.StreamEffects;

namespace VyralBot.Integrations.Lights;

/// <summary>
/// Core-side <see cref="ILightsService"/> adapter over the existing
/// <see cref="ILightsClient"/> singleton (the LightsManager facade). This is
/// the seam that lets VyralBot.Workflows drive the lights without referencing
/// Integrations: the UI composition root registers this adapter against the
/// SAME LightsManager instance the deck/chat triggers use, so provider
/// config (re-read per call), the flash debounce lock and the fail-fast
/// provider behavior are shared, not duplicated.
///
/// The client contract returns a user-facing result string and never throws,
/// so success is mapped off its message prefix — the same convention
/// DeckActionExecutor.Msg uses: "❌"/"⚠️" (invalid color, not configured,
/// bridge offline, effect already running) are failures; "💡 …", "✅ …" and
/// the webhook client's plain "Webhook light flash triggered." are
/// successes. Defensive catches turn any unexpected throw into a failed
/// result so workflow nodes can route their error branch; run-level
/// cancellation (the caller's token) still propagates.
/// </summary>
public sealed class LightsServiceAdapter(ILightsClient lights) : ILightsService
{
    private readonly ILightsClient _lights = lights ?? throw new ArgumentNullException(nameof(lights));

    public async Task<LightsResult> FlashAsync(string? hexColor, int times, int intervalMs, CancellationToken ct = default)
    {
        try
        {
            var message = await _lights.FlashAsync(hexColor, times, intervalMs, ct).ConfigureAwait(false);
            return new LightsResult(!IsFailure(message), message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new LightsResult(false, $"Lights flash failed: {ex.Message}");
        }
    }

    public async Task<LightsResult> SetPowerAsync(bool on, CancellationToken ct = default)
    {
        try
        {
            var message = await _lights.SetPowerAsync(on, ct).ConfigureAwait(false);
            return new LightsResult(!IsFailure(message), message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new LightsResult(false, $"Lights power switch failed: {ex.Message}");
        }
    }

    private static bool IsFailure(string? message) =>
        message is not null &&
        (message.StartsWith("❌", StringComparison.Ordinal) ||
         message.StartsWith("⚠️", StringComparison.Ordinal));
}
