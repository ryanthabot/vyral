using VyralBot.Data;

namespace VyralBot.UI.Services;

/// <summary>
/// Point-in-time Stream FX settings read from the config KV. Re-read per call
/// so settings changes apply without a restart (same pattern as LightsConfig).
/// </summary>
public sealed record StreamEffectsSnapshot(
    string Provider,
    string? BridgeIp,
    string? AppKey,
    IReadOnlyList<string> LightIds,
    string WebhookUrl,
    string? WebhookToken,
    int FlashTimes,
    int FlashIntervalMs,
    string FlashColor,
    string DeckActionsJson,
    /// <summary>PM #89 default (streamer-editable): per-verb flash cooldown in seconds between admitted gated flashes.</summary>
    int FlashCooldownSeconds = StreamEffectsConfigService.DefaultFlashCooldownSeconds,
    /// <summary>PM #89 default (streamer-editable): SetPower debounce in milliseconds between admitted gated power changes.</summary>
    int PowerDebounceMs = StreamEffectsConfigService.DefaultPowerDebounceMs);

/// <summary>
/// Wraps the IDataService config KV for the stream-effect feature (lights
/// providers, flash defaults, Stream Deck actions). Reads are by key only
/// (GetConfigValueAsync has no category parameter); the "StreamEffects"
/// category is stored alongside each write so the Settings page can enumerate
/// the feature's keys via GetConfigsByCategoryAsync.
/// </summary>
/// <remarks>
/// Secrets at rest: <see cref="HueAppKeyKey"/> and <see cref="WebhookTokenKey"/>
/// are stored DPAPI-wrapped (SecretProtector "v1:" envelope, CurrentUser scope)
/// at this read/write seam — the same pattern as DapperDataService's platform /
/// bot secrets. Callers always see plaintext in memory, never the blob. Rows
/// written before this seam (plaintext) still read fine and are re-encrypted
/// lazily on their next save. This facade never logs secret material.
/// </remarks>
public sealed class StreamEffectsConfigService
{
    public const string Category = "StreamEffects";

    public const string LightsProviderKey = "Lights.Provider";
    public const string HueBridgeIpKey = "Lights.Hue.BridgeIp";
    public const string HueAppKeyKey = "Lights.Hue.AppKey";
    public const string HueLightIdsKey = "Lights.Hue.LightIds";
    public const string WebhookUrlKey = "Lights.Webhook.Url";
    public const string WebhookTokenKey = "Lights.Webhook.Token";
    public const string FlashTimesKey = "Lights.Flash.Times";
    public const string FlashIntervalMsKey = "Lights.Flash.IntervalMs";
    public const string FlashColorKey = "Lights.Flash.Color";
    public const string FlashCooldownSecondsKey = "Lights.Flash.CooldownSeconds";
    public const string PowerDebounceMsKey = "Lights.Power.DebounceMs";
    public const string DeckActionsKey = "StreamDeck.Actions";

    public const string DefaultProvider = "None";
    public const int DefaultFlashTimes = 5;
    public const int DefaultFlashIntervalMs = 250;
    public const string DefaultFlashColor = "#FF00AA";
    public const int DefaultFlashCooldownSeconds = 3;
    public const int DefaultPowerDebounceMs = 1000;

    private readonly IDataService _data;

    public StreamEffectsConfigService(IDataService data)
    {
        _data = data ?? throw new ArgumentNullException(nameof(data));
    }

    // Secrets at rest: exactly these two config keys round-trip through
    // SecretProtector (v1: DPAPI envelope, CurrentUser scope). Reads unwrap,
    // writes wrap — every caller above this seam (Settings VM, LightsManager
    // via GetSnapshotAsync, StreamActionsService) keeps seeing plaintext.
    // Legacy plaintext rows read unchanged and are re-encrypted lazily on
    // their next save (no schema change, no destructive migration).
    private static bool IsSecretKey(string key) =>
        key == HueAppKeyKey || key == WebhookTokenKey;

    /// <summary>Raw config read; empty/missing values fall back to <paramref name="fallback"/>.</summary>
    public async Task<string> GetAsync(string key, string fallback = "")
    {
        var value = await _data.GetConfigValueAsync(key).ConfigureAwait(false);
        if (IsSecretKey(key))
        {
            value = SecretProtector.Unprotect(value);
        }
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }

    /// <summary>
    /// Writes one config value under the StreamEffects category. The Hue app
    /// key and webhook token are DPAPI-wrapped before they hit SQLite;
    /// Protect is idempotent so an already-wrapped value is never double-wrapped.
    /// </summary>
    public Task SetAsync(string key, string value)
    {
        if (IsSecretKey(key))
        {
            value = SecretProtector.Protect(value) ?? string.Empty;
        }

        return _data.SetConfigValueAsync(key, value, Category);
    }

    /// <summary>
    /// Lightweight provider-only read (issue #191): the single
    /// <see cref="LightsProviderKey"/> KV lookup with its default — no
    /// other keys, no secret unwraps. This is the hot-path probe for the
    /// mid-flash/mid-power abort check, which polls every ≤50ms during
    /// long delays; callers needing anything beyond provider==Hue must
    /// use <see cref="GetSnapshotAsync"/> instead.
    /// </summary>
    public Task<string> GetProviderAsync() => GetAsync(LightsProviderKey, DefaultProvider);

    /// <summary>
    /// Reads all Stream FX settings with defaults applied (unparseable ints
    /// fall back to their defaults, LightIds are a trimmed CSV).
    /// </summary>
    public async Task<StreamEffectsSnapshot> GetSnapshotAsync()
    {
        var provider = await GetAsync(LightsProviderKey, DefaultProvider).ConfigureAwait(false);
        var bridgeIp = NullIfEmpty(await GetAsync(HueBridgeIpKey).ConfigureAwait(false));
        var appKey = NullIfEmpty(await GetAsync(HueAppKeyKey).ConfigureAwait(false));
        var lightIds = ParseLightIds(await GetAsync(HueLightIdsKey).ConfigureAwait(false));
        var webhookUrl = await GetAsync(WebhookUrlKey).ConfigureAwait(false);
        var webhookToken = NullIfEmpty(await GetAsync(WebhookTokenKey).ConfigureAwait(false));
        var flashTimes = ParseInt(await GetAsync(FlashTimesKey).ConfigureAwait(false), DefaultFlashTimes);
        var flashIntervalMs = ParseInt(await GetAsync(FlashIntervalMsKey).ConfigureAwait(false), DefaultFlashIntervalMs);
        var flashColor = await GetAsync(FlashColorKey, DefaultFlashColor).ConfigureAwait(false);
        var deckActionsJson = await GetAsync(DeckActionsKey, "[]").ConfigureAwait(false);
        var flashCooldownSeconds = ParseInt(await GetAsync(FlashCooldownSecondsKey).ConfigureAwait(false), DefaultFlashCooldownSeconds);
        var powerDebounceMs = ParseInt(await GetAsync(PowerDebounceMsKey).ConfigureAwait(false), DefaultPowerDebounceMs);

        return new StreamEffectsSnapshot(
            provider, bridgeIp, appKey, lightIds, webhookUrl, webhookToken,
            flashTimes, flashIntervalMs, flashColor, deckActionsJson,
            flashCooldownSeconds, powerDebounceMs);
    }

    /// <summary>Convenience writer for the Settings page (all keys in one call).</summary>
    public async Task SaveSnapshotCoreSettingsAsync(StreamEffectsSnapshot s)
    {
        await SetAsync(LightsProviderKey, s.Provider).ConfigureAwait(false);
        await SetAsync(HueBridgeIpKey, s.BridgeIp ?? string.Empty).ConfigureAwait(false);
        await SetAsync(HueAppKeyKey, s.AppKey ?? string.Empty).ConfigureAwait(false);
        await SetAsync(HueLightIdsKey, string.Join(",", s.LightIds)).ConfigureAwait(false);
        await SetAsync(WebhookUrlKey, s.WebhookUrl).ConfigureAwait(false);
        await SetAsync(WebhookTokenKey, s.WebhookToken ?? string.Empty).ConfigureAwait(false);
        await SetAsync(FlashTimesKey, s.FlashTimes.ToString(System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);
        await SetAsync(FlashIntervalMsKey, s.FlashIntervalMs.ToString(System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);
        await SetAsync(FlashColorKey, s.FlashColor).ConfigureAwait(false);
        await SetAsync(DeckActionsKey, s.DeckActionsJson).ConfigureAwait(false);
        await SetAsync(FlashCooldownSecondsKey, s.FlashCooldownSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);
        await SetAsync(PowerDebounceMsKey, s.PowerDebounceMs.ToString(System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);
    }

    /// <summary>CSV split with trim, dropping empties ("A, B,,C" → A,B,C).</summary>
    private static IReadOnlyList<string> ParseLightIds(string? csv) =>
        (csv ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static int ParseInt(string? value, int defaultValue) =>
        int.TryParse(value, out var parsed) ? parsed : defaultValue;

    private static string? NullIfEmpty(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;
}
