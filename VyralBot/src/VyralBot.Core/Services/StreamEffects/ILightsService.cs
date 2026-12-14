namespace VyralBot.Core.Services.StreamEffects;

/// <summary>
/// Outcome of one lights action: <see cref="Success"/> plus a human message
/// that doubles as the caller's failure reason / success output. Mirrors the
/// result-string contract of the Integrations lights client (non-throwing
/// for provider problems; caller cancellation propagates),
/// without exposing that client (in VyralBot.Integrations) to consumers that
/// only reference Core — notably the workflow nodes in VyralBot.Workflows,
/// which resolve this interface lazily from the execution context exactly
/// like <c>ISoundService</c>.
/// </summary>
public sealed record LightsResult(bool Success, string Message);

/// <summary>
/// Controls the streamer's configured smart lights (Philips Hue over the
/// local bridge, or a generic webhook) for workflow execution. The single
/// implementation adapts the existing <c>ILightsClient</c> singleton, so
/// workflow triggers share the same provider config (re-read per call) and
/// one-effect-at-a-time lock as the VyralDeck buttons and chat
/// stream-effect commands.
/// Implementations never throw for provider problems (not configured,
/// bridge offline, effect already running): those come back as a failed
/// <see cref="LightsResult"/> so a workflow's error branch can route around
/// them. Run-level cancellation is the one exception — it propagates.
/// </summary>
public interface ILightsService
{
    /// <summary>Flashes the configured lights in <paramref name="hexColor"/> (null = provider default/alert), <paramref name="times"/> times every <paramref name="intervalMs"/> ms.</summary>
    Task<LightsResult> FlashAsync(string? hexColor, int times, int intervalMs, CancellationToken ct = default);

    /// <summary>Turns the configured lights on or off.</summary>
    Task<LightsResult> SetPowerAsync(bool on, CancellationToken ct = default);
}
