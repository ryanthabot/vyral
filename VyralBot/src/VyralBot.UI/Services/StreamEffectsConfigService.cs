using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Profiles;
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
/// providers, flash defaults, Stream Deck actions). The snapshot reads the
/// whole "StreamEffects" category in ONE GetConfigsByCategoryAsync query
/// and maps keys in memory (issue #368) — never twelve sequential
/// single-key reads. The mid-flash provider probe
/// (<see cref="GetProviderAsync"/>) is a single-key read served from a
/// short-TTL cache (see its remarks).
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

    // Issue #368: the provider probe polls every ≤50ms during a flash
    // (inter-cycle delay slices, per-PUT checks, the 5s snapshot poll).
    // Serving those polls from a 250ms-TTL single-key cache collapses
    // hundreds of SQLite connection opens per long flash into a handful,
    // while SetAsync(LightsProviderKey, ...) invalidates immediately so
    // the mid-flash kill switch still lands on the next poll. Only this
    // service writes Lights.Provider (scout-verified: SetAsync /
    // SaveSnapshotCoreSettingsAsync are the sole writers), so the cache
    // can never go stale behind a write that bypasses it — the worst
    // case for any other hypothetical writer is one TTL window. Issue
    // #382: a profile switch is the other invalidation trigger — the
    // ctor subscribes to ProfileSwitchedEvent and drops the cache, so
    // the previous profile's provider/config can never be served to the
    // new profile's effects. Issue #389: that bus handler alone can lag
    // under EventBus saturation (queued channel, DropOldest), so the
    // primary seam is now the synchronous IProfileSwitchCacheRegistry
    // registration below — ProfileService drops this cache on the switch
    // thread itself, before the event is even published; the bus
    // subscription remains as belt-and-braces.
    private static readonly TimeSpan ProviderCacheTtl = TimeSpan.FromMilliseconds(250);

    private readonly IDataService _data;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly object _providerCacheLock = new();
    private string? _cachedProvider;
    private DateTimeOffset _providerCacheExpiresAt;
    // Bumped on every invalidation (kill-switch write or profile switch);
    // a probe read that started before a concurrent invalidation must not
    // store its (pre-invalidation) value into the cache afterwards.
    private long _providerCacheGeneration;

    public StreamEffectsConfigService(IDataService data, IEventBus? eventBus = null,
        IProfileSwitchCacheRegistry? switchCacheRegistry = null)
        : this(data, () => DateTimeOffset.UtcNow, eventBus, switchCacheRegistry)
    {
    }

    /// <summary>Clock-seam ctor for tests (TTL expiry without wall-clock sleeps).</summary>
    internal StreamEffectsConfigService(IDataService data, Func<DateTimeOffset> utcNow, IEventBus? eventBus = null,
        IProfileSwitchCacheRegistry? switchCacheRegistry = null)
    {
        _data = data ?? throw new ArgumentNullException(nameof(data));
        _utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));

        // Issue #382: the provider TTL cache (and any future snapshot cache)
        // is keyed to the active profile's database — ProfileAwareDataService
        // re-points on a switch, but the cached provider value does not.
        // Drop the caches on every ProfileSwitchedEvent (the same hook
        // CurrencyService / WatchtimeService / ChatEventSettingsService use)
        // so the next probe re-reads the new profile instead of serving the
        // previous profile's provider until the TTL expires. Synchronous
        // Subscribe: this is a constructor, and the production EventBus
        // registers synchronously (see IEventBus.Subscribe remarks).
        //
        // Issue #389: the bus dispatches through a queued channel, so that
        // handler can lag arbitrarily under saturation (or be dropped by
        // DropOldest) while ProfileAwareDataService already serves the new
        // profile. The registry registration is therefore the PRIMARY
        // seam: ProfileService.SwitchProfileAsync invokes it synchronously
        // on the switch thread, right after rewriting
        // current_profile.txt and before publishing the event. The bus
        // subscription above stays as belt-and-braces (a second drop is a
        // harmless clear + generation bump).
        switchCacheRegistry?.Register(InvalidateCaches);

        if (eventBus != null)
        {
            eventBus.Subscribe<ProfileSwitchedEvent>(_ =>
            {
                InvalidateCaches();
                return Task.CompletedTask;
            });
        }
    }

    /// <summary>
    /// Drops every in-memory Stream FX cache (issue #382). Currently the
    /// only cached value is the provider probe's TTL entry; the snapshot
    /// read (<see cref="GetSnapshotAsync"/>) is a single uncached category
    /// query, so there is no snapshot cache to drop — this seam exists so
    /// a future snapshot cache hooks the same profile-switch invalidation
    /// instead of silently going stale across profiles. Bumping the
    /// generation also stops a probe read that started before the switch
    /// from caching its pre-switch (previous-profile) value.
    /// </summary>
    public void InvalidateCaches()
    {
        lock (_providerCacheLock)
        {
            _cachedProvider = null;
            _providerCacheGeneration++;
        }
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
        return MapRawValue(key, value, fallback);
    }

    /// <summary>
    /// The one read-semantics mapper shared by the single-key read and the
    /// snapshot's in-memory mapping: secret keys unwrap exactly once
    /// (legacy plaintext passes through), empty/missing falls back.
    /// </summary>
    private static string MapRawValue(string key, string? value, string fallback)
    {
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
    /// A provider write invalidates the probe cache on success (issue
    /// #368) so the next <see cref="GetProviderAsync"/> poll re-reads.
    /// </summary>
    public async Task SetAsync(string key, string value)
    {
        if (IsSecretKey(key))
        {
            value = SecretProtector.Protect(value) ?? string.Empty;
        }

        await _data.SetConfigValueAsync(key, value, Category).ConfigureAwait(false);

        if (key == LightsProviderKey)
        {
            InvalidateCaches();
        }
    }

    /// <summary>
    /// Lightweight provider-only read (issue #191): the single
    /// <see cref="LightsProviderKey"/> KV lookup with its default — no
    /// other keys, no secret unwraps. This is the hot-path probe for the
    /// mid-flash/mid-power abort check, which polls every ≤50ms during
    /// long delays; callers needing anything beyond provider==Hue must
    /// use <see cref="GetSnapshotAsync"/> instead.
    /// </summary>
    /// <remarks>
    /// Issue #368: repeated polls are served from a short-TTL cache — at
    /// most one store read per TTL window, and the first call after
    /// expiry re-reads. <see cref="SetAsync"/> for the provider key
    /// invalidates immediately (every production provider write funnels
    /// through it), so the kill switch still bites on the very next poll.
    /// A faulting read propagates and is never cached: the cache is only
    /// written after a successful read, preserving the fail-closed
    /// abort-check semantics of #139/#191.
    /// </remarks>
    public async Task<string> GetProviderAsync()
    {
        long generation;
        lock (_providerCacheLock)
        {
            if (_cachedProvider is not null && _utcNow() < _providerCacheExpiresAt)
                return _cachedProvider;
            generation = _providerCacheGeneration;
        }

        var value = await GetAsync(LightsProviderKey, DefaultProvider).ConfigureAwait(false);

        lock (_providerCacheLock)
        {
            // A kill-switch write landed while the read was in flight:
            // its value predates the write, so don't cache it past the
            // invalidation — the next poll re-reads and sees the new
            // provider. (This poll still returns the raced value once;
            // that is the read/write overlap itself, not cache staleness.)
            if (generation == _providerCacheGeneration)
            {
                _cachedProvider = value;
                _providerCacheExpiresAt = _utcNow() + ProviderCacheTtl;
            }
        }

        return value;
    }

    /// <summary>
    /// Reads all Stream FX settings with defaults applied (unparseable ints
    /// fall back to their defaults, LightIds are a trimmed CSV).
    /// Issue #368: ONE category query mapped in memory (secret keys still
    /// unwrap exactly once each); a key missing from the category result
    /// keeps today's default.
    /// </summary>
    public async Task<StreamEffectsSnapshot> GetSnapshotAsync()
    {
        var rows = await _data.GetConfigsByCategoryAsync(Category).ConfigureAwait(false);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            values[row.Key] = row.Value;
        }

        string Value(string key, string fallback = "") =>
            MapRawValue(key, values.TryGetValue(key, out var raw) ? raw : null, fallback);

        var provider = Value(LightsProviderKey, DefaultProvider);
        var bridgeIp = NullIfEmpty(Value(HueBridgeIpKey));
        var appKey = NullIfEmpty(Value(HueAppKeyKey));
        var lightIds = ParseLightIds(Value(HueLightIdsKey));
        var webhookUrl = Value(WebhookUrlKey);
        var webhookToken = NullIfEmpty(Value(WebhookTokenKey));
        var flashTimes = ParseInt(Value(FlashTimesKey), DefaultFlashTimes);
        var flashIntervalMs = ParseInt(Value(FlashIntervalMsKey), DefaultFlashIntervalMs);
        var flashColor = Value(FlashColorKey, DefaultFlashColor);
        var deckActionsJson = Value(DeckActionsKey, "[]");
        var flashCooldownSeconds = ParseInt(Value(FlashCooldownSecondsKey), DefaultFlashCooldownSeconds);
        var powerDebounceMs = ParseInt(Value(PowerDebounceMsKey), DefaultPowerDebounceMs);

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
