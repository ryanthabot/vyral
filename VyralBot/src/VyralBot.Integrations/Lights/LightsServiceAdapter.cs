using VyralBot.Core.Services.StreamEffects;

namespace VyralBot.Integrations.Lights;

/// <summary>
/// Core-side <see cref="ILightsService"/> adapter over the existing
/// <see cref="ILightsClient"/> singleton (the LightsManager facade). This is
/// the seam that lets VyralBot.Workflows drive the lights without referencing
/// Integrations: the UI composition root registers this adapter against the
/// SAME LightsManager instance the deck/chat triggers use, so provider
/// config (re-read per call), the one-effect lock (flash and power
/// serialized, issue #348) and the fail-fast provider behavior are
/// shared, not duplicated.
///
/// The client contract returns a user-facing result string and does not
/// throw for transport/bridge failures (failure strings returned), so
/// success is mapped off its message prefix — the same convention
/// DeckActionExecutor.Msg uses: "❌"/"⚠️" (invalid color, not configured,
/// bridge offline, effect already running) are failures; "💡 …" and
/// "✅ …" are successes (every provider success string carries one of
/// those prefixes — see <see cref="ILightsClient"/>; the webhook flash
/// string was the lone plain-string exception, fixed in issue #367).
/// Defensive catches turn any unexpected throw into a failed
/// result so workflow nodes can route their error branch; caller
/// cancellation is the one exception — an
/// <see cref="OperationCanceledException"/> from the caller's token (e.g.
/// the webhook path, issue #309) still propagates. The caught text is
/// scrubbed through the shared <see cref="LightsFailureSanitizer"/> before
/// it reaches the workflow error branch, logs or chat (issue #249, the
/// same sanitization Hue received in #216): credentials, URLs, paths and
/// control chars are stripped, a numeric HTTP status is kept, and benign
/// text passes through unchanged.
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
            return new LightsResult(false, $"Lights flash failed: {SafeFailureReason(ex)}");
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
            return new LightsResult(false, $"Lights power switch failed: {SafeFailureReason(ex)}");
        }
    }

    /// <summary>
    /// Chat/log-safe failure reason for an unexpected client throw
    /// (issue #249): the exception text is scrubbed through the shared
    /// helper (credentials, URL/path tokens and control chars stripped;
    /// benign words preserved), a numeric HTTP status is kept when the
    /// throw carries one, and text that scrubs to nothing falls back to
    /// a generic reason. Only the top-level exception text is considered
    /// — inner exceptions are never echoed.
    /// </summary>
    private static string SafeFailureReason(Exception ex)
    {
        var scrubbed = LightsFailureSanitizer.ScrubDescription(ex.Message);
        if (ex is HttpRequestException { StatusCode: { } statusCode })
        {
            return scrubbed.Length > 0
                ? $"{scrubbed} (HTTP {(int)statusCode})"
                : $"the lights service responded {(int)statusCode}";
        }

        return scrubbed.Length > 0
            ? scrubbed
            : "the lights service could not complete the request";
    }

    private static bool IsFailure(string? message) =>
        message is not null &&
        (message.StartsWith("❌", StringComparison.Ordinal) ||
         message.StartsWith("⚠️", StringComparison.Ordinal));
}
