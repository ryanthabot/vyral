using Microsoft.Extensions.Logging;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Profiles;
using VyralBot.Data;
using VyralBot.Data.Entities;

namespace VyralBot.Core.Services.Chat;

/// <summary>
/// Service for managing chat event settings with caching.
/// </summary>
public class ChatEventSettingsService : IChatEventSettingsService
{
    private readonly IDataService _dataService;
    private readonly ILogger<ChatEventSettingsService> _logger;
    private readonly IEventBus _eventBus;
    // Issue #421: not readonly — invalidation swaps in a fresh dictionary
    // (O(1) reference assignment) instead of clearing the old one inline,
    // so the profile-switch thread never pays O(cache capacity). Every
    // access to this field happens under _cacheLock, so the swap is atomic
    // w.r.t. all readers/writers; the abandoned dictionary is left to the GC
    // (entries are plain POCOs with nothing to dispose).
    private Dictionary<string, ChatEventSetting> _settingsCache;
    private readonly SemaphoreSlim _cacheLock;
    private bool _isCacheLoaded;
    // Issue #395: bumped by every invalidation. A cache load stamped with
    // an older generation discards its fill and retries against the new
    // profile instead of repopulating previous-profile rows, and the
    // generation check on reads keeps a clear that landed (or is still
    // deferred) between EnsureCacheLoadedAsync and the read from serving
    // the stale dictionary. _loadedGeneration is only written under
    // _cacheLock; -1 means "nothing loaded".
    private long _cacheGeneration;
    private long _loadedGeneration = -1;
    // Issue #413/#421: count of cache LOADs (EnsureCacheLoadedAsync fills)
    // in flight — incremented BEFORE the loader waits on _cacheLock and
    // decremented after it releases, so a load that has acquired the lock
    // but not yet started its fill, and a load still queued starting behind
    // another holder, both read as > 0 at switch time. Only a counted load
    // justifies queueing the deferred dictionary clear; a brief non-load
    // holder (reader/save/delete section) does not — the generation bump
    // alone is authoritative there (reads refuse to serve a
    // stale-generation dictionary and reload, overwriting it).
    private int _cacheLoadInProgress;

    public ChatEventSettingsService(IDataService dataService, ILogger<ChatEventSettingsService> logger, IEventBus eventBus,
        IProfileSwitchCacheRegistry? switchCacheRegistry = null)
    {
        _dataService = dataService ?? throw new ArgumentNullException(nameof(dataService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
        _settingsCache = new Dictionary<string, ChatEventSetting>();
        _cacheLock = new SemaphoreSlim(1, 1);
        _isCacheLoaded = false;

        // The cache is keyed only by platform:eventType, so it must be dropped whenever
        // the active profile changes — otherwise the new profile is served the previous
        // profile's chat-event settings until the process restarts.
        //
        // Issue #389 audit: this cache has NO TTL backstop, so the bus-only
        // hook was the worst of the saturation-lag pattern (a delayed or
        // DropOldest-evicted switch event served previous-profile settings
        // indefinitely). The synchronous registry is now the primary seam;
        // the bus subscription remains as belt-and-braces.
        //
        // Issue #395: the registry clear must never stall the switch
        // thread. InvalidateCache therefore does not block on _cacheLock:
        // it bumps the generation (so an in-flight load discards its
        // pre-switch fill and retries against the new profile), tries the
        // lock without waiting, and defers the dictionary clear to a
        // background task only when a load currently holds the lock.
        // Issue #421: that immediate path is now also bounded — an O(1)
        // dictionary swap logged after releasing the lock — and loads are
        // counted before they wait on the lock, so a merely starting load
        // queues the deferred clear too.
        switchCacheRegistry?.Register(InvalidateCache);

        _eventBus.SubscribeAsync<ProfileSwitchedEvent>(async e =>
        {
            _logger.LogInformation(
                "Profile switched ({OldProfile} -> {NewProfile}); invalidating chat event settings cache",
                e.OldProfileName, e.NewProfileName);

            InvalidateCache();
            await Task.CompletedTask;
        });
    }

    private string GetCacheKey(string platform, string eventType)
    {
        return $"{platform}:{eventType}";
    }

    private async Task EnsureCacheLoadedAsync()
    {
        while (true)
        {
            var generation = Volatile.Read(ref _cacheGeneration);
            if (_isCacheLoaded && Volatile.Read(ref _loadedGeneration) == generation)
                return;

            // Issue #421: count the load BEFORE waiting on the lock, so a
            // concurrent switch can tell a starting/queued (or just
            // acquiring) load apart from a brief reader/save section. On
            // failure to acquire, un-count and rethrow.
            Interlocked.Increment(ref _cacheLoadInProgress);
            try
            {
                await _cacheLock.WaitAsync();
            }
            catch
            {
                Interlocked.Decrement(ref _cacheLoadInProgress);
                throw;
            }

            try
            {
                generation = Volatile.Read(ref _cacheGeneration);
                if (_isCacheLoaded && _loadedGeneration == generation)
                    return;

                var allSettings = await _dataService.GetAllChatEventSettingsAsync();

                // Issue #395 generation guard: a profile switch landed
                // while this fill was in flight, so its rows belong to the
                // previous profile. Discard and retry — the retry reads
                // the new profile (the data service re-points the instant
                // current_profile.txt flips).
                if (Volatile.Read(ref _cacheGeneration) != generation)
                    continue;

                // Issue #421: fill a fresh dictionary and swap it in (still
                // under the lock) instead of clearing the previous
                // dictionary inline — same O(1) abandon-the-old-one shape
                // as the switch-path clear.
                var freshCache = new Dictionary<string, ChatEventSetting>();
                foreach (var setting in allSettings)
                {
                    var key = GetCacheKey(setting.Platform, setting.EventType);
                    freshCache[key] = setting;
                }
                _settingsCache = freshCache;

                _loadedGeneration = generation;
                _isCacheLoaded = true;
                _logger.LogInformation("Loaded {Count} chat event settings into cache", freshCache.Count);
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load chat event settings cache");
                throw;
            }
            finally
            {
                _cacheLock.Release();
                Interlocked.Decrement(ref _cacheLoadInProgress);
            }
        }
    }

    /// <summary>
    /// True when the dictionary currently holds rows loaded under the
    /// current generation. Caller must hold <see cref="_cacheLock"/>.
    /// </summary>
    private bool IsCacheCurrentLocked()
        => _isCacheLoaded
            && _loadedGeneration == Volatile.Read(ref _cacheGeneration);

    public async Task<ChatEventSetting?> GetSettingAsync(string platform, string eventType)
    {
        var key = GetCacheKey(platform, eventType);

        while (true)
        {
            await EnsureCacheLoadedAsync();

            await _cacheLock.WaitAsync();
            try
            {
                // Issue #395: an invalidation landed between the ensure
                // above and this lock acquisition (its dictionary clear
                // may also still be deferred). Never serve the stale
                // dictionary — loop and reload under the new generation.
                if (!IsCacheCurrentLocked())
                    continue;

                return _settingsCache.TryGetValue(key, out var setting) ? setting : null;
            }
            finally
            {
                _cacheLock.Release();
            }
        }
    }

    public async Task<IEnumerable<ChatEventSetting>> GetAllSettingsAsync(string? platform = null)
    {
        while (true)
        {
            await EnsureCacheLoadedAsync();

            await _cacheLock.WaitAsync();
            try
            {
                if (!IsCacheCurrentLocked())
                    continue;

                if (string.IsNullOrEmpty(platform))
                {
                    return _settingsCache.Values.ToList();
                }

                return _settingsCache.Values
                    .Where(s => s.Platform.Equals(platform, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
            finally
            {
                _cacheLock.Release();
            }
        }
    }

    public async Task SaveSettingAsync(ChatEventSetting setting)
    {
        if (setting == null)
            throw new ArgumentNullException(nameof(setting));

        // Issue #395: a switch landing during the DB write must not let
        // this (previous-profile) row be inserted into the new profile's
        // cache afterwards.
        var generation = Volatile.Read(ref _cacheGeneration);
        await _dataService.SaveChatEventSettingAsync(setting);

        var key = GetCacheKey(setting.Platform, setting.EventType);

        await _cacheLock.WaitAsync();
        try
        {
            if (Volatile.Read(ref _cacheGeneration) == generation)
            {
                _settingsCache[key] = setting;
            }
            _logger.LogInformation("Saved chat event setting: {Platform}/{EventType}", setting.Platform, setting.EventType);
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public async Task DeleteSettingAsync(Guid id)
    {
        await _dataService.DeleteChatEventSettingAsync(id);

        await _cacheLock.WaitAsync();
        try
        {
            var keyToRemove = _settingsCache.FirstOrDefault(kvp => kvp.Value.Id == id).Key;
            if (keyToRemove != null)
            {
                _settingsCache.Remove(keyToRemove);
                _logger.LogInformation("Deleted chat event setting: {Id}", id);
            }
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public async Task<bool> IsEventEnabledAsync(string platform, string eventType)
    {
        var setting = await GetSettingAsync(platform, eventType);
        return setting?.ShowInChat ?? false;
    }

    public async Task<bool> IsAutoReplyEnabledAsync(string platform, string eventType)
    {
        var setting = await GetSettingAsync(platform, eventType);
        return setting?.AutoReplyEnabled ?? false;
    }

    public async Task<string?> GetAutoReplyMessageAsync(string platform, string eventType)
    {
        var setting = await GetSettingAsync(platform, eventType);
        return setting?.AutoReplyMessage;
    }

    public async Task<(bool Enabled, string? SoundFile, int Volume)> GetSoundSettingsAsync(string platform, string eventType)
    {
        var setting = await GetSettingAsync(platform, eventType);
        return (
            setting?.SoundEnabled ?? false,
            setting?.SoundFile,
            setting?.SoundVolume ?? 50
        );
    }

    /// <summary>
    /// Drops the settings cache without ever blocking the caller
    /// (issue #395: this runs synchronously on the profile-switch thread
    /// via <see cref="IProfileSwitchCacheRegistry"/> — a hung or slow
    /// in-flight cache load must not stall <c>SwitchProfileAsync</c>).
    /// The generation bump is immediate and authoritative: in-flight
    /// fills discard themselves and reads reload. When the lock is free
    /// the dictionary is swapped out right here (issue #421: an O(1)
    /// reference assignment in <see cref="ClearCacheLocked"/>, logged only
    /// after the lock is released, so neither cache size nor a contended
    /// log sink can stall the switch thread); otherwise the clear is
    /// deferred to a background task that takes the lock when the holder
    /// releases it — but only when a cache load is in flight (issue #413,
    /// tracked via _cacheLoadInProgress, which since #421 also counts a
    /// load that is merely starting/queued). When a brief non-load
    /// section holds it, no clear is queued: the generation bump alone
    /// makes every read reload (overwriting the stale dictionary), and a
    /// queued clear could otherwise land after that reload and wipe the
    /// new profile's cache, forcing a spurious extra reload.
    /// </summary>
    public void InvalidateCache()
    {
        Interlocked.Increment(ref _cacheGeneration);

        if (!_cacheLock.Wait(TimeSpan.Zero))
        {
            if (Volatile.Read(ref _cacheLoadInProgress) > 0)
            {
                _ = Task.Run(DeferredInvalidateCache);
            }
            return;
        }

        try
        {
            ClearCacheLocked();
        }
        finally
        {
            _cacheLock.Release();
        }

        _logger.LogInformation("Chat event settings cache invalidated");
    }

    private void DeferredInvalidateCache()
    {
        try
        {
            _cacheLock.Wait();
            try
            {
                // Issue #413: only clear a still-stale dictionary. If the
                // post-switch reload already repopulated the cache under
                // the current generation, clearing here would wipe the new
                // profile's rows and force a spurious reload.
                if (_isCacheLoaded && _loadedGeneration == Volatile.Read(ref _cacheGeneration))
                {
                    _logger.LogInformation("Chat event settings cache already current; skipping deferred clear");
                }
                else
                {
                    ClearCacheLocked();
                    _logger.LogInformation("Chat event settings cache invalidated (deferred clear)");
                }
            }
            finally
            {
                _cacheLock.Release();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Deferred chat event settings cache clear failed");
        }
    }

    /// <summary>
    /// Caller must hold <see cref="_cacheLock"/>. Issue #421: swap in a
    /// fresh dictionary rather than clearing the old one in place — an
    /// O(1) reference assignment no matter how large the cache has grown,
    /// leaving the abandoned dictionary to the GC. On the switch thread
    /// this keeps the immediate clear bounded; generation semantics are
    /// unchanged (the stale generation is what stops the old rows being
    /// served, and <see cref="_loadedGeneration"/> = -1 marks not-loaded).
    /// </summary>
    private void ClearCacheLocked()
    {
        _settingsCache = new Dictionary<string, ChatEventSetting>();
        _isCacheLoaded = false;
        _loadedGeneration = -1;
    }
}
