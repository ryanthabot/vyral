using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Models;
using VyralBot.Core.Services.Profiles;
using VyralBot.Data;
using VyralBot.UI.Services;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression reproducer for issue #434: GetCurrentService published the new
/// profile name before installing the new profile's service, with no lock and
/// non-volatile fields. A second thread polling during that window could
/// observe name == B with profile A's service still installed and be served
/// A's data under B's identity — poisoning post-invalidation caches with
/// previous-profile values.
///
/// The fake profile service pauses the repointing thread inside
/// GetProfileDataPath (in the buggy code, after _currentProfileName == B is
/// assigned at line 33 and before the B service is installed at line 42),
/// staging the exact torn window deterministically.
/// </summary>
public class ProfileAwareDataServiceTornRepoint434Tests
{
    private sealed class GatedProfileService : IProfileService
    {
        private volatile string? _current;
        private readonly string _root;
        private int _gateArmed;
        private int _gateConsumed;
        public readonly ManualResetEventSlim GateEntered = new(false);
        public readonly ManualResetEventSlim GateRelease = new(false);

        public GatedProfileService(string root, string current)
        {
            _root = root;
            _current = current;
        }

        public string? Current { get => _current; set => _current = value; }
        public void ArmGate() => Volatile.Write(ref _gateArmed, 1);

        public string? GetCurrentProfileName() => _current;

        public string GetProfileDataPath(string profileName)
        {
            // One-shot gate: only the first armed caller for ProfileB pauses.
            if (Volatile.Read(ref _gateArmed) == 1
                && profileName == "ProfileB"
                && Interlocked.CompareExchange(ref _gateConsumed, 1, 0) == 0)
            {
                GateEntered.Set();
                // Backstop only; the test always releases the gate.
                GateRelease.Wait(TimeSpan.FromSeconds(60));
            }
            return Path.Combine(_root, profileName);
        }

        public string GetProfileCredentialsPath(string profileName)
            => Path.Combine(_root, profileName, "credentials");

        public Task<Profile> GetCurrentProfileAsync() => throw new NotSupportedException();
        public Task<IEnumerable<Profile>> GetProfilesAsync() => throw new NotSupportedException();
        public Task<Profile> CreateProfileAsync(string name, string? displayName = null, string? pinCode = null) => throw new NotSupportedException();
        public Task SwitchProfileAsync(string name, string? pinCode = null) => throw new NotSupportedException();
        public Task DeleteProfileAsync(string name) => throw new NotSupportedException();
        public Task<bool> ValidatePinAsync(string profileName, string pinCode) => throw new NotSupportedException();
        public Task UpdateProfilePinAsync(string profileName, string? currentPin, string? newPin) => throw new NotSupportedException();
        public Task UpdateProfileAsync(Profile profile) => throw new NotSupportedException();
        public Task<string> ExportProfileAsync(string profileName, string destinationPath) => throw new NotSupportedException();
        public Task<Profile> ImportProfileAsync(string zipPath) => throw new NotSupportedException();
    }

    private static async Task SeedBothProfilesAsync(string root)
    {
        var dirA = Path.Combine(root, "ProfileA");
        var dirB = Path.Combine(root, "ProfileB");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        var seedA = new DapperDataService($"Data Source={Path.Combine(dirA, "vyralbot.db")}",
            NullLogger<DapperDataService>.Instance);
        await seedA.EnsureDatabaseCreatedAsync();
        await seedA.SetConfigValueAsync("marker", "value-A");

        var seedB = new DapperDataService($"Data Source={Path.Combine(dirB, "vyralbot.db")}",
            NullLogger<DapperDataService>.Instance);
        await seedB.EnsureDatabaseCreatedAsync();
        await seedB.SetConfigValueAsync("marker", "value-B");
    }

    [Fact]
    public async Task RepointWindow_NeverServesPreviousProfileDataUnderNewProfile()
    {
        var root = Path.Combine(Path.GetTempPath(), $"vyral-434-{Guid.NewGuid():N}");

        try
        {
            // Seed both profile databases with distinguishable markers.
            await SeedBothProfilesAsync(root);

            var profiles = new GatedProfileService(root, "ProfileA");
            var svc = new ProfileAwareDataService(profiles, NullLogger<DapperDataService>.Instance);

            // Install A's service.
            Assert.Equal("value-A", await svc.GetConfigValueAsync("marker"));

            // A polling consumer, registered on the switch-cache registry
            // before the switch (issue #463): its cache is primed with
            // profile A's value, and the registry callback is the
            // consumer the staged invalidation below must actually drop.
            string? polledCache = "value-A";
            var invalidationRuns = 0;
            var switchCacheRegistry = new ProfileSwitchCacheRegistry();
            switchCacheRegistry.Register(() =>
            {
                Interlocked.Increment(ref invalidationRuns);
                polledCache = null;
            });

            // Switch to B and pause T1 inside the repoint window.
            profiles.Current = "ProfileB";
            profiles.ArmGate();

            var t1 = Task.Run(() => svc.GetConfigValueAsync("marker"));
            Assert.True(profiles.GateEntered.Wait(TimeSpan.FromSeconds(10)),
                "Repointing thread never reached the gate inside GetProfileDataPath.");
            Assert.Equal("ProfileB", profiles.GetCurrentProfileName());

            // Stage the switch-thread step from the issue: cache invalidation
            // runs while the repoint is paused mid-window. Any poll after this
            // point is a post-invalidation consumer and must never be served
            // profile A's data under B's name. The callback must genuinely
            // fire here (issue #463): invalidating a fresh registry with no
            // registrations would make this staging step a no-op.
            switchCacheRegistry.InvalidateAll();
            Assert.Equal(1, Volatile.Read(ref invalidationRuns));
            Assert.Null(polledCache);

            // T2 polls while T1 is paused mid-repoint (after the switch to B).
            var t2 = Task.Run(() => svc.GetConfigValueAsync("marker"));

            // Give T2 every chance to (incorrectly) complete from A's service.
            var finished = await Task.WhenAny(t2, Task.Delay(TimeSpan.FromSeconds(2)));
            var completedBeforeRelease = finished == t2;
            string? earlyResult = completedBeforeRelease ? await t2 : null;

            profiles.GateRelease.Set();

            var result1 = await t1.WaitAsync(TimeSpan.FromSeconds(10));
            var result2 = await t2.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(earlyResult != "value-A",
                $"Torn repoint reproduced: while GetCurrentProfileName()=='ProfileB' and the " +
                $"repoint was paused before B's service was installed, a concurrent caller was " +
                $"served previous-profile data ('{earlyResult}') instead of ProfileB's data.");
            Assert.Equal("value-B", result1);
            Assert.Equal("value-B", result2);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// Pins the ClearConnection half of the #434 discipline: clearing shares
    /// the repoint lock, so it cannot interleave with a paused mid-construction
    /// repoint and have that thread republish a stale pair after the clear.
    /// </summary>
    [Fact]
    public async Task ClearConnection_DuringRepoint_WaitsForPublishThenClears()
    {
        var root = Path.Combine(Path.GetTempPath(), $"vyral-434-clear-{Guid.NewGuid():N}");

        try
        {
            await SeedBothProfilesAsync(root);

            var profiles = new GatedProfileService(root, "ProfileA");
            var svc = new ProfileAwareDataService(profiles, NullLogger<DapperDataService>.Instance);
            Assert.Equal("value-A", await svc.GetConfigValueAsync("marker"));

            profiles.Current = "ProfileB";
            profiles.ArmGate();

            var t1 = Task.Run(() => svc.GetConfigValueAsync("marker"));
            Assert.True(profiles.GateEntered.Wait(TimeSpan.FromSeconds(10)),
                "Repointing thread never reached the gate inside GetProfileDataPath.");

            var clear = Task.Run(() => svc.ClearConnection());
            var finished = await Task.WhenAny(clear, Task.Delay(TimeSpan.FromSeconds(2)));
            var completedBeforeRelease = finished == clear;

            profiles.GateRelease.Set();

            Assert.Equal("value-B", await t1.WaitAsync(TimeSpan.FromSeconds(10)));
            await clear.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(completedBeforeRelease,
                "ClearConnection completed while a repoint was paused mid-construction; " +
                "it must take the same lock so the in-flight publish cannot land after the clear.");
            // After the clear, a fresh poll reconstructs and serves B's data.
            Assert.Equal("value-B", await svc.GetConfigValueAsync("marker"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }
}
