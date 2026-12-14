using System.IO;
using VyralBot.Core.Services.Profiles;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression guard for issue #463 (kept from the reproduction probe).
///
/// Issue #463: <see cref="ProfileAwareDataServiceTornRepoint434Tests"/>
/// staged the switch-thread cache invalidation mid-repoint window with a
/// throwaway `ProfileSwitchCacheRegistry` that had no callbacks registered,
/// so its `InvalidateAll()` was a no-op and the comments claiming
/// 'cache invalidation runs while the repoint is paused mid-window... any
/// poll after this point is a post-invalidation consumer' described a step
/// that never executed against any consumer. The reproduction proved this
/// by registering a polling-cache callback on one registry and invalidating
/// a different, fresh registry (exactly the old staging): the callback
/// never ran (Expected 1, Actual 0).
///
/// Fixed staging (in the #434 test): one registry instance, a polling
/// callback registered on it before the staged step, `InvalidateAll()` on
/// that same instance mid-window, and an assertion that the callback fired.
/// This file pins both halves: the behavioural same-instance pattern and,
/// in source order, the #434 test's live staging — mirroring the suite's
/// established source-pin pattern (Issue413).
/// </summary>
public class ProfileAwareTornRepoint463ReproTests
{
    [Fact]
    public void StagedInvalidateAll_RunsRegisteredPollingCallback()
    {
        // A polling consumer's cache, primed with profile A's value — the
        // consumer the #434 comments claim is invalidated mid-window.
        string? polledCache = "value-A";
        var callbackRuns = 0;

        // Fixed staging: the callback is registered on the very instance
        // that is invalidated (reproduction invalidated a different,
        // throwaway instance and the callback never ran).
        var registry = new ProfileSwitchCacheRegistry();
        registry.Register(() =>
        {
            Interlocked.Increment(ref callbackRuns);
            polledCache = null;
        });

        registry.InvalidateAll();

        Assert.Equal(1, callbackRuns);
        Assert.Null(polledCache);
    }

    /// <summary>
    /// Source pin: the #434 torn-repoint test must keep its staged
    /// invalidation live — a callback registered on the registry instance
    /// it invalidates, before that invalidation, with the callback-firing
    /// assertion after it — and must not regress to the throwaway-registry
    /// no-op. Updates to the staging variable/needle names must update this
    /// pin in the same change.
    /// </summary>
    [Fact]
    public void TornRepoint434Test_StagedInvalidation_IsLive_SourcePin()
    {
        var source = ReadTornRepointTestSource();

        Assert.False(
            source.Contains("new ProfileSwitchCacheRegistry().InvalidateAll()", StringComparison.Ordinal),
            "ProfileAwareDataServiceTornRepoint434Tests stages invalidation on a throwaway registry " +
            "with no callbacks registered, making the InvalidateAll step a no-op (#463) — register the " +
            "polling callback on the instance that is invalidated and assert it fired.");

        var register = source.IndexOf("switchCacheRegistry.Register(", StringComparison.Ordinal);
        Assert.True(register >= 0,
            "expected the #434 test to register its polling callback on switchCacheRegistry (#463)");

        var invalidate = source.IndexOf("switchCacheRegistry.InvalidateAll()", StringComparison.Ordinal);
        Assert.True(invalidate > register,
            "expected the #434 test to invalidate the same switchCacheRegistry instance after registering " +
            "the callback, mid-repoint-window (#463)");

        var fired = source.IndexOf("Assert.Equal(1, Volatile.Read(ref invalidationRuns))", StringComparison.Ordinal);
        Assert.True(fired > invalidate,
            "expected the #434 test to assert the mid-window invalidation callback fired " +
            "(Assert.Equal(1, Volatile.Read(ref invalidationRuns))) right after InvalidateAll (#463)");
    }

    private static string ReadTornRepointTestSource()
    {
        var relative = Path.Combine(
            "tests", "VyralBot.UI.Tests", "ProfileAwareDataServiceTornRepoint434Tests.cs");
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, relative);
                if (File.Exists(candidate))
                    return File.ReadAllText(candidate);
                dir = dir.Parent;
            }
        }
        throw new InvalidOperationException(
            $"Could not locate {relative} from {AppContext.BaseDirectory}");
    }
}
