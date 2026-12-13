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
    private readonly Dictionary<string, ChatEventSetting> _settingsCache;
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

            await _cacheLock.WaitAsync();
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

                _settingsCache.Clear();

                foreach (var setting in allSettings)
                {
                    var key = GetCacheKey(setting.Platform, setting.EventType);
                    _settingsCache[key] = setting;
                }

                _loadedGeneration = generation;
                _isCacheLoaded = true;
                _logger.LogInformation("Loaded {Count} chat event settings into cache", _settingsCache.Count);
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
    /// the dictionary clears right here; otherwise the clear is deferred
    /// to a background task that takes the lock when the holder releases
    /// it (a second, harmless clear of an already-stale dictionary).
    /// </summary>
    public void InvalidateCache()
    {
        Interlocked.Increment(ref _cacheGeneration);

        if (!_cacheLock.Wait(TimeSpan.Zero))
        {
            _ = Task.Run(DeferredInvalidateCache);
            return;
        }

        try
        {
            ClearCacheLocked();
            _logger.LogInformation("Chat event settings cache invalidated");
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    private void DeferredInvalidateCache()
    {
        try
        {
            _cacheLock.Wait();
            try
            {
                ClearCacheLocked();
            }
            finally
            {
                _cacheLock.Release();
            }

            _logger.LogInformation("Chat event settings cache invalidated (deferred clear)");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Deferred chat event settings cache clear failed");
        }
    }

    /// <summary>Caller must hold <see cref="_cacheLock"/>.</summary>
    private void ClearCacheLocked()
    {
        _settingsCache.Clear();
        _isCacheLoaded = false;
        _loadedGeneration = -1;
    }
}
