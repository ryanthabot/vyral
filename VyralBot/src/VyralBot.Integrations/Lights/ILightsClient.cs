namespace VyralBot.Integrations.Lights;

/// <summary>
/// Controls configured smart lights. Every method returns a user-facing
/// result string and never throws to the caller (mod commands run in chat).
///
/// <paramref name="settingsManualTest"/> is the Settings-page test-flash
/// exemption (issue #89, PM defaults): <c>true</c> only for the streamer's
/// own local test button in Settings → Stream FX. That path is exempt from
/// the offline gate and may use the configured Hue selection as today.
/// Chat, workflow and deck callers must leave it <c>false</c> (the default)
/// so the guardrails in <see cref="LightsManager"/> apply. Provider clients
/// (Hue/webhook) receive the flag only so Hue can honour the settings-test
/// selection fallback; they enforce no gate themselves.
/// </summary>
public interface ILightsClient
{
    Task<string> FlashAsync(string? hexColor, int times, int intervalMs, CancellationToken ct = default, bool settingsManualTest = false);
    Task<string> SetPowerAsync(bool on, CancellationToken ct = default, bool settingsManualTest = false);
    Task<List<LightInfo>> GetLightsAsync(CancellationToken ct = default);

    /// <summary>
    /// Guardrail preflight for the gated (chat) path (issue #139): returns
    /// the block message when an effect of this kind must not fire right
    /// now (provider None/unrecognised, offline, cooldown/debounce, flash
    /// already running, or the provider's allow-list/unconfigured refusal),
    /// or null when it may proceed. <see cref="LightsManager"/> implements
    /// the real gate as a <i>peek</i> — it never consumes the cooldown or
    /// debounce window; the manager re-checks authoritatively at execution.
    /// The default (provider clients and test doubles) is no preflight.
    /// Never used by the Settings manual test.
    /// </summary>
    Task<string?> CheckGateAsync(bool isFlash, CancellationToken ct = default)
        => Task.FromResult<string?>(null);
}
