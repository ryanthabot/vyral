using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Chat;
using VyralBot.Core.Services.Currency;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Profiles;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #413 (#410 follow-ups): two low-severity residuals from the #395
/// generation guards.
/// 1. CurrencyService: the generation check and the cache write are not
///    atomic — an in-flight fill can write a stale-generation value in the
///    window between check and assignment while a concurrent switch bumps
///    the generation and clears. Check+write (and bump+clear) must be
///    atomic under one lock. The interleaving window is instruction-sized,
///    so the deterministic regression pin is a source-order pin (mirrors
///    Issue333's GenerationStamp_UnderStateLock_SourcePin) paired with a
///    concurrent-fill/switch stress invariant.
/// 2. ChatEventSettingsService: the deferred clear is queued
///    unconditionally whenever the cache semaphore is unavailable at switch
///    time, and DeferredInvalidateCache clears unconditionally — so a clear
///    queued by a switch can land AFTER the post-switch reload and wipe the
///    new profile's cache, forcing a spurious extra reload. Only defer when
///    a cache LOAD actually held the lock at switch time, and only clear in
///    the deferred task when the cache is still generation-stale.
/// </summary>
public class Issue413ProfileSwitchAtomicityTests
{
    // ── 1a. Source pin: Currency check+write / bump+clear under one lock ──

    [Fact]
    public void CurrencyService_GenerationGuardedWrites_UnderProfileCacheLock_SourcePin()
    {
        var source = ReadSource("VyralBot/src/VyralBot.Core/Services/Currency/CurrencyService.cs");

        // The invalidation bump must be inside the same lock as the clears,
        // so a fill's check+write is either wholly before the bump (its
        // write is then cleared) or wholly after (its check fails).
        var bump = FindAll(source, "Interlocked.Increment(ref _profileCacheGeneration)");
        Assert.True(bump.Count >= 1, "expected the profile-cache generation bump in InvalidateProfileScopedCaches");
        foreach (var idx in bump)
        {
            Assert.True(IsInsideLockBlock(source, idx, "lock (_profileCacheLock)"),
                "generation bump is not inside lock (_profileCacheLock) — bump+clear must be atomic w.r.t. fill check+write");
        }

        string[] guardedWrites =
        {
            "_cachedSettings = fetched;",              // GetSettingsAsync fill
            "_cachedSettings = settings;",             // SaveSettingsAsync cache refresh
            "_unifiedConfigEnabled = enabled;",        // IsUnifiedBalancesEnabledAsync fill (not the field declaration)
            "_unifiedCache[cacheKey] =",               // ResolveUnifiedTargetAsync fill
            "_chatActivityStamps[chatStampKey] =",     // AwardChatActivityAsync stamps (x2)
            "_firstChatBonusKnown[firstStampKey] =",   // AwardFirstChatBonusAsync stamps (x2)
        };

        foreach (var write in guardedWrites)
        {
            var hits = FindAll(source, write);
            Assert.True(hits.Count >= 1, $"expected guarded write '{write}' in CurrencyService");
            foreach (var idx in hits)
            {
                Assert.True(IsInsideLockBlock(source, idx, "lock (_profileCacheLock)"),
                    $"guarded write '{write}' (offset {idx}) is not inside lock (_profileCacheLock) — " +
                    "a switch can bump+clear between its generation check and this assignment, resurrecting previous-profile values");
            }
        }
    }

    // ── 1b. Behavioural stress: fills racing switches, quiesced cache ────

    [Fact]
    public async Task Currency_ConcurrentFillsRacingSwitches_NeverLeavePreviousProfileCachedAfterQuiesce()
    {
        for (var round = 0; round < 25; round++)
        {
            var registry = new ProfileSwitchCacheRegistry();
            var data = new FlipableCurrencyDataService("ProfileA");
            var currency = new CurrencyService(
                NullLogger<CurrencyService>.Instance, data,
                new StubBoost413(), new StubLoyalty413(),
                switchCacheRegistry: registry);

            var stopSwitching = 0;
            var switcher = Task.Run(() =>
            {
                var flip = false;
                while (Volatile.Read(ref stopSwitching) == 0)
                {
                    flip = !flip;
                    data.Current = flip ? "ProfileB" : "ProfileA";
                    registry.InvalidateAll();
                }

                // Final switch state: profile B, invalidated once.
                data.Current = "ProfileB";
                registry.InvalidateAll();
            });

            var fills = new List<Task<CurrencySetting?>>();
            for (var i = 0; i < 12; i++)
                fills.Add(currency.GetSettingsAsync());

            // Let the switcher race the fills, then quiesce.
            await Task.Delay(30);
            Volatile.Write(ref stopSwitching, 1);
            await switcher.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.WhenAll(fills).WaitAsync(TimeSpan.FromSeconds(10));

            // After quiesce (no further switch), the cache must serve the
            // current profile — never a previous-profile fill that slipped
            // its write in between the last bump+clear and its own check.
            var served = await currency.GetSettingsAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(served != null && served.CurrencyName == "ProfileB",
                $"round {round}: after quiesce the settings cache serves '{served?.CurrencyName}' " +
                "instead of the current profile 'ProfileB' — a stale-gen fill resurrected previous-profile values");
        }
    }

    // ── 2a. Source pin: deferred clear only for a held load, guarded ─────

    [Fact]
    public void ChatEvent_DeferredClear_OnlyWhenLoadHeldAndStillStale_SourcePin()
    {
        var source = ReadSource("VyralBot/src/VyralBot.Core/Services/Chat/ChatEventSettingsService.cs");

        var invalidate = ExtractMethodBody(source, "public void InvalidateCache()");
        var deferIdx = invalidate.IndexOf("DeferredInvalidateCache", StringComparison.Ordinal);
        Assert.True(deferIdx >= 0, "InvalidateCache should still defer via DeferredInvalidateCache when a load holds the lock");

        // The deferral must be conditioned on load-hold state tracked by the
        // service (a load in flight), not merely on semaphore unavailability
        // (a brief reader/save holder must not queue a deferred clear).
        var beforeDefer = invalidate.Substring(0, deferIdx);
        Assert.True(beforeDefer.Contains("LoadInProgress", StringComparison.Ordinal),
            "InvalidateCache defers without checking tracked load-hold state — a non-load lock holder " +
            "(brief reader/save) queues a deferred clear that can wipe the post-switch reload (spurious reload)");

        var deferred = ExtractMethodBody(source, "private void DeferredInvalidateCache()");
        var clearIdx = deferred.IndexOf("ClearCacheLocked()", StringComparison.Ordinal);
        Assert.True(clearIdx >= 0, "DeferredInvalidateCache should clear the (stale) dictionary when it runs");
        var beforeClear = deferred.Substring(0, clearIdx);
        Assert.True(beforeClear.Contains("_loadedGeneration", StringComparison.Ordinal)
                    && beforeClear.Contains("_cacheGeneration", StringComparison.Ordinal),
            "DeferredInvalidateCache clears unconditionally — it must skip the clear when a post-switch " +
            "reload already repopulated the cache under the current generation");
    }

    // ── 2b. Behavioural pin: switch with NO in-flight load held by a ─────
    //        non-load holder must not force a spurious reload.

    [Fact]
    public async Task ChatEvent_SwitchWithNoInFlightLoad_NoSpuriousReload()
    {
        for (var iter = 0; iter < 30; iter++)
        {
            var registry = new ProfileSwitchCacheRegistry();
            var settingA = new ChatEventSetting { Platform = "Twitch", EventType = "Follow", AutoReplyMessage = "A" };
            var settingB = new ChatEventSetting { Platform = "Twitch", EventType = "Follow", AutoReplyMessage = "B" };
            var data = new CountingChatEventDataService(new[] { settingA });
            var svc = new ChatEventSettingsService(
                data, NullLogger<ChatEventSettingsService>.Instance,
                new DroppingEventBus413(), registry);

            // Prime profile A's cache.
            Assert.Equal("A", (await svc.GetSettingAsync("Twitch", "Follow").WaitAsync(TimeSpan.FromSeconds(10)))?.AutoReplyMessage);
            Assert.Equal(1, data.Reads);

            // Simulate a NON-load holder (a brief reader/save critical
            // section) holding the cache semaphore at switch time: no cache
            // load is in flight, so no deferred clear should be queued.
            var cacheLock = (SemaphoreSlim)typeof(ChatEventSettingsService)
                .GetField("_cacheLock", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(svc)!;
            Assert.True(cacheLock.Wait(TimeSpan.FromSeconds(10)), "test setup: could not take the cache lock");
            try
            {
                data.Stored = new[] { settingB };
                registry.InvalidateAll();
            }
            finally
            {
                cacheLock.Release();
            }

            // Post-switch read reloads B exactly once...
            Assert.Equal("B", (await svc.GetSettingAsync("Twitch", "Follow").WaitAsync(TimeSpan.FromSeconds(10)))?.AutoReplyMessage);

            // ...give any (spurious) deferred clear its chance to land, then
            // a further read must still be served from cache — no second
            // reload caused by a deferred wipe of B.
            await Task.Delay(30);
            Assert.Equal("B", (await svc.GetSettingAsync("Twitch", "Follow").WaitAsync(TimeSpan.FromSeconds(10)))?.AutoReplyMessage);
            Assert.True(data.Reads == 2,
                $"iteration {iter}: expected exactly 2 data reads (prime A + one B reload), got {data.Reads} — " +
                "a deferred clear queued at switch time wiped the post-switch reload (spurious reload)");
        }
    }

    // ── 2c. Behavioural pin: switch with a HELD load discards the ────────
    //        stale fill AND the deferred clear does not wipe the reload.

    [Fact]
    public async Task ChatEvent_SwitchWithHeldLoad_DiscardsStaleFillWithoutSpuriousReload()
    {
        for (var iter = 0; iter < 5; iter++)
        {
            var registry = new ProfileSwitchCacheRegistry();
            var settingA = new ChatEventSetting { Platform = "Twitch", EventType = "Follow", AutoReplyMessage = "A" };
            var settingB = new ChatEventSetting { Platform = "Twitch", EventType = "Follow", AutoReplyMessage = "B" };
            var data = new GatedCountingChatEventDataService(new[] { settingA });
            var svc = new ChatEventSettingsService(
                data, NullLogger<ChatEventSettingsService>.Instance,
                new DroppingEventBus413(), registry);

            // Start a load that holds the cache lock across a gated read of
            // profile A's rows.
            var loadTask = svc.GetSettingAsync("Twitch", "Follow");
            await data.LoadEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Switch while the load holds the lock.
            data.Stored = new[] { settingB };
            registry.InvalidateAll();
            data.ReleaseGate();
            try
            {
                // Stale fill discarded; the read retries and serves B.
                Assert.Equal("B", (await loadTask.WaitAsync(TimeSpan.FromSeconds(10)))?.AutoReplyMessage);
                Assert.Equal("B", (await svc.GetSettingAsync("Twitch", "Follow").WaitAsync(TimeSpan.FromSeconds(10)))?.AutoReplyMessage);

                // Give the deferred clear its chance; it must not wipe B.
                await Task.Delay(50);
                Assert.Equal("B", (await svc.GetSettingAsync("Twitch", "Follow").WaitAsync(TimeSpan.FromSeconds(10)))?.AutoReplyMessage);
                Assert.True(data.Reads == 2,
                    $"iteration {iter}: expected exactly 2 data reads (gated A + one B reload), got {data.Reads} — " +
                    "the deferred clear wiped the post-switch reload (spurious reload)");
            }
            finally
            {
                data.ReleaseGate();
            }
        }
    }

    // ── Fakes ─────────────────────────────────────────────────────────────

    private sealed class DroppingEventBus413 : IEventBus
    {
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent => Task.CompletedTask;

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }
        public int SubscriptionCount => 0;
    }

    private class CountingChatEventDataService : Wave2TestDataService
    {
        private int _reads;

        public CountingChatEventDataService(IEnumerable<ChatEventSetting> stored) => Stored = stored;

        public IEnumerable<ChatEventSetting> Stored { get; set; }
        public int Reads => Volatile.Read(ref _reads);

        public override async Task<IEnumerable<ChatEventSetting>> GetAllChatEventSettingsAsync(string? platform = null)
        {
            Interlocked.Increment(ref _reads);
            await Task.Yield();
            return Stored;
        }
    }

    private sealed class GatedCountingChatEventDataService : Wave2TestDataService
    {
        private readonly IEnumerable<ChatEventSetting> _inFlightSnapshot;
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        public GatedCountingChatEventDataService(IEnumerable<ChatEventSetting> inFlightSnapshot)
            => _inFlightSnapshot = inFlightSnapshot;

        public TaskCompletionSource LoadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IEnumerable<ChatEventSetting> Stored { get; set; } = Array.Empty<ChatEventSetting>();
        public int Reads => Volatile.Read(ref _reads);

        public void ReleaseGate() => _gate.TrySetResult();

        public override async Task<IEnumerable<ChatEventSetting>> GetAllChatEventSettingsAsync(string? platform = null)
        {
            if (Interlocked.Increment(ref _reads) == 1)
            {
                LoadEntered.TrySetResult();
                await _gate.Task;
                return _inFlightSnapshot;
            }

            return Stored;
        }
    }

    /// <summary>Settings read returns the profile snapshot captured at call entry (with a yield to widen overlap).</summary>
    private sealed class FlipableCurrencyDataService : Wave2TestDataService
    {
        private string _current;

        public FlipableCurrencyDataService(string current) => _current = current;

        public string Current
        {
            get => Volatile.Read(ref _current)!;
            set => Volatile.Write(ref _current, value);
        }

        public override async Task<CurrencySetting?> GetCurrencySettingsAsync()
        {
            var snapshot = Current;
            await Task.Yield();
            return new CurrencySetting { CurrencyName = snapshot, CurrencySymbol = "·" };
        }

        public override Task SaveCurrencySettingsAsync(CurrencySetting settings) => Task.CompletedTask;
    }

    private sealed class StubBoost413 : ICurrencyBoostService
    {
        public Task<double> GetActiveMultiplierAsync(string? platform = null) => Task.FromResult(1.0);
        public Task<CurrencyBoost> StartBoostAsync(double multiplier, int durationMinutes, string reason, string source = "Manual", string? platform = null) => throw new NotImplementedException();
        public Task<bool> EndBoostAsync(string boostId) => throw new NotImplementedException();
        public Task<IEnumerable<CurrencyBoost>> GetActiveBoostsAsync(string? platform = null) => throw new NotImplementedException();
        public Task<IEnumerable<CurrencyBoost>> GetBoostHistoryAsync(int limit = 50) => throw new NotImplementedException();
        public Task ExpireBoostsAsync() => throw new NotImplementedException();
        public Task<CurrencyBoost?> TriggerHypeTrainBoostAsync(string platform, int level) => throw new NotImplementedException();
    }

    private sealed class StubLoyalty413 : ILoyaltyTierService
    {
        public Task<double> GetTierMultiplierAsync(string username, string platform) => Task.FromResult(1.0);
        public Task<IEnumerable<LoyaltyTier>> GetTiersAsync() => throw new NotImplementedException();
        public Task<LoyaltyTier?> GetUserTierAsync(string username, string platform) => throw new NotImplementedException();
        public Task<LoyaltyTier?> GetNextTierAsync(string username, string platform) => throw new NotImplementedException();
        public Task<LoyaltyTier?> EvaluateTierAsync(int totalEarned) => throw new NotImplementedException();
        public Task SaveTierAsync(LoyaltyTier tier) => throw new NotImplementedException();
        public Task DeleteTierAsync(string id) => throw new NotImplementedException();
    }

    // ── Source helpers ────────────────────────────────────────────────────

    private static List<int> FindAll(string source, string needle)
    {
        var hits = new List<int>();
        var index = 0;
        while ((index = source.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            hits.Add(index);
            index += needle.Length;
        }
        return hits;
    }

    /// <summary>True when <paramref name="index"/> lies inside the brace block of any <paramref name="lockText"/> block.</summary>
    private static bool IsInsideLockBlock(string source, int index, string lockText)
    {
        foreach (var lockIndex in FindAll(source, lockText))
        {
            var openBrace = source.IndexOf('{', lockIndex + lockText.Length);
            if (openBrace < 0 || openBrace > index)
                continue;

            var depth = 0;
            for (var i = openBrace; i < source.Length; i++)
            {
                if (source[i] == '{') depth++;
                else if (source[i] == '}')
                {
                    depth--;
                    if (depth == 0)
                        break; // this lock block closed before index
                }
                if (i == index)
                    return depth >= 1;
            }
        }
        return false;
    }

    private static string ExtractMethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"method '{signature}' not found");
        var openBrace = source.IndexOf('{', start);
        Assert.True(openBrace >= 0, $"method '{signature}' has no body opening brace");

        var depth = 0;
        for (var i = openBrace; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return source.Substring(openBrace, i - openBrace + 1);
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
                if (File.Exists(Path.Combine(dir.FullName, "VyralBot/src/VyralBot.Core/Services/Currency/CurrencyService.cs")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return null;
    }
}
