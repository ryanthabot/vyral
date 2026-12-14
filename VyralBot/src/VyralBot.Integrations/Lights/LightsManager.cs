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
/// cost; workflow authors charge explicitly via currency nodes). The kill
/// also reaches a Hue flash already running: the Hue client is handed a
/// live provider check it polls between toggles (issue #139), so saving
/// None mid-flash stops further toggles and restores the pre-flash state.
/// The poll is provider-only on the hot path when a
/// <c>providerProbe</c> is wired (issue #191) — a single-key read, never
/// the full snapshot re-read per ≤50ms delay slice.
/// <see cref="CheckGateAsync"/> is the non-consuming peek the Discord
/// command path runs before audit/publish so its reply can honestly say
/// "blocked" (with the reason) instead of claiming a gated-off effect
/// triggered; execution through this manager re-gates authoritatively.
///
/// Gate order per gated effect: one light effect at a time (the shared
/// flash/power lock, issue #348) → provider configured → offline gate →
/// per-action cooldown / SetPower debounce → delegate. A null live
/// registry or no live platform fails closed. The one exemption is the
/// Settings-page manual test (<c>settingsManualTest: true</c>, passed only
/// by the Settings test-flash button): it skips the offline gate and the
/// cooldown admission (and does not consume the chat cooldown), and Hue
/// may use the configured selection as today; the provider check and the
/// while-running effect lock still apply. Blocked calls return a ⚠️ result
/// string and never touch the provider; blocked attempts do not extend
/// the cooldown window (it starts when an attempt is admitted).
/// <see cref="FlashAsync"/>/<see cref="SetPowerAsync"/> delegate to the
/// provider client without catching, so its contract flows through:
/// transport/bridge failures return failure strings, while caller
/// cancellation propagates as <see cref="OperationCanceledException"/> on
/// the webhook path (issue #309; the Hue path polls the token and reports
/// a stopped/failure string). <see cref="GetLightsAsync"/> is read-only
/// discovery, is not gated, and throws
/// <see cref="InvalidOperationException"/> when no provider is configured.
/// </summary>
public sealed class LightsManager(
    Func<Task<LightsConfig>> config,
    HttpMessageHandler? handler = null,
    IStreamLiveRegistry? liveRegistry = null,
    Func<Task<string>>? providerProbe = null) : ILightsClient
{
    public const string NotConfiguredMessage =
        "⚠️ Lights are not configured (pick a provider in Settings → Stream FX).";

    /// <summary>PM default: per-verb (flash) chat cooldown, seconds between admitted gated flashes. Streamer-editable via <c>Lights.Flash.CooldownSeconds</c>.</summary>
    public const int DefaultFlashCooldownSeconds = 3;

    /// <summary>PM default: SetPower debounce, milliseconds between admitted gated power changes. Streamer-editable via <c>Lights.Power.DebounceMs</c>.</summary>
    public const int DefaultPowerDebounceMs = 1000;

    public const string OfflineMessage =
        "⚠️ Lights blocked while offline — no streaming platform is currently live.";

    /// <summary>One-effect-at-a-time refusal: a flash or power change is already in flight (also the preflight answer while any effect runs).</summary>
    public const string AlreadyRunningMessage =
        "⚠️ A light effect is already running — skipped.";

    /// <summary>One light effect at a time (issue #348): a single shared
    /// lock serializes <see cref="FlashAsync"/> and <see cref="SetPowerAsync"/>
    /// because both mutate light state — a flash snapshots the originals and
    /// restores them when its loop ends, so a power change landing mid-flash
    /// would report success and then be silently reverted by that restore
    /// (and two overlapping power changes could interleave their
    /// snapshot/PUT phases). Rapid deck/chat/workflow triggers that arrive
    /// while any effect runs are dropped (not queued, <c>WaitAsync(0)</c>) so
    /// concurrent effects can never fight over light state or flood the
    /// bridge. Kept for every caller, including the Settings test flash.</summary>
    private readonly SemaphoreSlim _effectLock = new(1, 1);

    private readonly object _gateLock = new();
    private DateTimeOffset? _lastFlashAt;
    private DateTimeOffset? _lastPowerAt;

    public async Task<string> FlashAsync(string? hexColor, int times, int intervalMs, CancellationToken ct = default, bool settingsManualTest = false)
    {
        if (!await _effectLock.WaitAsync(0).ConfigureAwait(false))
        {
            return AlreadyRunningMessage;
        }

        try
        {
            var snapshot = await config().ConfigureAwait(false);
            var client = CreateClient(snapshot);
            if (client is null)
            {
                return NotConfiguredMessage;
            }

            if (!settingsManualTest && TryGate(snapshot, isFlash: true, admit: true) is { } blocked)
            {
                return blocked;
            }

            return await client.FlashAsync(hexColor, times, intervalMs, ct, settingsManualTest).ConfigureAwait(false);
        }
        finally
        {
            _effectLock.Release();
        }
    }

    public async Task<string> SetPowerAsync(bool on, CancellationToken ct = default, bool settingsManualTest = false)
    {
        // Shared one-effect lock (issue #348), same non-queuing refusal as
        // FlashAsync: a power change must never run concurrently with a
        // flash (whose restore would clobber a success already reported)
        // or with another power change (interleaved snapshot/PUT phases).
        // Acquired before the gate so a refused call consumes no debounce
        // window — exactly as a refused flash consumes no cooldown.
        if (!await _effectLock.WaitAsync(0).ConfigureAwait(false))
        {
            return AlreadyRunningMessage;
        }

        try
        {
            var snapshot = await config().ConfigureAwait(false);
            var client = CreateClient(snapshot);
            if (client is null)
            {
                return NotConfiguredMessage;
            }

            if (!settingsManualTest && TryGate(snapshot, isFlash: false, admit: true) is { } blocked)
            {
                return blocked;
            }

            return await client.SetPowerAsync(on, ct, settingsManualTest).ConfigureAwait(false);
        }
        finally
        {
            _effectLock.Release();
        }
    }

    public async Task<List<LightInfo>> GetLightsAsync(CancellationToken ct = default)
    {
        var snapshot = await config().ConfigureAwait(false);
        var client = CreateClient(snapshot)
            ?? throw new InvalidOperationException(NotConfiguredMessage);
        return await client.GetLightsAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Guardrail preflight (issue #139): the same checks <see cref="FlashAsync"/>
    /// / <see cref="SetPowerAsync"/> enforce, in the same order — provider
    /// configured → effect lock free (either verb peek reports a running
    /// flash <i>or</i> power change, issue #348) → offline →
    /// cooldown/debounce peek →
    /// provider-level allow-list/configuration — but as a <i>peek</i>: it
    /// never records an admission, so the cooldown/debounce window still
    /// starts only when an effect is actually admitted at execution. The
    /// Discord dispatch path runs this before audit/publish so a gated-off
    /// effect gets a blocked reply (and no audit row) instead of a false
    /// "triggered" claim; execution re-gates here authoritatively, which
    /// also covers workflow/deck triggers that never preflight.
    /// </summary>
    public async Task<string?> CheckGateAsync(bool isFlash, CancellationToken ct = default)
    {
        _ = ct; // Config reads are local KV lookups; nothing here blocks on the network.
        var snapshot = await config().ConfigureAwait(false);
        if (!IsProvider(snapshot, "HUE") && !IsProvider(snapshot, "WEBHOOK"))
        {
            return NotConfiguredMessage;
        }

        // Peek mirrors execution for BOTH verbs (issue #348): while any
        // effect (flash or power) is in flight, execution refuses the call,
        // so the preflight must report the same refusal here — otherwise
        // the Discord path would publish/audit a "triggered" effect that
        // execution then drops.
        if (_effectLock.CurrentCount == 0)
        {
            return AlreadyRunningMessage;
        }

        if (TryGate(snapshot, isFlash, admit: false) is { } blocked)
        {
            return blocked;
        }

        // Delegate-level refusals the manager gate cannot see, mirrored so
        // the Discord reply names the real block reason before publishing.
        if (IsProvider(snapshot, "HUE"))
        {
            if (string.IsNullOrWhiteSpace(snapshot.HueBridgeIp) || string.IsNullOrWhiteSpace(snapshot.HueAppKey))
            {
                return HueLightsClient.UnconfiguredMessage;
            }

            if (!HueLightsClient.IsValidBridgeIp(snapshot.HueBridgeIp))
            {
                return HueLightsClient.InvalidBridgeIpMessage;
            }

            if ((snapshot.HueLightIds?.Count ?? 0) == 0)
            {
                return HueLightsClient.NoLightsSelectedMessage;
            }

            // Dot-segment light ids (issue #260) mirror the Hue client's
            // refusal so the Discord blocked reply names the real reason
            // (and nothing is published/audited) instead of escaping through.
            if ((snapshot.HueLightIds ?? []).Any(HueLightsClient.IsDotSegmentLightId))
            {
                return HueLightsClient.InvalidLightIdMessage;
            }
        }
        else if (IsProvider(snapshot, "WEBHOOK"))
        {
            if (string.IsNullOrWhiteSpace(snapshot.WebhookUrl))
            {
                return WebhookLightsClient.UnconfiguredMessage;
            }

            if (!WebhookLightsClient.IsValidUrl(snapshot.WebhookUrl))
            {
                return WebhookLightsClient.InvalidUrlMessage;
            }
        }

        return null;
    }

    /// <summary>
    /// The single guardrail gate for gated (chat/workflow/deck) effects.
    /// Returns a block message when the effect must not fire; otherwise —
    /// when <paramref name="admit"/> — records the admission time
    /// (atomically, so concurrent repeats cannot both pass) and returns
    /// null. The preflight peek (<see cref="CheckGateAsync"/>) passes
    /// <c>admit: false</c> and records nothing.
    /// </summary>
    private string? TryGate(LightsConfig snapshot, bool isFlash, bool admit)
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

                if (admit) _lastFlashAt = now;
                return null;
            }

            var debounce = TimeSpan.FromMilliseconds(Math.Max(0, snapshot.PowerDebounceMs));
            if (_lastPowerAt is { } lastPower
                && debounce > TimeSpan.Zero
                && now - lastPower < debounce)
            {
                return "⚠️ Lights power change debounced — ignored a rapid repeat.";
            }

            if (admit) _lastPowerAt = now;
            return null;
        }
    }

    private bool AnyPlatformLive() =>
        liveRegistry is not null &&
        (liveRegistry.IsLive("Twitch") ||
         liveRegistry.IsLive("Kick") ||
         liveRegistry.IsLive("YouTube"));

    private static bool IsProvider(LightsConfig snapshot, string provider) =>
        IsProviderName(snapshot.Provider, provider);

    private static bool IsProviderName(string? provider, string name) =>
        string.Equals((provider ?? string.Empty).Trim(), name, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Mid-effect abort check (issue #191): the Hue client's shouldAbort
    /// polls this between toggles and in ≤50ms slices of long flash
    /// delays. When a lightweight provider-only probe is wired (the
    /// production composition root passes a single-key config read) the
    /// hot path reads only the provider — never the full lights snapshot
    /// (12 KV reads incl. DPAPI secret unwraps). Without a probe it
    /// falls back to the full config read, preserving the original
    /// semantics: abort unless the provider is still Hue (Provider=None
    /// above all). A faulting probe faults the caller fail-closed (the
    /// Hue client aborts + restores on any abort-check exception).
    /// </summary>
    private async Task<bool> ShouldAbortMidEffectAsync() =>
        !IsProviderName(
            providerProbe is not null
                ? await providerProbe().ConfigureAwait(false)
                : (await config().ConfigureAwait(false)).Provider,
            "HUE");

    private ILightsClient? CreateClient(LightsConfig snapshot)
    {
        switch ((snapshot.Provider ?? string.Empty).Trim().ToUpperInvariant())
        {
            case "HUE":
                return new HueLightsClient(
                    () => Task.FromResult((snapshot.HueBridgeIp, snapshot.HueAppKey, snapshot.HueLightIds ?? [])),
                    handler,
                    // Mid-flash kill (issue #139), cheapened (issue #191):
                    // probe the live provider between toggles — provider-
                    // only on the hot path when wired; saving anything
                    // other than Hue (Provider=None above all) aborts.
                    shouldAbort: ShouldAbortMidEffectAsync);
            case "WEBHOOK":
                return new WebhookLightsClient(
                    () => Task.FromResult((snapshot.WebhookUrl ?? string.Empty, snapshot.WebhookToken)),
                    handler);
            default:
                return null;
        }
    }
}
