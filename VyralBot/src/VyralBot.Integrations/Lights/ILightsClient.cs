namespace VyralBot.Integrations.Lights;

/// <summary>
/// Controls configured smart lights. <see cref="FlashAsync"/> and
/// <see cref="SetPowerAsync"/> return a user-facing result string and do
/// not throw for transport/bridge failures — those come back as failure
/// strings (mod commands run in chat). Caller cancellation is the one
/// exception to that rule: when the caller's token is cancelled,
/// <see cref="OperationCanceledException"/> propagates from that token
/// instead of a failure string (issue #309 — the webhook client's
/// Flash/SetPower and its error-body read rethrow when the caller's token
/// is cancelled, and <see cref="LightsManager"/> delegates without
/// catching, so the propagation flows through it; an HttpClient timeout,
/// whose caller's token is not cancelled, still returns the failure
/// string). The Hue client instead polls the caller's token as its
/// mid-effect abort check and reports caller cancellation as a
/// stopped/failure string. Callers that pass a cancellable token must
/// therefore be prepared for <see cref="OperationCanceledException"/> on
/// the webhook path. <see cref="GetLightsAsync"/> does not return a result
/// string: it throws <see cref="InvalidOperationException"/> when lights
/// cannot be listed (Hue: unconfigured/invalid bridge or a sanitized
/// transport failure; <see cref="LightsManager"/>: no provider configured),
/// while the webhook provider — which has no discovery endpoint — returns
/// an empty list.
///
/// <paramref name="settingsManualTest"/> is the Settings-page test-flash
/// exemption (issue #89, PM defaults): <c>true</c> only for the streamer's
/// own local test button in Settings → Stream FX. That path is exempt from
/// the offline gate and may use the configured Hue selection as today.
/// Chat, workflow and deck callers must leave it <c>false</c> (the default)
/// so the guardrails in <see cref="LightsManager"/> apply. Provider clients
/// (Hue/webhook) receive the flag only so Hue can honour the settings-test
/// selection fallback; they enforce no gate themselves.
///
/// Result strings follow the prefix convention consumers key on: success
/// starts with ✅/💡, failure with ❌, warning with ⚠️.
/// <c>DeckActionExecutor.Msg</c> derives its Ok flag solely from the
/// ✅/💡 prefix — a plain (unprefixed) success string would surface as a
/// deck failure (issue #367, the webhook flash string) — and
/// <see cref="LightsServiceAdapter"/> maps ❌/⚠️ to a failed result.
/// </summary>
public interface ILightsClient
{
    Task<string> FlashAsync(string? hexColor, int times, int intervalMs, CancellationToken ct = default, bool settingsManualTest = false);
    Task<string> SetPowerAsync(bool on, CancellationToken ct = default, bool settingsManualTest = false);
    Task<List<LightInfo>> GetLightsAsync(CancellationToken ct = default);

    /// <summary>
    /// Guardrail preflight for the gated (chat) path (issue #139): returns
    /// the block message when an effect of this kind must not fire right
    /// now (provider None/unrecognised, offline, cooldown/debounce, an
    /// effect — flash or power — already running, or the provider's
    /// allow-list/unconfigured refusal),
    /// or null when it may proceed. <see cref="LightsManager"/> implements
    /// the real gate as a <i>peek</i> — it never consumes the cooldown or
    /// debounce window; the manager re-checks authoritatively at execution.
    /// The default (provider clients and test doubles) is no preflight.
    /// Never used by the Settings manual test.
    /// </summary>
    Task<string?> CheckGateAsync(bool isFlash, CancellationToken ct = default)
        => Task.FromResult<string?>(null);
}
