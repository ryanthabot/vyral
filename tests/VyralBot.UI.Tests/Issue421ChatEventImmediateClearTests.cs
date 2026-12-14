using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Chat;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Profiles;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #421 (#416 follow-up): ChatEventSettingsService's immediate-clear
/// path on profile switch. The #413 fix made the deferred clear load-gated
/// (generation bump first, try-lock, deferred background clear only when a
/// load held the lock), but two residuals remained in the immediate path:
/// 1. When the try-lock succeeds the dictionary clear runs synchronously
///    on the switch thread (<c>Dictionary.Clear()</c> cost is O(cache
///    capacity), plus a log call while holding the lock) — the #395
///    "switch never stalls" contract is only as bounded as the cache size
///    and the logging sink.
/// 2. A load that is STARTING (queued on / just released to the cache
///    semaphore) is invisible to the deferral decision: _cacheLoadInProgress
///    is only marked AFTER WaitAsync acquires the lock, so a switch that
///    fails its try-lock against a starting load queues no deferred clear
///    and the previous profile's rows physically survive in the dictionary
///    until some later read happens to reload over them.
/// Expected behaviour: the switch returns promptly (try-lock, O(1)
/// swap-reference clear, log outside the lock), a starting load is counted
/// before it waits on the lock so the deferred fallback is queued, and no
/// stale pre-switch fill survives the switch at quiesce.
/// </summary>
public class Issue421ChatEventImmediateClearTests
{
    // ── 1. Behavioural: switch during load start ─────────────────────────

    [Fact]
    public async Task ChatEvent_SwitchDuringLoadStart_CompletesPromptlyAndNoStaleFillSurvives()
    {
        var registry = new ProfileSwitchCacheRegistry();
        var settingA = new ChatEventSetting { Platform = "Twitch", EventType = "Follow", AutoReplyMessage = "A" };
        var settingB = new ChatEventSetting { Platform = "Twitch", EventType = "Follow", AutoReplyMessage = "B" };
        var data = new Throwing421DataService(new[] { settingA });
        var svc = new ChatEventSettingsService(
            data, NullLogger<ChatEventSettingsService>.Instance,
            new DroppingEventBus421(), registry);

        // Prime profile A's cache.
        Assert.Equal("A", (await svc.GetSettingAsync("Twitch", "Follow").WaitAsync(TimeSpan.FromSeconds(10)))?.AutoReplyMessage);

        var cacheLock = GetPrivateField<SemaphoreSlim>(svc, "_cacheLock");

        // Staging only: bump the generation while the lock is manually held
        // so the dictionary physically retains A's rows under a stale
        // generation (the state a switch during a starting load leaves
        // behind when no deferred clear is queued). No load is in flight
        // here, so no implementation version should defer for this bump.
        Assert.True(cacheLock.Wait(TimeSpan.FromSeconds(10)), "test setup: could not take the cache lock");
        try
        {
            svc.InvalidateCache();
        }
        finally
        {
            cacheLock.Release();
        }
        Assert.Equal(1, GetCacheCount(svc));

        // Tested switch: a load is starting (queued behind the manual
        // holder) and its post-switch DB read fails, so it cannot refill
        // the cache — whatever the switch leaves in the dictionary is what
        // survives at quiesce.
        Task<ChatEventSetting?> loadTask;
        Assert.True(cacheLock.Wait(TimeSpan.FromSeconds(10)), "test setup: could not take the cache lock");
        try
        {
            data.ThrowOnRead = true;
            loadTask = svc.GetSettingAsync("Twitch", "Follow");

            // Gate on the load-start signal tied to the loader's own
            // synchronisation (the load-in-progress count is raised before
            // the loader waits on the semaphore). On the pre-fix code the
            // mark only happens after lock acquisition, so this poll just
            // runs out its backstop while the load stays queued — the
            // staging is equivalent either way.
            await PollUntilAsync(
                () => GetPrivateField<int>(svc, "_cacheLoadInProgress") > 0,
                TimeSpan.FromMilliseconds(500));

            data.Stored = new[] { settingB };
            var sw = Stopwatch.StartNew();
            registry.InvalidateAll();
            sw.Stop();
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2),
                $"switch stalled for {sw.Elapsed} with a load starting — InvalidateCache must be try-lock/non-blocking on the switch thread");
        }
        finally
        {
            cacheLock.Release();
        }

        // The starting load acquires the lock, its DB read fails, and it
        // releases without refilling.
        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await loadTask.WaitAsync(TimeSpan.FromSeconds(10)));

        // At quiesce, no stale pre-switch fill may survive in the
        // dictionary: the deferred clear queued at switch time (load was
        // starting) must have dropped A's rows even though the load failed
        // before refilling.
        var cleared = await PollUntilAsync(
            () => GetCacheCount(svc) == 0 && !GetPrivateField<bool>(svc, "_isCacheLoaded"),
            TimeSpan.FromSeconds(5));
        Assert.True(cleared,
            $"stale pre-switch fill survived the switch during load start: cache holds {GetCacheCount(svc)} row(s), " +
            $"_isCacheLoaded={GetPrivateField<bool>(svc, "_isCacheLoaded")} — the switch queued no deferred clear for a starting load");

        // Recovery: the next read serves the new profile.
        data.ThrowOnRead = false;
        Assert.Equal("B", (await svc.GetSettingAsync("Twitch", "Follow").WaitAsync(TimeSpan.FromSeconds(10)))?.AutoReplyMessage);
    }

    // ── 2. Source pin: immediate clear is O(1) swap + log outside lock ───

    [Fact]
    public void ChatEvent_ImmediateClear_SwapReferenceO1LogOutsideLockAndLoadCountedBeforeWait_SourcePin()
    {
        var source = ReadSource("VyralBot/src/VyralBot.Core/Services/Chat/ChatEventSettingsService.cs");

        var clearLocked = ExtractMethodBody(source, "private void ClearCacheLocked()");
        Assert.True(clearLocked.Contains("_settingsCache = new", StringComparison.Ordinal),
            "ClearCacheLocked must swap in a fresh dictionary (O(1) reference assignment) — " +
            "Dictionary.Clear() on the switch thread costs O(cache capacity) and stalls SwitchProfileAsync as the cache grows");
        Assert.False(clearLocked.Contains("_settingsCache.Clear()", StringComparison.Ordinal),
            "ClearCacheLocked still calls Dictionary.Clear() — the old dictionary must be abandoned to the GC, not cleared inline");

        var invalidate = ExtractMethodBody(source, "public void InvalidateCache()");
        Assert.True(invalidate.Contains("Wait(TimeSpan.Zero)", StringComparison.Ordinal),
            "InvalidateCache must keep its zero-timeout try-lock on the switch path");
        var logIdx = invalidate.IndexOf("LogInformation", StringComparison.Ordinal);
        var releaseIdx = invalidate.IndexOf("_cacheLock.Release()", StringComparison.Ordinal);
        Assert.True(logIdx >= 0 && releaseIdx >= 0, "InvalidateCache immediate path should log after releasing the lock");
        Assert.True(logIdx > releaseIdx,
            "InvalidateCache logs while holding _cacheLock — a contended/slow log sink stalls the switch thread and every queued loader; log after release");

        // Load-start visibility: the in-progress count must be raised
        // BEFORE the loader waits on the semaphore, so a switch racing a
        // starting load can see it and queue the deferred fallback.
        var ensure = ExtractMethodBody(source, "private async Task EnsureCacheLoadedAsync()");
        var incrementIdx = ensure.IndexOf("Increment(ref _cacheLoadInProgress)", StringComparison.Ordinal);
        var waitIdx = ensure.IndexOf("_cacheLock.WaitAsync()", StringComparison.Ordinal);
        Assert.True(incrementIdx >= 0, "EnsureCacheLoadedAsync must count the load in flight (Increment(ref _cacheLoadInProgress))");
        Assert.True(waitIdx >= 0 && incrementIdx < waitIdx,
            "load-in-progress must be incremented before WaitAsync — marking only after acquisition leaves a starting load invisible to the switch deferral decision");
        Assert.False(ensure.Contains("Volatile.Write(ref _cacheLoadInProgress, 1)", StringComparison.Ordinal),
            "post-acquisition Volatile.Write(ref _cacheLoadInProgress, 1) is the pre-#421 starting-load blind spot and must be gone");
    }

    // ── Fakes ─────────────────────────────────────────────────────────────

    private sealed class DroppingEventBus421 : IEventBus
    {
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent => Task.CompletedTask;

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }
        public int SubscriptionCount => 0;
    }

    private sealed class Throwing421DataService : Wave2TestDataService
    {
        private int _reads;

        public Throwing421DataService(IEnumerable<ChatEventSetting> stored) => Stored = stored;

        public IEnumerable<ChatEventSetting> Stored { get; set; }
        public volatile bool ThrowOnRead;
        public int Reads => Volatile.Read(ref _reads);

        public override async Task<IEnumerable<ChatEventSetting>> GetAllChatEventSettingsAsync(string? platform = null)
        {
            Interlocked.Increment(ref _reads);
            await Task.Yield();
            if (ThrowOnRead)
                throw new InvalidOperationException("simulated DB failure during post-switch load");
            return Stored;
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static T GetPrivateField<T>(object target, string name)
    {
        var field = typeof(ChatEventSettingsService).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.True(field != null, $"field '{name}' not found on ChatEventSettingsService");
        return (T)field!.GetValue(target)!;
    }

    private static int GetCacheCount(ChatEventSettingsService svc)
        => GetPrivateField<Dictionary<string, ChatEventSetting>>(svc, "_settingsCache").Count;

    private static async Task<bool> PollUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(10);
        }
        return condition();
    }

    private static string ExtractMethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"method '{signature}' not found");

        var depth = 0;
        for (var i = source.IndexOf('{', start); i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return source.Substring(source.IndexOf('{', start), i - source.IndexOf('{', start) + 1);
            }
        }
        Assert.Fail($"method '{signature}' body never closes");
        return string.Empty;
    }

    private static string ReadSource(string relativePath)
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException("Could not locate repo root from " + AppContext.BaseDirectory);
        return File.ReadAllText(Path.Combine(root, relativePath));
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                if (File.Exists(Path.Combine(dir.FullName, "VyralBot/src/VyralBot.Core/Services/Chat/ChatEventSettingsService.cs")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return null;
    }
}
