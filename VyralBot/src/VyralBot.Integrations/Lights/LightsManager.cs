using VyralBot.Core.Services.StreamStatus;

namespace VyralBot.Integrations.Lights;

/// <summary>
/// Point-in-time lights settings; captured per call so settings changes
/// apply without a restart. The guardrail fields (<see cref="RequireLive"/>,
/// <see cref="FlashCooldownSeconds"/>, <see cref="PowerDebounceMs"/>) carry
/// the PM-decided #89 defaults (see <see cref="LightsManager"/>) and are
/// streamer-editable via the Stream FX settings.
/// </summary>
public sealed record LightsConfig(
    string Provider,
    string? HueBridgeIp = null,
    string? HueAppKey = null,
    IReadOnlyList<string>? HueLightIds = null,
    string? WebhookUrl = null,
    string? WebhookToken = null,
    bool RequireLive = true,
    int FlashCooldownSeconds = LightsManager.DefaultFlashCooldownSeconds,
    int PowerDebounceMs = LightsManager.DefaultPowerDebounceMs);

/// <summary>
/// Facade that routes ILightsClient calls to the configured provider
/// ("Hue" | "Webhook" | "None") and enforces the physical-device
/// guardrails (issue #89, PM defaults) at this single seam — the one
/// behind both the Discord <c>StreamEffectSubscriber</c> and the workflow
/// <c>ILightsService</c> adapter, and also used by VyralDeck — so no
/// chat/workflow/deck path can bypass them. Config is re-read per call.
///
/// Kill switch: the provider opt-in itself. Provider "None" (or anything
/// unrecognised) blocks every path on every call — that is the instant
/// kill; set it back to Hue/Webhook to re-enable. There is no separate
/// kill-switch setting and no currency charge (tier gating is the chat
/// cost; workflow authors charge explicitly via currency nodes).
///
/// Gate order per gated effect: provider configured → offline gate →
/// per-action cooldown / SetPower debounce → delegate. A null live
/// registry or no live platform fails closed. The one exemption is the
/// Settings-page manual test (<c>settingsManualTest: true</c>, passed only
/// by the Settings test-flash button): it skips the offline gate and the
/// cooldown admission (and does not consume the chat cooldown), and Hue
/// may use the configured selection as today; the provider check and the
/// while-running flash lock still apply. Blocked calls return a ⚠️ result
/// string and never touch the provider; blocked attempts do not extend
/// the cooldown window (it starts when an attempt is admitted).
/// <see cref="GetLightsAsync"/> is read-only discovery and is not gated.
/// </summary>
public sealed class LightsManager(
    Func<Task<LightsConfig>> config,
    HttpMessageHandler? handler = null,
    IStreamLiveRegistry? liveRegistry = null) : ILightsClient
{
    public const string NotConfiguredMessage =
        "⚠️ Lights are not configured (pick a provider in Settings → Stream FX).";

    /// <summary>PM default: per-verb (flash) chat cooldown, seconds between admitted gated flashes. Streamer-editable via <c>Lights.Flash.CooldownSeconds</c>.</summary>
    public const int DefaultFlashCooldownSeconds = 3;

    /// <summary>PM default: SetPower debounce, milliseconds between admitted gated power changes. Streamer-editable via <c>Lights.Power.DebounceMs</c>.</summary>
    public const int DefaultPowerDebounceMs = 1000;

    public const string OfflineMessage =
        "⚠️ Lights blocked while offline — no streaming platform is currently live.";

    /// <summary>Flash debounce: one flash loop at a time. Rapid deck/chat
    /// triggers that arrive while a flash runs are dropped (not queued) so
    /// concurrent loops can never fight over light state or flood the bridge.
    /// Kept for every caller, including the Settings test flash.</summary>
    private readonly SemaphoreSlim _flashLock = new(1, 1);

    private readonly object _gateLock = new();
    private DateTimeOffset? _lastFlashAt;
    private DateTimeOffset? _lastPowerAt;

    public async Task<string> FlashAsync(string? hexColor, int times, int intervalMs, CancellationToken ct = default, bool settingsManualTest = false)
    {
        if (!await _flashLock.WaitAsync(0).ConfigureAwait(false))
        {
            return "⚠️ A light effect is already running — skipped.";
        }

        try
        {
            var snapshot = await config().ConfigureAwait(false);
            var client = CreateClient(snapshot);
            if (client is null)
            {
                return NotConfiguredMessage;
            }

            if (!settingsManualTest && TryGate(snapshot, isFlash: true) is { } blocked)
            {
                return blocked;
            }

            return await client.FlashAsync(hexColor, times, intervalMs, ct, settingsManualTest).ConfigureAwait(false);
        }
        finally
        {
            _flashLock.Release();
        }
    }

    public async Task<string> SetPowerAsync(bool on, CancellationToken ct = default, bool settingsManualTest = false)
    {
        var snapshot = await config().ConfigureAwait(false);
        var client = CreateClient(snapshot);
        if (client is null)
        {
            return NotConfiguredMessage;
        }

        if (!settingsManualTest && TryGate(snapshot, isFlash: false) is { } blocked)
        {
            return blocked;
        }

        return await client.SetPowerAsync(on, ct, settingsManualTest).ConfigureAwait(false);
    }

    public async Task<List<LightInfo>> GetLightsAsync(CancellationToken ct = default)
    {
        var snapshot = await config().ConfigureAwait(false);
        var client = CreateClient(snapshot)
            ?? throw new InvalidOperationException(NotConfiguredMessage);
        return await client.GetLightsAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The single guardrail gate for gated (chat/workflow/deck) effects.
    /// Returns a block message when the effect must not fire; otherwise
    /// records the admission time (atomically, so concurrent repeats
    /// cannot both pass) and returns null.
    /// </summary>
    private string? TryGate(LightsConfig snapshot, bool isFlash)
    {
        if (snapshot.RequireLive && !AnyPlatformLive())
        {
            return OfflineMessage;
        }

        var now = DateTimeOffset.UtcNow;
        lock (_gateLock)
        {
            if (isFlash)
            {
                var cooldown = TimeSpan.FromSeconds(Math.Max(0, snapshot.FlashCooldownSeconds));
                if (_lastFlashAt is { } lastFlash
                    && cooldown > TimeSpan.Zero
                    && now - lastFlash < cooldown)
                {
                    var remaining = (int)Math.Ceiling((cooldown - (now - lastFlash)).TotalSeconds);
                    return $"⚠️ Light flash cooldown — wait {remaining}s before flashing again.";
                }

                _lastFlashAt = now;
                return null;
            }

            var debounce = TimeSpan.FromMilliseconds(Math.Max(0, snapshot.PowerDebounceMs));
            if (_lastPowerAt is { } lastPower
                && debounce > TimeSpan.Zero
                && now - lastPower < debounce)
            {
                return "⚠️ Lights power change debounced — ignored a rapid repeat.";
            }

            _lastPowerAt = now;
            return null;
        }
    }

    private bool AnyPlatformLive() =>
        liveRegistry is not null &&
        (liveRegistry.IsLive("Twitch") ||
         liveRegistry.IsLive("Kick") ||
         liveRegistry.IsLive("YouTube"));

    private ILightsClient? CreateClient(LightsConfig snapshot)
    {
        switch ((snapshot.Provider ?? string.Empty).Trim().ToUpperInvariant())
        {
            case "HUE":
                return new HueLightsClient(
                    () => Task.FromResult((snapshot.HueBridgeIp, snapshot.HueAppKey, snapshot.HueLightIds ?? [])),
                    handler);
            case "WEBHOOK":
                return new WebhookLightsClient(
                    () => Task.FromResult((snapshot.WebhookUrl ?? string.Empty, snapshot.WebhookToken)),
                    handler);
            default:
                return null;
        }
    }
}
