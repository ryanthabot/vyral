using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Linking;
using VyralBot.Core.Services.Profiles;
using VyralBot.Core.Services.StreamStatus;
using VyralBot.Data;
using VyralBot.Data.Entities;

namespace VyralBot.Core.Services.Currency;

/// <summary>
/// Service for managing user currency balances and transactions.
/// </summary>
public class CurrencyService : ICurrencyService
{
    private readonly ILogger<CurrencyService> _logger;
    private readonly IDataService _dataService;
    private readonly ICurrencyBoostService _boostService;
    private readonly ILoyaltyTierService _loyaltyTierService;
    private readonly IMultiPlatformBonusService? _multiPlatformBonus;
    private readonly IStreamLiveRegistry? _streamLiveRegistry;
    private CurrencySetting? _cachedSettings;
    private DateTime _settingsCacheTime = DateTime.MinValue;
    private readonly TimeSpan _settingsCacheDuration = TimeSpan.FromMinutes(5);
    // Issue #395 generation stamp (WebServer #333 pattern): bumped by
    // every profile-switch invalidation BEFORE the caches clear. A fill
    // started under an older generation (settings load, unified-config
    // read, unified-target resolution, chat-activity/first-chat stamps)
    // must not repopulate the caches when it completes after the switch —
    // its values belong to the previous profile. Fills capture the
    // generation at start and check it again at write time.
    private long _profileCacheGeneration;
    // Issue #413: the generation check and the cache write must be atomic
    // w.r.t. the bump+clear in InvalidateProfileScopedCaches. Every
    // generation-guarded fill re-checks the generation INSIDE this lock at
    // write time, and invalidation bumps+clears under the same lock — so a
    // fill's write is either wholly before the bump (and is then cleared)
    // or wholly after (and its in-lock check fails). Leaf lock only: never
    // held across an await or an external call.
    private readonly object _profileCacheLock = new();
    // Issue #424 single-flight load gates: on a cold/TTL-expired/
    // post-switch miss, every concurrent caller used to issue its own
    // SQLite read (and its own default-create save for settings). The
    // first caller now loads while the rest wait on the gate, then
    // double-check the cache (and re-capture the generation) inside the
    // gate — the generation check+write stays atomic under
    // _profileCacheLock above (issues #395/#413 unchanged). Each gate is
    // held only across its own data-service read(s): loads never nest
    // (settings load never reads the unified config and vice versa —
    // callers sequence GetSettings before ResolveUnifiedTarget), and
    // profile invalidation never takes a gate (it bumps+clears under
    // _profileCacheLock only), so a switch can never deadlock a loader:
    // the in-flight fill simply observes the generation change, loops,
    // and re-reads against the new profile while still holding the gate.
    private readonly SemaphoreSlim _settingsLoadGate = new(1, 1);
    private readonly SemaphoreSlim _unifiedConfigLoadGate = new(1, 1);
    private readonly Func<DateTime> _utcNow;

    // Issue #91: the generic chat handler calls AwardChatActivityAsync and
    // AwardFirstChatBonusAsync for every non-command message, and both used
    // to SELECT the currency row every time — the chat-activity one even when
    // it then returned "still on cooldown". Two bounded in-memory maps now
    // answer the repeat-message cases without SQLite:
    //  - _chatActivityStamps: canonical "user:platform" -> last awarded (or
    //    persisted-seeded) chat-activity time. Checked under the account
    //    gate before any DB read, so cooled-down repeats are pure memory
    //    while the gate still serializes the award itself. A stamp miss
    //    falls through to the persisted LastChatActivityUpdate exactly as
    //    before (restart/external writes seed the stamp from the DB value).
    //  - _firstChatBonusKnown: canonical "user:platform" -> when the bonus
    //    decision was made (paid, or a row already existed). The check itself
    //    is unchanged on a miss; a failed payout deliberately does NOT mark
    //    the viewer known, so the next message retries as before.
    // Both die with the profile (cleared alongside the settings/unified
    // caches below) and are pruned past a fixed capacity — pruning only ever
    // costs one re-check against the DB, never a wrong award. Mirrors the
    // bounded-dedup pattern in FirstTimeChatterService.
    private static readonly TimeSpan FirstChatBonusKnownMaxAge = TimeSpan.FromHours(1);
    private const int HotPathStampPruneThreshold = 4096;
    private readonly ConcurrentDictionary<string, DateTime> _chatActivityStamps = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _firstChatBonusKnown = new(StringComparer.Ordinal);

    public CurrencyService(
        ILogger<CurrencyService> logger,
        IDataService dataService,
        ICurrencyBoostService boostService,
        ILoyaltyTierService loyaltyTierService,
        IMultiPlatformBonusService? multiPlatformBonus = null,
        IStreamLiveRegistry? streamLiveRegistry = null,
        IEventBus? eventBus = null,
        Func<DateTime>? utcNow = null,
        IProfileSwitchCacheRegistry? switchCacheRegistry = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _dataService = dataService ?? throw new ArgumentNullException(nameof(dataService));
        _boostService = boostService ?? throw new ArgumentNullException(nameof(boostService));
        _loyaltyTierService = loyaltyTierService ?? throw new ArgumentNullException(nameof(loyaltyTierService));
        _multiPlatformBonus = multiPlatformBonus;
        _streamLiveRegistry = streamLiveRegistry;
        _utcNow = utcNow ?? (static () => DateTime.UtcNow);

        // The settings cache and the per-account unified-target cache are not
        // keyed by profile, so they must be dropped whenever the active profile
        // changes — otherwise the new profile is served the previous profile's
        // currency settings / link resolutions until the TTLs expire.
        //
        // Issue #389 audit: this same bus-only hook lagged under EventBus
        // saturation exactly like StreamEffectsConfigService's, with looser
        // backstops (settings 5min / unified-target 60s / unified-config 30s
        // TTLs). The synchronous registry is now the primary seam; the bus
        // subscription remains as belt-and-braces (a second clear is a no-op).
        switchCacheRegistry?.Register(InvalidateProfileScopedCaches);

        if (eventBus != null)
        {
            eventBus.SubscribeAsync<ProfileSwitchedEvent>(async e =>
            {
                _logger.LogInformation(
                    "Profile switched ({OldProfile} -> {NewProfile}); invalidating currency caches",
                    e.OldProfileName, e.NewProfileName);

                InvalidateProfileScopedCaches();
                await Task.CompletedTask;
            });
        }
    }

    /// <summary>
    /// Drops every profile-scoped currency cache (issue #389 seam shared by
    /// the synchronous profile-switch registry and the belt-and-braces
    /// ProfileSwitchedEvent handler).
    /// </summary>
    private void InvalidateProfileScopedCaches()
    {
        // Bump first (issue #395), then clear — both under
        // _profileCacheLock (issue #413) so the bump+clear is atomic
        // w.r.t. a fill's check+write: any in-flight fill stamped with the
        // old generation observes the mismatch at its in-lock write check
        // and discards, and a fill that wrote just before the bump is
        // cleared here.
        lock (_profileCacheLock)
        {
            Interlocked.Increment(ref _profileCacheGeneration);
            _cachedSettings = null;
            _settingsCacheTime = DateTime.MinValue;
            _unifiedCache.Clear();
            _unifiedConfigCheckedAtUtc = DateTime.MinValue;
            _chatActivityStamps.Clear();
            _firstChatBonusKnown.Clear();
        }
    }

    // Cache-hit probe under the lock (issue #413): generation capture
    // and the cached-field reads are atomic w.r.t. the bump+clear, so a
    // hit can never serve the previous profile. Returns the cached
    // settings on a fresh hit, else null (generation still captured).
    private CurrencySetting? TryGetCachedSettings(out long generation)
    {
        lock (_profileCacheLock)
        {
            generation = Volatile.Read(ref _profileCacheGeneration);
            var cached = _cachedSettings;
            if (cached != null && DateTime.UtcNow - _settingsCacheTime < _settingsCacheDuration)
            {
                return cached;
            }
        }

        return null;
    }

    public async Task<CurrencySetting?> GetSettingsAsync()
    {
        // Fast path (no gate when the cache is warm).
        if (TryGetCachedSettings(out _) is { } warmed)
        {
            return warmed;
        }

        // Single-flight load (issue #424): exactly one caller performs
        // the SQLite read (and any default-create save) per miss epoch;
        // concurrent callers wait here, then double-check the cache
        // inside the gate and serve the fill without touching SQLite.
        await _settingsLoadGate.WaitAsync();
        try
        {
            while (true)
            {
                // Double-check inside the gate, capturing the generation
                // fresh: a waiter queued across a profile switch probes
                // the NEW profile's (empty) cache instead of serving or
                // discarding against the stale generation captured
                // before the wait.
                if (TryGetCachedSettings(out var generation) is { } cachedHit)
                {
                    return cachedHit;
                }

                var fetched = await _dataService.GetCurrencySettingsAsync();

                // Issue #395: a profile switch landed while this read was in
                // flight; its row belongs to the previous profile. Discard
                // and re-read against the new profile instead of caching it.
                if (Volatile.Read(ref _profileCacheGeneration) != generation)
                    continue;

                // If no settings exist, create defaults — under the gate,
                // so the default-create save also happens exactly once.
                if (fetched == null)
                {
                    fetched = new CurrencySetting
                    {
                        CurrencyName = "Points",
                        CurrencySymbol = "⭐"
                    };
                    await _dataService.SaveCurrencySettingsAsync(fetched);
                }

                // Issue #413: re-check the generation and write atomically
                // under _profileCacheLock — a switch landing between the
                // checks above and this write must not leave the stale row
                // cached under the new profile.
                bool stale;
                lock (_profileCacheLock)
                {
                    stale = Volatile.Read(ref _profileCacheGeneration) != generation;
                    if (!stale)
                    {
                        _cachedSettings = fetched;
                        _settingsCacheTime = DateTime.UtcNow;
                    }
                }

                if (stale)
                    continue;

                return fetched;
            }
        }
        finally
        {
            _settingsLoadGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task SaveSettingsAsync(CurrencySetting settings)
    {
        if (settings == null) throw new ArgumentNullException(nameof(settings));

        // Bank withdrawal-penalty percent validation (issue #196): an
        // out-of-range or non-finite value must never be persisted to reach
        // the withdrawal arithmetic (a negative penalty mints points).
        // Finite values clamp to [0, 100]; non-finite fall back to the 0
        // default. The read seam in CurrencyBankService.GetBankSettingsAsync
        // applies the same sanitization to any legacy stored value. The
        // caller's object is corrected in place so the UI shows what will
        // actually be used; the BankWithdrawalPenalty setter raises
        // PropertyChanged on the change (issue #213), refreshing the
        // bound settings UI instead of leaving the stale out-of-range value.
        var sanitizedPenalty = CurrencyBankService.SanitizeWithdrawalPenaltyPercent(settings.BankWithdrawalPenalty);
        if (sanitizedPenalty != settings.BankWithdrawalPenalty)
        {
            _logger.LogWarning(
                "BankWithdrawalPenalty {Configured} is outside the valid percent range — saving {Sanitized} instead (finite values clamp to [0, 100], non-finite fall back to 0)",
                settings.BankWithdrawalPenalty, sanitizedPenalty);
            settings.BankWithdrawalPenalty = sanitizedPenalty;
        }

        var generation = Volatile.Read(ref _profileCacheGeneration);
        await _dataService.SaveCurrencySettingsAsync(settings);

        // Refresh the cache so saved edits take effect immediately
        // (otherwise the 5-minute cache would keep serving the previous values).
        // Issue #395: if a profile switch landed during the save, this
        // object belongs to the previous profile — do not cache it under
        // the new one (the next read re-loads from the new profile).
        // Issue #413: check+write atomic under _profileCacheLock.
        lock (_profileCacheLock)
        {
            if (Volatile.Read(ref _profileCacheGeneration) == generation)
            {
                _cachedSettings = settings;
                _settingsCacheTime = DateTime.UtcNow;
            }
        }

        _logger.LogInformation("Saved currency settings (Name: {CurrencyName})", settings.CurrencyName);
    }

    /// <summary>
    /// Internal helper that guarantees non-null settings (creates defaults if needed).
    /// </summary>
    private async Task<CurrencySetting> GetSettingsRequiredAsync()
    {
        return await GetSettingsAsync() ?? new CurrencySetting { CurrencyName = "Points", CurrencySymbol = "⭐" };
    }

    // ===== Unified balances =====
    // When a viewer has linked accounts, all earning and spending is routed to
    // ONE canonical account row so the balance is a single shared total that
    // works from any linked platform. Gated by the Linking.UnifiedBalances
    // config key (default on). Resolutions are cached briefly per account.
    private sealed record UnifiedTarget(string Username, string Platform);

    private static readonly TimeSpan UnifiedCacheTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan UnifiedConfigCacheTtl = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, (UnifiedTarget? Target, DateTime At)> _unifiedCache = new();
    private DateTime _unifiedConfigCheckedAtUtc = DateTime.MinValue;
    private bool _unifiedConfigEnabled = true;

    // Opportunistic prune for _unifiedCache: entries past the TTL are never
    // served (they are re-resolved on next access) but were never removed, so
    // the per-viewer map would grow for the process lifetime on a 24/7
    // stream. At most one sweep per minute; the O(n) scan over small tuples
    // is negligible next to the DB round-trip it accompanies.
    private static readonly long UnifiedCacheSweepIntervalTicks = TimeSpan.FromMinutes(1).Ticks;
    private static long _nextUnifiedCacheSweepTicksUtc;

    // Unified-config cache probe under the lock (issues #413/#424):
    // generation capture and the cached-value reads are atomic w.r.t.
    // the bump+clear. Returns true on a fresh hit (value in
    // <paramref name="enabled"/>), else false (generation still captured).
    private bool TryGetUnifiedConfigCached(out long generation, out bool enabled)
    {
        lock (_profileCacheLock)
        {
            generation = Volatile.Read(ref _profileCacheGeneration);
            enabled = _unifiedConfigEnabled;
            return DateTime.UtcNow - _unifiedConfigCheckedAtUtc < UnifiedConfigCacheTtl;
        }
    }

    private async Task<bool> IsUnifiedBalancesEnabledAsync()
    {
        // Fast path (no gate when the config cache is warm).
        if (TryGetUnifiedConfigCached(out _, out var warmed))
        {
            return warmed;
        }

        // Single-flight load (issue #424), same shape as the settings
        // load: one SQLite config read per miss epoch; waiters
        // double-check inside the gate with a fresh generation.
        await _unifiedConfigLoadGate.WaitAsync();
        try
        {
            while (true)
            {
                if (TryGetUnifiedConfigCached(out var generation, out var hitValue))
                {
                    return hitValue;
                }

                var raw = await _dataService.GetConfigValueAsync("Linking.UnifiedBalances");
                var enabled = raw == null || !bool.TryParse(raw, out var parsed) || parsed;

                // Issue #395 + #413: discard a pre-switch answer, and make the
                // generation check+write atomic under _profileCacheLock.
                bool stale;
                lock (_profileCacheLock)
                {
                    stale = Volatile.Read(ref _profileCacheGeneration) != generation;
                    if (!stale)
                    {
                        _unifiedConfigEnabled = enabled;
                        _unifiedConfigCheckedAtUtc = DateTime.UtcNow;
                    }
                }

                if (stale)
                    continue;

                return enabled;
            }
        }
        finally
        {
            _unifiedConfigLoadGate.Release();
        }
    }

    /// <summary>
    /// Returns the canonical (username, platform) this account's balance lives
    /// on when unified balances are on and the account belongs to a linked
    /// viewer with 2+ accounts; otherwise null (operate as-is).
    /// </summary>
    private async Task<UnifiedTarget?> ResolveUnifiedTargetAsync(string username, string platform)
    {
        // Issue #395: stamp the resolution at entry; the cache write at
        // the end is skipped when a profile switch bumped the generation
        // mid-resolution (the raced result is still returned once — the
        // overlap itself, not cache staleness).
        var generation = Volatile.Read(ref _profileCacheGeneration);

        if (!await IsUnifiedBalancesEnabledAsync())
        {
            return null;
        }

        var cacheKey = username + ":" + platform;
        if (_unifiedCache.TryGetValue(cacheKey, out var cached)
            && DateTime.UtcNow - cached.At < UnifiedCacheTtl)
        {
            return cached.Target.Username == username && cached.Target.Platform == platform ? null : cached.Target;
        }

        PruneExpiredUnifiedCacheEntries();

        UnifiedTarget? result = null;
        try
        {
            var viewerId = await _dataService.GetViewerIdAsync(username, platform);
            if (viewerId != null)
            {
                var accounts = (await _dataService.GetLinkedAccountsByViewerIdAsync(viewerId)).ToList();
                if (accounts.Count >= 2)
                {
                    // Canonical account: prefer Discord (DMs reach the viewer
                    // there), otherwise the earliest-linked account.
                    var canonical = accounts.FirstOrDefault(a => a.Platform.Equals("Discord", StringComparison.OrdinalIgnoreCase))
                                    ?? accounts.OrderBy(a => a.CreatedAt).First();
                    if (!canonical.Username.Equals(username, StringComparison.OrdinalIgnoreCase)
                        || !canonical.Platform.Equals(platform, StringComparison.OrdinalIgnoreCase))
                    {
                        result = new UnifiedTarget(canonical.Username, canonical.Platform);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unified balance resolution failed for {Username}/{Platform}", username, platform);
        }

        // Issue #413: check+write atomic under _profileCacheLock — the
        // invalidation Clear() runs under the same lock.
        lock (_profileCacheLock)
        {
            if (Volatile.Read(ref _profileCacheGeneration) == generation)
            {
                _unifiedCache[cacheKey] = (new UnifiedTarget(result?.Username ?? username, result?.Platform ?? platform), DateTime.UtcNow);
            }
        }
        return result;
    }

    /// <summary>
    /// Drops unified-target cache entries past <see cref="UnifiedCacheTtl"/>.
    /// Rate-limited to one sweep per minute via an Interlocked claim; best-effort
    /// and lock-free. Runs only on cache misses, which already pay a DB round-trip.
    /// </summary>
    private void PruneExpiredUnifiedCacheEntries()
    {
        var now = DateTime.UtcNow.Ticks;
        var next = Interlocked.Read(ref _nextUnifiedCacheSweepTicksUtc);
        if (now < next)
        {
            return;
        }

        if (Interlocked.CompareExchange(
                ref _nextUnifiedCacheSweepTicksUtc, now + UnifiedCacheSweepIntervalTicks, next) != next)
        {
            return;
        }

        foreach (var pair in _unifiedCache)
        {
            if (DateTime.UtcNow - pair.Value.At >= UnifiedCacheTtl)
            {
                _unifiedCache.TryRemove(pair.Key, out _);
            }
        }
    }

    /// <summary>Row read that follows unified-balance redirection.</summary>
    private async Task<UserCurrency?> GetUserCurrencyRowResolvedAsync(string username, string platform)
    {
        var target = await ResolveUnifiedTargetAsync(username, platform);
        return await _dataService.GetUserCurrencyAsync(target?.Username ?? username, target?.Platform ?? platform);
    }

    /// <summary>
    /// Merges every linked account's balance into the canonical account and
    /// zeroes the others, so the viewer has a single spendable total.
    /// </summary>
    public async Task ConsolidateViewerBalancesAsync(string viewerId)
    {
        if (!await IsUnifiedBalancesEnabledAsync())
        {
            return;
        }

        var accounts = (await _dataService.GetLinkedAccountsByViewerIdAsync(viewerId)).ToList();
        if (accounts.Count < 2)
        {
            return;
        }

        var canonical = accounts.FirstOrDefault(a => a.Platform.Equals("Discord", StringComparison.OrdinalIgnoreCase))
                        ?? accounts.OrderBy(a => a.CreatedAt).First();
        var canonicalRow = await _dataService.GetUserCurrencyAsync(canonical.Username, canonical.Platform);

        foreach (var account in accounts)
        {
            if (account.Username.Equals(canonical.Username, StringComparison.OrdinalIgnoreCase)
                && account.Platform.Equals(canonical.Platform, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var row = await _dataService.GetUserCurrencyAsync(account.Username, account.Platform);
            if (row == null)
            {
                continue;
            }

            canonicalRow ??= new UserCurrency
            {
                Username = canonical.Username,
                Platform = canonical.Platform,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            };

            canonicalRow.Balance += row.Balance;
            canonicalRow.TotalEarned += row.TotalEarned;
            canonicalRow.TotalSpent += row.TotalSpent;

            row.Balance = 0;
            row.TotalEarned = 0;
            row.TotalSpent = 0;
            row.UpdatedAt = DateTime.UtcNow;
            await _dataService.SaveUserCurrencyAsync(row);
        }

        if (canonicalRow != null)
        {
            canonicalRow.UpdatedAt = DateTime.UtcNow;
            await _dataService.SaveUserCurrencyAsync(canonicalRow);
            _logger.LogInformation("Unified balances for viewer {ViewerId}: total {Balance} on {Username}/{Platform}",
                viewerId, canonicalRow.Balance, canonical.Username, canonical.Platform);
        }

        // W2T5: the per-platform PlatformEarnings ledger is keyed by
        // (ViewerId, Platform) and is NOT stored in UserCurrency, so merging and
        // zeroing UserCurrency rows above never touches it — per-platform
        // earned/spent history survives consolidation unchanged. Nothing to
        // aggregate here; only the unified-target cache needs invalidating in
        // case the canonical row moved.
        lock (_profileCacheLock)
        {
            _unifiedCache.Clear();
        }
    }

    public async Task<int> GetBalanceAsync(string username, string platform)
    {
        var target = await ResolveUnifiedTargetAsync(username, platform);
        username = target?.Username ?? username;
        platform = target?.Platform ?? platform;
        var userCurrency = await GetUserCurrencyRowResolvedAsync(username, platform);
        return userCurrency?.Balance ?? 0;
    }

    public async Task<IEnumerable<UserCurrency>> GetAllBalancesAsync(string username)
    {
        return await _dataService.GetUserCurrenciesAsync(username);
    }

    // ===== Per-account mutation gates =====
    // Balance updates are read-modify-write on the whole UserCurrency row
    // (SaveUserCurrencyAsync persists Balance, TotalEarned and TotalSpent
    // together), and callers genuinely overlap: the EventBus runs up to 4
    // handlers concurrently, so chat-activity awards, watch-time ticks,
    // commands, redemptions and bank operations can hit the same viewer at
    // the same instant. These gates serialize every mutation for one
    // canonical (post-unification) account; different viewers proceed in
    // parallel. Keyed on the lower-cased "username:platform" identity.
    //
    // Bounded eviction (issue #130): a channel with millions of viewers would
    // otherwise grow _accountGates forever (one semaphore per viewer ever
    // seen, and the map is static). Each entry is a holder whose RefCount
    // pins it while any caller has issued it and not yet finished (the whole
    // GetAccountGate -> WaitAsync -> work -> ReleaseAccountGate span, not
    // just while the semaphore is held). The sweep may only evict a holder
    // by CAS-claiming RefCount 0 -> -1; a concurrent pin either wins first
    // (RefCount >= 1, claim fails) or observes the claim (increment returns
    // <= 0) and retries on a fresh holder — so a just-issued gate can never
    // be orphaned between GetOrAdd and WaitAsync and split one account
    // across two semaphores (the old CurrentCount == 1 check allowed exactly
    // that, double-spending check-then-act paths at the 10k cap).
    private sealed class AccountGateHolder
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        /// <summary>0 = mapped and unpinned (evictable), &gt; 0 = pinned by that
        /// many callers between issue and release, -1 = claimed by the evictor.</summary>
        public int RefCount;
    }

    private static readonly ConcurrentDictionary<string, AccountGateHolder> _accountGates = new();
    private const int AccountGateEvictionThreshold = 10_000;
    private static readonly long GateSweepIntervalTicks = TimeSpan.FromMinutes(1).Ticks;
    private static long _nextGateSweepTicksUtc;

    /// <summary>
    /// Issues the account's gate holder and pins it (RefCount++) so the
    /// eviction sweep can never remove it out from under this caller. Every
    /// pin must be balanced by <see cref="ReleaseAccountGate"/> — normally via
    /// <see cref="AcquireAccountGateAsync"/>, which waits on the semaphore too.
    /// </summary>
    private static AccountGateHolder GetAccountGate(string username, string platform)
    {
        var key = $"{username.ToLowerInvariant()}:{platform.ToLowerInvariant()}";
        while (true)
        {
            var holder = _accountGates.GetOrAdd(key, static _ => new AccountGateHolder());
            if (Interlocked.Increment(ref holder.RefCount) > 0)
            {
                EvictIdleAccountGatesIfNeeded();
                return holder;
            }

            // The evictor claimed this holder (-1) between GetOrAdd and the
            // pin: undo the increment and retry — the retry either joins the
            // fresh holder the evictor is about to leave room for, or spins
            // briefly (Thread.Yield) until the removal lands.
            Interlocked.Decrement(ref holder.RefCount);
            Thread.Yield();
        }
    }

    /// <summary>
    /// Waits on the account's pinned gate and returns the holder to pass to
    /// <see cref="ReleaseAccountGate"/>. On a wait failure the pin is dropped
    /// here so it never leaks.
    /// </summary>
    private static async Task<AccountGateHolder> AcquireAccountGateAsync(string username, string platform)
    {
        var holder = GetAccountGate(username, platform);
        try
        {
            await holder.Semaphore.WaitAsync();
            return holder;
        }
        catch
        {
            Interlocked.Decrement(ref holder.RefCount);
            throw;
        }
    }

    /// <summary>
    /// Releases the semaphore, then drops the pin so the holder becomes
    /// evictable once its last caller finishes. Semaphore first: while the
    /// pin is still held the sweep cannot claim the holder.
    /// </summary>
    private static void ReleaseAccountGate(AccountGateHolder holder)
    {
        holder.Semaphore.Release();
        Interlocked.Decrement(ref holder.RefCount);
    }

    /// <summary>
    /// Trims <see cref="_accountGates"/> when it grows past
    /// <see cref="AccountGateEvictionThreshold"/>: at most one sweep per
    /// minute (Interlocked claim on the next-sweep timestamp), removing only
    /// holders nobody has pinned — claimed atomically via CAS RefCount
    /// 0 -&gt; -1 so a just-issued or in-flight gate is never evicted
    /// (issue #130). Best-effort and allocation-free when idle.
    /// </summary>
    private static void EvictIdleAccountGatesIfNeeded()
    {
        if (_accountGates.Count <= AccountGateEvictionThreshold)
        {
            return;
        }

        var now = DateTime.UtcNow.Ticks;
        var next = Interlocked.Read(ref _nextGateSweepTicksUtc);
        if (now < next)
        {
            return;
        }

        // Claim the sweep slot; concurrent callers keep using their gates.
        if (Interlocked.CompareExchange(ref _nextGateSweepTicksUtc, now + GateSweepIntervalTicks, next) != next)
        {
            return;
        }

        foreach (var pair in _accountGates)
        {
            // Claim-then-remove: only the CAS winner (RefCount was 0) may
            // remove, and no new pin can land on a claimed holder (its
            // increment returns <= 0 and the caller retries instead). The
            // conditional KeyValuePair remove guards the same-key remap.
            if (Interlocked.CompareExchange(ref pair.Value.RefCount, -1, 0) == 0)
            {
                ((System.Collections.Generic.ICollection<KeyValuePair<string, AccountGateHolder>>)_accountGates).Remove(pair);
            }
        }
    }

    /// <summary>
    /// Saturating add for the int balance/total columns: at the int ceiling a
    /// further award clamps to <see cref="int.MaxValue"/> instead of silently
    /// wrapping negative in unchecked arithmetic.
    /// </summary>
    private static int SaturatingAdd(int current, int delta)
    {
        var sum = (long)current + delta;
        return sum > int.MaxValue ? int.MaxValue : (int)sum;
    }

    public async Task<bool> AddCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Earn")
    {
        if (amount <= 0)
        {
            _logger.LogWarning("Attempted to add non-positive amount: {Amount}", amount);
            return false;
        }

        // W2T5: capture where this award actually happened BEFORE unified-balance
        // redirection moves the balance write to the canonical account — the
        // per-platform ledger must record the caller's platform.
        var earnedOnPlatform = platform;
        var earnedByUsername = username;

        var unified = await ResolveUnifiedTargetAsync(username, platform);
        if (unified != null)
        {
            (username, platform) = (unified.Username, unified.Platform);
        }

        var gate = await AcquireAccountGateAsync(username, platform);
        try
        {
            return await AddCurrencyUngatedAsync(username, platform, amount, reason, transactionType,
                earnedOnPlatform, earnedByUsername);
        }
        finally
        {
            ReleaseAccountGate(gate);
        }
    }

    /// <summary>
    /// Balance add WITHOUT acquiring the per-account gate — the caller must
    /// already hold it (SemaphoreSlim is not reentrant, so the public
    /// <see cref="AddCurrencyAsync"/> delegates here while holding the gate,
    /// and so do the award paths that must keep check + award + cooldown
    /// atomic). Expects an already-unified (canonical) identity.
    /// </summary>
    private async Task<bool> AddCurrencyUngatedAsync(string username, string platform, int amount,
        string reason, string transactionType, string earnedOnPlatform, string earnedByUsername)
    {
        try
        {
            var userCurrency = await GetUserCurrencyRowResolvedAsync(username, platform);

            if (userCurrency == null)
            {
                userCurrency = new UserCurrency
                {
                    Username = username,
                    Platform = platform,
                    Balance = 0
                };
            }

            var balanceBefore = userCurrency.Balance;
            userCurrency.Balance = SaturatingAdd(userCurrency.Balance, amount);
            userCurrency.TotalEarned = SaturatingAdd(userCurrency.TotalEarned, amount);

            await _dataService.SaveUserCurrencyAsync(userCurrency);

            // Log transaction. Isolated (see RecordCurrencyTransactionAsync):
            // the balance above has already persisted, so an audit-row failure
            // must never be reported to the caller as a failed add.
            var transaction = new CurrencyTransaction
            {
                Username = username,
                Platform = platform,
                Amount = amount,
                TransactionType = transactionType,
                Reason = reason,
                BalanceBefore = balanceBefore,
                BalanceAfter = userCurrency.Balance,
                Timestamp = DateTime.UtcNow
            };
            await RecordCurrencyTransactionAsync(transaction);

            // W2T5: append the per-platform ledger delta under the canonical
            // (pool-owner) viewer identity, tagged with the ORIGINAL earn
            // platform so per-platform history survives unified-balance row
            // zeroing. Never throws (see RecordPlatformLedgerDeltaAsync).
            await RecordPlatformLedgerDeltaAsync(username, platform, earnedOnPlatform,
                earned: amount, spent: 0, originalUsername: earnedByUsername);

            _logger.LogInformation("Added {Amount} currency to {Username} ({Platform}): {Reason}",
                amount, username, platform, reason);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to add currency to {Username} ({Platform})", username, platform);
            return false;
        }
    }

    public async Task<bool> RemoveCurrencyAsync(string username, string platform, int amount, string reason, string transactionType = "Spend")
    {
        if (amount <= 0)
        {
            _logger.LogWarning("Attempted to remove non-positive amount: {Amount}", amount);
            return false;
        }

        // W2T5: capture where this spend actually happened BEFORE unified-balance
        // redirection moves the balance write to the canonical account — the
        // per-platform ledger must record the caller's platform.
        var spentOnPlatform = platform;
        var spentByUsername = username;

        var unified = await ResolveUnifiedTargetAsync(username, platform);
        if (unified != null)
        {
            (username, platform) = (unified.Username, unified.Platform);
        }

        var gate = await AcquireAccountGateAsync(username, platform);
        try
        {
            return await RemoveCurrencyUngatedAsync(username, platform, amount, reason, transactionType,
                spentOnPlatform, spentByUsername);
        }
        finally
        {
            ReleaseAccountGate(gate);
        }
    }

    /// <summary>
    /// Balance remove WITHOUT acquiring the per-account gate — the caller must
    /// already hold it. The sufficient-balance check and the write run together
    /// under the gate, so two concurrent spends cannot both pass the check and
    /// double-spend the same balance. Expects an already-unified identity.
    /// </summary>
    private async Task<bool> RemoveCurrencyUngatedAsync(string username, string platform, int amount,
        string reason, string transactionType, string spentOnPlatform, string spentByUsername)
    {
        try
        {
            var userCurrency = await GetUserCurrencyRowResolvedAsync(username, platform);

            if (userCurrency == null || userCurrency.Balance < amount)
            {
                _logger.LogWarning("Insufficient balance for {Username} ({Platform}): has {Balance}, needs {Amount}",
                    username, platform, userCurrency?.Balance ?? 0, amount);
                return false;
            }

            var balanceBefore = userCurrency.Balance;
            userCurrency.Balance -= amount;
            userCurrency.TotalSpent = SaturatingAdd(userCurrency.TotalSpent, amount);

            await _dataService.SaveUserCurrencyAsync(userCurrency);

            // Log transaction. Isolated (see RecordCurrencyTransactionAsync):
            // the balance above has already persisted, so an audit-row failure
            // must never be reported to the caller as a failed remove.
            var transaction = new CurrencyTransaction
            {
                Username = username,
                Platform = platform,
                Amount = -amount, // Negative for spending
                TransactionType = transactionType,
                Reason = reason,
                BalanceBefore = balanceBefore,
                BalanceAfter = userCurrency.Balance,
                Timestamp = DateTime.UtcNow
            };
            await RecordCurrencyTransactionAsync(transaction);

            // W2T5: append the per-platform ledger delta under the canonical
            // (pool-owner) viewer identity, tagged with the ORIGINAL spend
            // platform so per-platform history survives unified-balance row
            // zeroing. Never throws (see RecordPlatformLedgerDeltaAsync).
            await RecordPlatformLedgerDeltaAsync(username, platform, spentOnPlatform,
                earned: 0, spent: amount, originalUsername: spentByUsername);

            _logger.LogInformation("Removed {Amount} currency from {Username} ({Platform}): {Reason}",
                amount, username, platform, reason);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove currency from {Username} ({Platform})", username, platform);
            return false;
        }
    }

    /// <summary>
    /// Appends the CurrencyTransaction audit row for a balance change that has
    /// ALREADY been saved. Never throws: a transaction-log failure must never
    /// change the result reported to the caller, because the balance moved —
    /// a false report makes TransferCurrencyAsync mint points (credit leg) or
    /// destroy them (debit leg). Mirrors <see cref="RecordPlatformLedgerDeltaAsync"/>,
    /// which runs after the same balance save with the same isolation. The lost
    /// audit row is logged at warning so the gap stays discoverable.
    /// </summary>
    private async Task RecordCurrencyTransactionAsync(CurrencyTransaction transaction)
    {
        try
        {
            await _dataService.SaveCurrencyTransactionAsync(transaction);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Currency transaction log failed for {Username} ({Platform}) amount {Amount} ({TransactionType}) — the balance was already saved",
                transaction.Username, transaction.Platform, transaction.Amount, transaction.TransactionType);
        }
    }

    // ===== Per-platform earnings ledger (W2T5) =====
    // Unified balances route all earn/spend to ONE canonical UserCurrency row
    // and zero the others, which would silently destroy per-platform history.
    // The PlatformEarnings ledger (keyed by (ViewerId, Platform), owned by the
    // data layer) records earned/spent per platform alongside the unified pool.

    /// <summary>
    /// Appends a per-platform ledger delta for the viewer who owns the canonical
    /// (post-redirect) balance row. The delta is tagged with the ORIGINAL
    /// platform (captured before redirection) so the ledger shows where the
    /// points were actually earned or spent. Unlinked viewers have no viewerId
    /// and therefore no ledger — their single UserCurrency row is the record.
    /// Never throws: this runs AFTER the balance save succeeded, and a ledger
    /// failure must never break earning or spending.
    /// </summary>
    private async Task RecordPlatformLedgerDeltaAsync(string canonicalUsername, string canonicalPlatform,
        string originalPlatform, long earned, long spent, string originalUsername)
    {
        try
        {
            var viewerId = await _dataService.GetViewerIdAsync(canonicalUsername, canonicalPlatform);
            if (viewerId == null)
            {
                _logger.LogDebug(
                    "No viewer id for {Username}/{Platform} — skipping platform earnings ledger",
                    canonicalUsername, canonicalPlatform);
                return;
            }

            await _dataService.AddPlatformEarningsAsync(viewerId, originalPlatform, earned, spent);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Platform earnings ledger update failed for {OriginalUsername} on {Platform} (earned: {Earned}, spent: {Spent}) — the balance was already saved",
                originalUsername, originalPlatform, earned, spent);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(string Platform, long Earned, long Spent)>> GetPerPlatformEarningsAsync(string viewerId)
    {
        if (string.IsNullOrEmpty(viewerId))
        {
            return Array.Empty<(string Platform, long Earned, long Spent)>();
        }

        var rows = await _dataService.GetPlatformEarningsAsync(viewerId);
        return rows
            .Select(r => (r.Platform, r.Earned, r.Spent))
            .OrderBy(t => t.Platform, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// W2T5 pure ledger math (unit-tested in PlatformEarningsTests): applies an
    /// (earned, spent) delta to the running per-platform counters. Counters are
    /// monotonic per component — negative deltas are ignored, never subtracted —
    /// and accumulate as long so lifetime totals can exceed int range.
    /// DapperDataService.AddPlatformEarningsAsync performs this exact
    /// read-add-write atomically in SQL; this helper is the shared, testable
    /// specification of that math. Public (like IsDiscordChannelAllowed)
    /// because VyralBot.Core does not grant InternalsVisibleTo to the tests.
    /// </summary>
    public static class PlatformLedgerMath
    {
        public static void Apply(long earnedDelta, long spentDelta, ref long currentEarned, ref long currentSpent)
        {
            if (earnedDelta > 0)
            {
                currentEarned += earnedDelta;
            }

            if (spentDelta > 0)
            {
                currentSpent += spentDelta;
            }
        }
    }

    public async Task<bool> TransferCurrencyAsync(string fromUsername, string fromPlatform, string toUsername, string toPlatform, int amount)
    {
        if (amount <= 0)
        {
            _logger.LogWarning("Attempted to transfer non-positive amount: {Amount}", amount);
            return false;
        }

        // Remove from sender
        var removed = await RemoveCurrencyAsync(fromUsername, fromPlatform, amount,
            $"Transfer to {toUsername}", "Transfer");

        if (!removed)
        {
            return false;
        }

        // Add to receiver
        var added = await AddCurrencyAsync(toUsername, toPlatform, amount,
            $"Transfer from {fromUsername}", "Transfer");

        if (!added)
        {
            // Rollback - add back to sender. A failed rollback means the
            // sender debit landed with no credit anywhere (issue #477) —
            // CRITICAL-log it for manual adjustment, mirroring the bank
            // deposit-refund compensation shape (#196), so the loss is
            // distinguishable from a clean "nothing moved" failure.
            var rolledBack = await AddCurrencyAsync(fromUsername, fromPlatform, amount,
                "Transfer rollback", "Admin");
            if (!rolledBack)
            {
                _logger.LogCritical(
                    "CRITICAL: transfer rollback of {Amount} to {FromUser} ({FromPlatform}) did not land after the credit to {ToUser} ({ToPlatform}) failed — the sender debit landed without a receiver credit, manual adjustment may be needed",
                    amount, fromUsername, fromPlatform, toUsername, toPlatform);
            }
            return false;
        }

        _logger.LogInformation("Transferred {Amount} currency from {FromUser} to {ToUser}",
            amount, fromUsername, toUsername);

        return true;
    }

    public async Task<IEnumerable<UserCurrency>> GetLeaderboardAsync(int limit = 10, string? platform = null)
    {
        return await _dataService.GetCurrencyLeaderboardAsync(limit, platform);
    }

    public async Task<IEnumerable<CurrencyTransaction>> GetTransactionHistoryAsync(string username, string? platform = null, int limit = 50)
    {
        return await _dataService.GetCurrencyTransactionsAsync(username, platform, limit);
    }

    public async Task AwardChatActivityAsync(string username, string platform, string? channelId = null)
    {
        // Issue #395: stamp writes below are skipped if a profile switch
        // invalidates mid-award (previous-profile stamps must not
        // suppress the new profile's cooldowns).
        var generation = Volatile.Read(ref _profileCacheGeneration);

        // W1T4: Discord chat activity points are paid ONLY in channels the
        // streamer assigned (per-bot AssignedChannelIds). Callers without
        // channel info (channelId == null) keep working (back-compat) and are
        // logged at Debug.
        if (platform != null && platform.Equals("Discord", StringComparison.OrdinalIgnoreCase))
        {
            if (channelId == null)
            {
                _logger.LogDebug(
                    "Discord chat activity for {Username}: no channel id supplied by caller — awarding (legacy path)",
                    username);
            }
            else if (!await IsDiscordChannelAssignedAsync(channelId))
            {
                _logger.LogDebug(
                    "Discord chat activity for {Username}: channel {ChannelId} is not in the streamer's assigned channels — skipping points",
                    username, channelId);
                return;
            }
        }

        var settings = await GetSettingsRequiredAsync();

        if (!settings.ChatActivityEnabled)
        {
            return;
        }

        // Hold the account gate across cooldown check -> award -> cooldown
        // timestamp so two chat messages processed concurrently (the EventBus
        // runs up to 4 handlers in parallel) cannot both pass the cooldown
        // check before either stamps it — the classic double-award window.
        var chatTarget = await ResolveUnifiedTargetAsync(username, platform);
        var chatCanonicalUser = chatTarget?.Username ?? username;
        var chatCanonicalPlatform = chatTarget?.Platform ?? platform;

        var chatGate = await AcquireAccountGateAsync(chatCanonicalUser, chatCanonicalPlatform);
        try
        {
            var chatStampKey = HotPathStampKey(chatCanonicalUser, chatCanonicalPlatform);
            var chatNow = _utcNow();

            // In-memory cooldown first (issue #91): a viewer awarded moments
            // ago is answered from the stamp with no SELECT at all. The gate
            // above still serializes check -> award -> stamp, so concurrent
            // messages cannot both spend the same stamp.
            if (_chatActivityStamps.TryGetValue(chatStampKey, out var chatStamp)
                && chatNow - chatStamp < TimeSpan.FromSeconds(settings.ChatActivityCooldown))
            {
                return; // Still on cooldown (in-memory stamp, no DB read)
            }

            var userCurrency = await _dataService.GetUserCurrencyAsync(chatCanonicalUser, chatCanonicalPlatform);

            // Check cooldown
            if (userCurrency?.LastChatActivityUpdate != null)
            {
                var timeSinceLastUpdate = chatNow - userCurrency.LastChatActivityUpdate.Value;
                if (timeSinceLastUpdate.TotalSeconds < settings.ChatActivityCooldown)
                {
                    // Seed the in-memory stamp from the persisted value so the
                    // rest of this cooldown window needs no further SELECTs.
                    // Issue #413: check+write atomic under _profileCacheLock.
                    lock (_profileCacheLock)
                    {
                        if (Volatile.Read(ref _profileCacheGeneration) == generation)
                        {
                            _chatActivityStamps[chatStampKey] = userCurrency.LastChatActivityUpdate.Value;
                            PruneHotPathStamps(_chatActivityStamps, chatNow,
                                TimeSpan.FromSeconds(Math.Max(settings.ChatActivityCooldown, 60)));
                        }
                    }
                    return; // Still on cooldown
                }
            }

            // Award currency (platform x boost x tier multipliers applied; floored
            // to int). Ungated add: this method already holds the account gate.
            var awardAmount = await ApplyEarnMultipliersAsync(settings.ChatActivityAmount, username, platform);

            // Issue #140: a FAILED payout must stay retryable. The add reports
            // failure by false (it never throws), so capture it — stamping the
            // cooldown for a payout that never landed would swallow the retry:
            // the next message would hit the in-memory cooldown above and the
            // award would be lost until the window lapsed. (For a brand-new
            // viewer the missing row accidentally left things retryable; for
            // an existing viewer the row is there, so the stamp was written.)
            var payoutLanded = awardAmount <= 0;
            if (awardAmount > 0)
            {
                payoutLanded = await AddCurrencyUngatedAsync(chatCanonicalUser, chatCanonicalPlatform, awardAmount,
                    "Chat activity", "Earn", platform, username);
            }

            if (!payoutLanded)
            {
                return; // Nothing credited, nothing stamped — next message retries.
            }

            // Update cooldown timestamp. Re-fetch first: a brand-new viewer's record was
            // null above and is only created inside the add — without the re-fetch
            // LastChatActivityUpdate would stay null and the next message would double-pay.
            var awardedAt = _utcNow();
            try
            {
                var currencyForCooldown = await _dataService.GetUserCurrencyAsync(chatCanonicalUser, chatCanonicalPlatform);
                if (currencyForCooldown != null)
                {
                    currencyForCooldown.LastChatActivityUpdate = awardedAt;
                    await _dataService.SaveUserCurrencyAsync(currencyForCooldown);
                }
            }
            catch (Exception ex)
            {
                // The balance above has already been awarded: a failed
                // persisted-stamp write must not escape (the caller would log
                // a failed award for a payout that landed) and must not leave
                // the viewer unstamped, or the next message re-reads the old
                // persisted timestamp and double-pays. The in-memory stamp
                // below still records the award for this process; the
                // persisted value lags until the next successful award.
                _logger.LogError(ex,
                    "Chat activity cooldown stamp could not be persisted for {Username} ({Platform}) — the award landed, stamping in memory only",
                    chatCanonicalUser, chatCanonicalPlatform);
            }

            // Mirror the award in memory whether or not the persisted stamp
            // landed: the payout succeeded, so repeats inside the cooldown
            // must be answered here, never paid twice.
            // Issue #413: check+write atomic under _profileCacheLock.
            lock (_profileCacheLock)
            {
                if (Volatile.Read(ref _profileCacheGeneration) == generation)
                {
                    _chatActivityStamps[chatStampKey] = awardedAt;
                    PruneHotPathStamps(_chatActivityStamps, awardedAt,
                        TimeSpan.FromSeconds(Math.Max(settings.ChatActivityCooldown, 60)));
                }
            }
        }
        finally
        {
            ReleaseAccountGate(chatGate);
        }
    }

    public async Task AwardWatchTimeAsync(string username, string platform)
    {
        // W1T4 gating: Discord viewers never earn watch-time points, and stream
        // platforms earn only while that platform is live. When no live
        // registry is wired the live check is skipped (back-compat).
        var isLive = _streamLiveRegistry is null
            ? (bool?)null
            : _streamLiveRegistry.IsLive(platform);
        if (!WatchtimeService.ShouldAccrueWatchtime(platform, isLive))
        {
            return;
        }

        var settings = await GetSettingsRequiredAsync();

        if (!settings.WatchTimeEnabled)
        {
            return;
        }

        // Hold the account gate across interval check -> award -> timestamp so
        // a concurrent earning path (chat activity, commands) cannot interleave
        // with the read-modify-write below and lose an update.
        var watchTarget = await ResolveUnifiedTargetAsync(username, platform);
        var watchCanonicalUser = watchTarget?.Username ?? username;
        var watchCanonicalPlatform = watchTarget?.Platform ?? platform;

        var watchGate = await AcquireAccountGateAsync(watchCanonicalUser, watchCanonicalPlatform);
        try
        {
            var userCurrency = await _dataService.GetUserCurrencyAsync(watchCanonicalUser, watchCanonicalPlatform);

            // Check interval
            if (userCurrency?.LastWatchTimeUpdate != null)
            {
                var timeSinceLastUpdate = DateTime.UtcNow - userCurrency.LastWatchTimeUpdate.Value;
                if (timeSinceLastUpdate.TotalSeconds < settings.WatchTimeInterval)
                {
                    return; // Not enough time passed
                }
            }

            // Award currency (platform x boost x tier multipliers applied; floored
            // to int). Ungated add: this method already holds the account gate.
            var awardAmount = await ApplyEarnMultipliersAsync(settings.WatchTimeAmount, username, platform);
            if (awardAmount > 0)
            {
                await AddCurrencyUngatedAsync(watchCanonicalUser, watchCanonicalPlatform, awardAmount,
                    "Watch time", "Earn", platform, username);
            }

            // Update watch time timestamp. Re-fetch first: a brand-new viewer's record was
            // null above and is only created inside the add — without the re-fetch
            // LastWatchTimeUpdate would stay null and the next tick would double-pay.
            var currencyForCooldown = await _dataService.GetUserCurrencyAsync(watchCanonicalUser, watchCanonicalPlatform);
            if (currencyForCooldown != null)
            {
                currencyForCooldown.LastWatchTimeUpdate = DateTime.UtcNow;
                await _dataService.SaveUserCurrencyAsync(currencyForCooldown);
            }
        }
        finally
        {
            ReleaseAccountGate(watchGate);
        }
    }

    /// <summary>
    /// W1T4 gating decision (pure, unit-tested in WatchtimeGatingTests):
    /// whether <paramref name="channelId"/> appears in the streamer's assigned
    /// channel list. Membership is comma-split and case-insensitive with
    /// surrounding whitespace tolerated. A null/empty channel id or an
    /// empty/missing assigned list is NOT allowed (strict per the approved
    /// rules — callers that have no channel info must decide back-compat
    /// themselves before consulting this helper).
    /// </summary>
    public static bool IsDiscordChannelAllowed(string? channelId, string? assignedCsv)
    {
        if (string.IsNullOrWhiteSpace(channelId) || string.IsNullOrWhiteSpace(assignedCsv))
        {
            return false;
        }

        var assigned = assignedCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return assigned.Contains(channelId.Trim(), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Checks whether a Discord channel is assigned on ANY bot row (the chat
    /// event does not carry which bot received it, so the per-bot assignment
    /// lists are unioned). Data-layer failures fail OPEN (log + allow) so a
    /// transient read error never silently stops earning.
    /// </summary>
    private async Task<bool> IsDiscordChannelAssignedAsync(string channelId)
    {
        try
        {
            var bots = await _dataService.GetDiscordBotsAsync();
            foreach (var bot in bots)
            {
                var assignedCsv = await _dataService.GetAssignedChannelIdsAsync(bot.Id);
                if (IsDiscordChannelAllowed(channelId, assignedCsv))
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Failed to read DiscordBots.AssignedChannelIds — allowing Discord chat activity points for channel {ChannelId}",
                channelId);
            return true;
        }
    }

    public async Task AwardEventBonusAsync(string username, string platform, string eventType, int multiplier = 1)
    {
        var settings = await GetSettingsRequiredAsync();
        int amount = 0;
        string reason = $"{eventType} bonus";

        switch (eventType.ToLower())
        {
            case "follow":
                if (!settings.FollowBonusEnabled) return;
                amount = settings.FollowBonusAmount * multiplier;
                break;

            case "subscribe":
            case "sub":
                if (!settings.SubBonusEnabled) return;
                amount = settings.SubBonusAmount * multiplier;
                break;

            case "giftsub":
            case "giftsubs":
                if (!settings.GiftSubBonusEnabled) return;
                amount = settings.GiftSubBonusAmountPerSub * multiplier;
                reason = $"Gift sub bonus (x{multiplier})";
                break;

            case "raid":
                if (!settings.RaidBonusEnabled) return;
                amount = settings.RaidBonusAmountPerViewer * multiplier;
                reason = $"Raid bonus ({multiplier} viewers)";
                break;

            case "cheer":
            case "bits":
                if (!settings.CheerBonusEnabled) return;
                amount = settings.CheerBonusAmountPerBit * multiplier;
                reason = $"Cheer bonus ({multiplier} bits)";
                break;

            case "host":
            case "shoutout":
                if (!settings.HostBonusEnabled) return;
                amount = settings.HostBonusAmount * multiplier;
                reason = $"Host/shoutout bonus";
                break;

            default:
                _logger.LogWarning("Unknown event type for currency bonus: {EventType}", eventType);
                return;
        }

        if (amount > 0)
        {
            // Apply the full earn-multiplier stack (platform, active boost, loyalty tier,
            // and role where it is known). On subscribe events the user is by definition
            // a subscriber, so the sub role multiplier applies there; other events carry
            // no role information in this build.
            var isSubscribeEvent = eventType.Equals("subscribe", StringComparison.OrdinalIgnoreCase) ||
                                   eventType.Equals("sub", StringComparison.OrdinalIgnoreCase);

            amount = await ApplyEarnMultipliersAsync(amount, username, platform, isSubscriber: isSubscribeEvent);

            if (amount > 0)
            {
                await AddCurrencyAsync(username, platform, amount, reason, "EventBonus");
            }
        }
    }

    public async Task<(bool Success, int Amount, int Streak, string Message)> ClaimDailyBonusAsync(string username, string platform)
    {
        var settings = await GetSettingsRequiredAsync();
        if (!settings.DailyBonusEnabled)
        {
            return (false, 0, 0, "Daily bonus is currently disabled.");
        }

        var dailyUnified = await ResolveUnifiedTargetAsync(username, platform);
        if (dailyUnified != null)
        {
            (username, platform) = (dailyUnified.Username, dailyUnified.Platform);
        }

        // Hold the account gate across the claimed-today check -> streak save ->
        // payout so two concurrent !daily commands cannot both pass the check
        // and double-claim (each bumping the streak twice).
        var dailyGate = await AcquireAccountGateAsync(username, platform);
        try
        {
            var streak = await _dataService.GetViewerStreakAsync(username, platform);
            if (streak == null)
            {
                streak = new ViewerStreak { Username = username, Platform = platform };
            }

            // Check if already claimed today
            if (streak.LastDailyClaimDate.HasValue &&
                streak.LastDailyClaimDate.Value.Date == DateTime.UtcNow.Date)
            {
                return (false, 0, streak.CurrentStreak, "You've already claimed your daily bonus today!");
            }

            // Captured before any mutation so a failed payout can revert the
            // claim fields exactly (see below).
            var previousCurrentStreak = streak.CurrentStreak;
            var previousLongestStreak = streak.LongestStreak;
            var previousLastDailyClaimDate = streak.LastDailyClaimDate;

            // Check streak continuity (must have claimed yesterday)
            if (streak.LastDailyClaimDate.HasValue &&
                (DateTime.UtcNow.Date - streak.LastDailyClaimDate.Value.Date).Days == 1)
            {
                streak.CurrentStreak++;
            }
            else if (!streak.LastDailyClaimDate.HasValue ||
                     (DateTime.UtcNow.Date - streak.LastDailyClaimDate.Value.Date).Days > 1)
            {
                streak.CurrentStreak = 1; // Reset streak
            }

            if (streak.CurrentStreak > streak.LongestStreak)
            {
                streak.LongestStreak = streak.CurrentStreak;
            }

            // Calculate bonus based on streak
            int bonus = settings.DailyBonusAmount;
            if (settings.StreakBonusEnabled)
            {
                if (streak.CurrentStreak >= 10)
                    bonus += settings.StreakBonusDay10;
                else if (streak.CurrentStreak >= 5)
                    bonus += settings.StreakBonusDay5;
                else
                    bonus += settings.StreakBonusDay1;
            }

            var currencyName = settings.CurrencyName;

            // Claim BEFORE paying (same pattern as redemption Reject): the
            // streak save is the claim — if it throws, nothing was paid and
            // the attempt stays retryable. Only then pay, checking the bool
            // (the add reports failure by false, never throws); on payout
            // failure revert the claim fields and re-save so today stays
            // retryable. A failed revert leaves the claim consumed with no
            // payout (CRITICAL-logged) — never a second payment. (Saving the
            // streak only AFTER a successful payout would instead mint a
            // second bonus on a same-day retry whenever that save failed.)
            streak.LastDailyClaimDate = DateTime.UtcNow;
            try
            {
                await _dataService.SaveViewerStreakAsync(streak);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Daily bonus claim save failed for {Username} ({Platform}) — nothing paid, retry is safe",
                    username, platform);
                return (false, 0, previousCurrentStreak,
                    "Daily bonus failed — please try again in a moment.");
            }

            // Ungated add: this method already holds the account gate.
            bool paid;
            try
            {
                paid = await AddCurrencyUngatedAsync(username, platform, bonus,
                    $"Daily bonus (streak: {streak.CurrentStreak})", "DailyBonus", platform, username);
            }
            catch (Exception ex)
            {
                _logger.LogCritical(ex, "CRITICAL: daily bonus payout of {Bonus} to {Username} ({Platform}) threw — reverting today's claim",
                    bonus, username, platform);
                paid = false;
            }

            if (!paid)
            {
                _logger.LogError("Daily bonus payout of {Bonus} to {Username} ({Platform}) failed — reverting today's claim",
                    bonus, username, platform);
                streak.CurrentStreak = previousCurrentStreak;
                streak.LongestStreak = previousLongestStreak;
                streak.LastDailyClaimDate = previousLastDailyClaimDate;
                try
                {
                    await _dataService.SaveViewerStreakAsync(streak);
                }
                catch (Exception revertEx)
                {
                    _logger.LogCritical(revertEx,
                        "CRITICAL: could not revert daily claim for {Username} ({Platform}) after its payout failed — claim consumed with no payout, manual adjustment may be needed",
                        username, platform);
                }
                return (false, 0, previousCurrentStreak,
                    "Daily bonus payout failed — please try again in a moment.");
            }

            var streakText = streak.CurrentStreak > 1 ? $" 🔥 {streak.CurrentStreak}-day streak!" : "";
            return (true, bonus, streak.CurrentStreak,
                $"@{username} claimed {bonus:N0} {currencyName}!{streakText}");
        }
        finally
        {
            ReleaseAccountGate(dailyGate);
        }
    }

    /// <summary>
    /// Canonical hot-path stamp key ("username:platform", lower-cased — the
    /// same shape <see cref="GetAccountGate"/> uses), so linked accounts
    /// resolved to one canonical row share one stamp.
    /// </summary>
    private static string HotPathStampKey(string username, string platform)
        => $"{username.ToLowerInvariant()}:{platform.ToLowerInvariant()}";

    /// <summary>
    /// Bounds a hot-path stamp map past <see cref="HotPathStampPruneThreshold"/>
    /// entries: drops stamps older than <paramref name="maxAge"/> (inert —
    /// the next message simply re-checks the DB), and if still over capacity
    /// (a very large room inside the window), drops the oldest excess.
    /// Pruning never changes an outcome, it only trades a bounded re-check
    /// for bounded memory.
    /// </summary>
    private static void PruneHotPathStamps(
        ConcurrentDictionary<string, DateTime> stamps, DateTime now, TimeSpan maxAge)
    {
        if (stamps.Count <= HotPathStampPruneThreshold)
        {
            return;
        }

        foreach (var stale in stamps
                     .Where(kvp => now - kvp.Value >= maxAge)
                     .Select(kvp => kvp.Key)
                     .ToList())
        {
            stamps.TryRemove(stale, out _);
        }

        if (stamps.Count > HotPathStampPruneThreshold)
        {
            var excess = stamps.Count - HotPathStampPruneThreshold;
            foreach (var oldest in stamps
                         .OrderBy(kvp => kvp.Value)
                         .Take(excess)
                         .Select(kvp => kvp.Key)
                         .ToList())
            {
                stamps.TryRemove(oldest, out _);
            }
        }
    }

    public async Task AwardFirstChatBonusAsync(string username, string platform)
    {
        // Issue #395: stamp writes below are skipped if a profile switch
        // invalidates mid-check (previous-profile decisions must not
        // suppress the new profile's first-chat bonus).
        var generation = Volatile.Read(ref _profileCacheGeneration);

        var settings = await GetSettingsRequiredAsync();
        if (!settings.FirstChatBonusEnabled) return;

        // Hold the account gate across the record-exists check and the award:
        // a viewer's first two messages can be handled concurrently (EventBus
        // runs up to 4 handlers), and both would otherwise see no record and
        // double-pay the first-chat bonus.
        var firstTarget = await ResolveUnifiedTargetAsync(username, platform);
        var firstCanonicalUser = firstTarget?.Username ?? username;
        var firstCanonicalPlatform = firstTarget?.Platform ?? platform;
        var firstStampKey = HotPathStampKey(firstCanonicalUser, firstCanonicalPlatform);

        // Issue #91 fast path: this viewer's bonus decision (paid, or a row
        // already existed) is remembered in memory, so their hundredth
        // message does not SELECT forever. Checked again under the gate.
        if (_firstChatBonusKnown.ContainsKey(firstStampKey))
        {
            return;
        }

        var firstGate = await AcquireAccountGateAsync(firstCanonicalUser, firstCanonicalPlatform);
        try
        {
            if (_firstChatBonusKnown.ContainsKey(firstStampKey))
            {
                return; // A concurrent first message already decided this.
            }

            // Check if user already has a currency record (not first time)
            var existing = await _dataService.GetUserCurrencyAsync(firstCanonicalUser, firstCanonicalPlatform);
            if (existing != null)
            {
                var decidedAt = _utcNow();
                // Issue #413: check+write atomic under _profileCacheLock.
                lock (_profileCacheLock)
                {
                    if (Volatile.Read(ref _profileCacheGeneration) == generation)
                    {
                        _firstChatBonusKnown[firstStampKey] = decidedAt;
                        PruneHotPathStamps(_firstChatBonusKnown, decidedAt, FirstChatBonusKnownMaxAge);
                    }
                }
                return;
            }

            var paid = await AddCurrencyUngatedAsync(firstCanonicalUser, firstCanonicalPlatform,
                settings.FirstChatBonusAmount, "First-time chatter bonus", "FirstChat", platform, username);

            if (paid)
            {
                var decidedAt = _utcNow();
                // Issue #413: check+write atomic under _profileCacheLock.
                lock (_profileCacheLock)
                {
                    if (Volatile.Read(ref _profileCacheGeneration) == generation)
                    {
                        _firstChatBonusKnown[firstStampKey] = decidedAt;
                        PruneHotPathStamps(_firstChatBonusKnown, decidedAt, FirstChatBonusKnownMaxAge);
                    }
                }
                _logger.LogInformation("Awarded first-chat bonus to {Username} ({Platform})", username, platform);
            }
            // A failed payout leaves the viewer unknown on purpose: the next
            // message re-checks and retries, exactly as before this cache.
        }
        finally
        {
            ReleaseAccountGate(firstGate);
        }
    }

    public async Task<double> GetEffectiveMultiplierAsync(string username, string platform,
        bool isSubscriber = false, bool isVip = false, bool isModerator = false)
    {
        var settings = await GetSettingsRequiredAsync();
        double multiplier = 1.0;

        // Platform multiplier
        multiplier *= GetPlatformMultiplier(settings, platform);

        // Role multipliers (highest wins — not stacking)
        if (isModerator && settings.ModMultiplierEnabled)
            multiplier *= settings.ModMultiplierValue;
        else if (isVip && settings.VipMultiplierEnabled)
            multiplier *= settings.VipMultiplierValue;
        else if (isSubscriber && settings.SubMultiplierEnabled)
            multiplier *= settings.SubMultiplierValue;

        return multiplier;
    }

    public async Task<int> GiveCurrencyToAllAsync(string platform, int amount, string reason)
    {
        // Page through ALL currency users on a stable identity key (Username,
        // Platform) instead of a single capped leaderboard read: the old
        // GetCurrencyLeaderboardAsync(10000) silently skipped every viewer past
        // 10k. Stable-key paging also keeps OFFSET pagination correct while the
        // awards themselves mutate balances (which would reshuffle Balance order).
        const int pageSize = 500;
        int count = 0;
        int offset = 0;

        while (true)
        {
            var page = (await _dataService.GetCurrencyUsersPagedAsync(pageSize, offset, platform)).ToList();

            foreach (var user in page)
            {
                // Only successful credits count as recipients (issue #477):
                // a failed credit is already LogError'd by AddCurrencyAsync,
                // and counting it would overstate the returned count and
                // the "Gave ... to N users" log below.
                if (await AddCurrencyAsync(user.Username, user.Platform, amount, reason, "Admin"))
                {
                    count++;
                }
            }

            if (page.Count < pageSize)
            {
                break;
            }

            offset += pageSize;
        }

        _logger.LogInformation("Gave {Amount} currency to {Count} users on {Platform}: {Reason}",
            amount, count, platform, reason);
        return count;
    }

    public async Task<EconomyStats> GetEconomyStatsAsync()
    {
        // SQL-side aggregation (COUNT/SUM pushed into SQLite via IDataService) —
        // the old implementation loaded up to 100k UserCurrency rows and only the
        // newest 10k transactions, so totals went silently wrong past 10k/day.
        var (userCount, totalInCirculation) = await _dataService.GetCurrencyEconomyTotalsAsync();
        var activeUsers = (int)Math.Min(userCount, int.MaxValue);
        var averageBalance = activeUsers > 0 ? (double)totalInCirculation / activeUsers : 0;

        var todayStart = DateTime.UtcNow.Date;
        var (totalEarnedToday, totalSpentToday) = await _dataService.GetCurrencyTransactionTotalsSinceAsync(todayStart);

        return new EconomyStats(totalInCirculation, totalEarnedToday, totalSpentToday, activeUsers, averageBalance);
    }

    /// <summary>
    /// Applies the full earn-multiplier stack to a base award amount:
    /// platform multiplier x active boost (highest wins) x loyalty-tier multiplier
    /// x role multiplier (only where role flags are known; highest role wins)
    /// x multi-platform link bonus (when available). A bonus failure is logged
    /// and treated as 1.0 so earning never breaks. The combined result is
    /// consistently floored to an integer.
    /// </summary>
    private async Task<int> ApplyEarnMultipliersAsync(int amount, string username, string platform,
        bool isSubscriber = false, bool isVip = false, bool isModerator = false)
    {
        if (amount <= 0)
        {
            return 0;
        }

        // GetEffectiveMultiplierAsync already combines the platform multiplier with
        // the role multipliers (highest wins, not stacking).
        var effectiveMultiplier = await GetEffectiveMultiplierAsync(username, platform, isSubscriber, isVip, isModerator);

        // Timed boosts: highest active boost wins; global boosts (no platform) apply everywhere.
        var boostMultiplier = await _boostService.GetActiveMultiplierAsync(platform);

        // Loyalty tier earn multiplier, derived from lifetime earnings.
        var tierMultiplier = await _loyaltyTierService.GetTierMultiplierAsync(username, platform);

        double final = amount * effectiveMultiplier * boostMultiplier * tierMultiplier;

        // Multi-platform link bonus (optional dependency; null when not wired by DI).
        if (_multiPlatformBonus != null)
        {
            try
            {
                final *= await _multiPlatformBonus.GetMultiplierAsync(username, platform);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Multi-platform bonus failed");
            }
        }

        return (int)Math.Floor(final);
    }

    private static double GetPlatformMultiplier(CurrencySetting settings, string platform)
    {
        return platform.ToLowerInvariant() switch
        {
            "twitch" => settings.TwitchEarnMultiplier,
            "kick" => settings.KickEarnMultiplier,
            "youtube" => settings.YouTubeEarnMultiplier,
            _ => 1.0
        };
    }
}
