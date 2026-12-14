using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Models;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Profiles;
using VyralBot.UI.ViewModels;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #491 (#487 follow-up from #470): <c>ShowChangePinDialogForProfile</c>
/// compared the clicked profile to <c>CurrentProfile</c> by reference
/// (<c>profile != CurrentProfile</c>). After a profile reload/repoint the
/// list can hold a fresh instance for the still-current profile, so the
/// reference guard wrongly refuses the PIN dialog for the active profile
/// (and, symmetrically, identity-based collection removal in the delete
/// confirm path can miss the list entry). The guard — and the neighbouring
/// removal — must be by profile NAME, same pattern as
/// <c>RequestDeleteProfile</c> (#470).
/// </summary>
public class Issue491ShowChangePinStaleInstanceTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "vyral-pin491-" + Guid.NewGuid().ToString("N"));
    private readonly string _profilesRoot;
    private readonly string _currentProfilePath;

    public Issue491ShowChangePinStaleInstanceTests()
    {
        _profilesRoot = Path.Combine(_root, "profiles");
        _currentProfilePath = Path.Combine(_root, "current_profile.txt");
        WriteProfileDir("profile-a", "Alpha");
        WriteProfileDir("profile-b", "Beta");
        File.WriteAllText(_currentProfilePath, "profile-a");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void ShowChangePin_SameInstanceAsCurrent_IsAllowed()
    {
        var (vm, liveA, _) = CreateSettingsVm();

        vm.ShowChangePinDialogForProfileCommand.Execute(liveA);

        Assert.True(vm.ShowChangePinDialog);
        Assert.Null(vm.StatusMessage);
    }

    [Fact]
    public void ShowChangePin_DifferentInstanceSameNameAsCurrent_IsAllowed()
    {
        // The #491 bug: a stale-but-equal-name instance of the current
        // profile must be treated as current, exactly like the live one.
        var (vm, _, _) = CreateSettingsVm();
        var staleA = new Profile { Name = "profile-a", DisplayName = "Alpha" };

        vm.ShowChangePinDialogForProfileCommand.Execute(staleA);

        Assert.True(vm.ShowChangePinDialog,
            $"expected PIN dialog for stale-but-current instance, got StatusMessage='{vm.StatusMessage}'");
        Assert.Null(vm.StatusMessage);
    }

    [Fact]
    public void ShowChangePin_NonCurrentProfile_IsRefused()
    {
        var (vm, _, liveB) = CreateSettingsVm();

        vm.ShowChangePinDialogForProfileCommand.Execute(liveB);

        Assert.False(vm.ShowChangePinDialog);
        Assert.Equal("You can only change the PIN for the currently active profile.", vm.StatusMessage);
    }

    [Fact]
    public void ShowChangePin_NoCurrentProfile_IsRefused()
    {
        var (vm, liveA, _) = CreateSettingsVm();
        vm.CurrentProfile = null;

        vm.ShowChangePinDialogForProfileCommand.Execute(liveA);

        Assert.False(vm.ShowChangePinDialog);
        Assert.Equal("You can only change the PIN for the currently active profile.", vm.StatusMessage);
    }

    [Fact]
    public async Task ConfirmDelete_StaleInstance_RemovesMatchingNameFromProfiles()
    {
        // Neighbouring same-pattern site: Profiles.Remove(deletedProfile)
        // is reference equality for Profile (no Equals override). If the
        // profile-to-delete is a stale-but-equal-name instance, the row
        // must still leave the list after the on-disk delete succeeds.
        var bus = new CapturingBus491();
        var profileService = CreateIsolatedProfileService(bus);
        var (vm, _, _) = CreateSettingsVm(profileService);
        var staleB = new Profile { Name = "profile-b", DisplayName = "Beta" };

        SetField(vm, "_profileToDelete", staleB);
        vm.ShowDeleteConfirmation = true;

        vm.ConfirmDeleteCommand.Execute(null);

        await WaitUntilAsync(() => !Directory.Exists(Path.Combine(_profilesRoot, "profile-b")));
        // Give the synchronous post-delete list removal its chance; it runs
        // immediately after DeleteProfileAsync on the same continuation.
        await WaitUntilAsync(() => !vm.Profiles.Any(p => p.Name == "profile-b"), timeoutMs: 3000);
        Assert.DoesNotContain(vm.Profiles, p => p.Name == "profile-b");
        Assert.Contains(vm.Profiles, p => p.Name == "profile-a");
    }

    // ── Helpers ────────────────────────────────────────────────────────

    private void WriteProfileDir(string name, string displayName)
    {
        var dir = Path.Combine(_profilesRoot, name);
        Directory.CreateDirectory(dir);
        var profile = new Profile
        {
            Name = name,
            DisplayName = displayName,
            CreatedAt = DateTime.UtcNow.AddDays(-30),
            LastUsedAt = DateTime.UtcNow,
        };
        File.WriteAllText(Path.Combine(dir, "profile.json"), JsonSerializer.Serialize(profile));
    }

    private ProfileService CreateIsolatedProfileService(IEventBus bus)
    {
        var svc = (ProfileService)RuntimeHelpers.GetUninitializedObject(typeof(ProfileService));
        SetField(svc, "_logger", NullLogger<ProfileService>.Instance);
        SetField(svc, "_profilesRootPath", _profilesRoot);
        SetField(svc, "_currentProfilePath", _currentProfilePath);
        SetField(svc, "_eventBus", bus);
        SetField(svc, "_switchCacheRegistry", new ProfileSwitchCacheRegistry());
        return svc;
    }

    private (SettingsViewModel Vm, Profile LiveA, Profile LiveB) CreateSettingsVm(
        ProfileService? profileService = null)
    {
        profileService ??= CreateIsolatedProfileService(new CapturingBus491());

        var vm = (SettingsViewModel)RuntimeHelpers.GetUninitializedObject(typeof(SettingsViewModel));
        SetField(vm, "_logger", NullLogger<SettingsViewModel>.Instance);
        SetField(vm, "_profileService", profileService);
        SetField(vm, "_dataService", new Wave2TestDataService());

        var liveA = new Profile { Name = "profile-a", DisplayName = "Alpha", LastUsedAt = DateTime.UtcNow };
        var liveB = new Profile { Name = "profile-b", DisplayName = "Beta", LastUsedAt = DateTime.UtcNow.AddDays(-1) };
        vm.Profiles = new ObservableCollection<Profile> { liveA, liveB };
        vm.CurrentProfile = liveA;
        return (vm, liveA, liveB);
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{target.GetType().Name}.{name} moved — update the #491 tests");
        field.SetValue(target, value);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            bool ok;
            try { ok = condition(); }
            catch (InvalidOperationException) { ok = false; }
            if (ok) return;
            await Task.Delay(25);
        }
        Assert.True(condition(), "condition was not met within the timeout");
    }

    private sealed class CapturingBus491 : IEventBus
    {
        public List<IEvent> Published { get; } = new();

        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            Published.Add(@event);
            return Task.CompletedTask;
        }

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
            => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }

        public int SubscriptionCount => 0;
    }
}
