using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Models;
using VyralBot.Core.Services.Chat;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Profiles;
using VyralBot.Data.Entities;
using VyralBot.UI.ViewModels;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #470 (#457/#468 follow-up): the service-level fix for deleting the
/// current profile (synchronous <see cref="IProfileSwitchCacheRegistry"/>
/// invalidation + <see cref="ProfileSwitchedEvent"/> with an empty successor)
/// was verified only by calling <see cref="ProfileService.DeleteProfileAsync"/>
/// directly. These tests drive the same deletion through the ViewModel
/// command paths users actually click — Settings →
/// <c>RequestDeleteProfileCommand</c>/<c>ConfirmDeleteCommand</c> and the
/// profile selector's <c>DeleteProfileCommand</c> — against a real isolated
/// <see cref="ProfileService"/>, and pin the downstream contract: caches
/// invalidated before the event, empty-successor event, no stale
/// deleted-profile data from a generation-guarded cache, and MainViewModel
/// title/teardown behaviour for the no-successor case.
///
/// Harness gaps noted honestly:
/// * The selector VM confirms via a static <c>MessageBox.Show</c> modal,
///   which no headless test can answer — see <c>ConfirmDeleteOverride</c>
///   seam usage in the selector command test.
/// * MainViewModel's full <c>ProfileSwitchedEvent</c> handler needs a WPF
///   Dispatcher plus the whole DI graph (ChatViewModel.InitializeAsync etc.),
///   so teardown is pinned by a source-order test plus a behavioural title
///   test rather than by driving the handler end-to-end.
/// </summary>
public class Issue470DeleteCurrentProfileViewModelPathTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "vyral-delete-current470-" + Guid.NewGuid().ToString("N"));
    private readonly string _profilesRoot;
    private readonly string _currentProfilePath;

    public Issue470DeleteCurrentProfileViewModelPathTests()
    {
        _profilesRoot = Path.Combine(_root, "profiles");
        _currentProfilePath = Path.Combine(_root, "current_profile.txt");
        WriteProfileDir("profile-a", "Alpha", lastUsedDaysAgo: 0);
        WriteProfileDir("profile-b", "Beta", lastUsedDaysAgo: 1);
        File.WriteAllText(_currentProfilePath, "profile-a");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // ── Settings path: RequestDeleteProfile guard ──────────────────────

    [Fact]
    public void Settings_RequestDelete_SameInstanceAsCurrent_IsRefused()
    {
        var (vm, liveA, _) = CreateSettingsVmWithProfiles();

        vm.RequestDeleteProfileCommand.Execute(liveA);

        Assert.Equal("Cannot delete the currently active profile.", vm.StatusMessage);
        Assert.False(vm.ShowDeleteConfirmation);
        Assert.True(Directory.Exists(Path.Combine(_profilesRoot, "profile-a")));
    }

    [Fact]
    public void Settings_RequestDelete_DifferentInstanceSameNameAsCurrent_IsRefused()
    {
        // LoadProfilesAsync normally hands the XAML the very instance stored
        // in CurrentProfile, but nothing in the type system guarantees that:
        // a refreshed list (new deserialized Profile objects) with a stale
        // CurrentProfile reference would make a reference-equality guard
        // wave the delete through. The guard must be by profile NAME.
        var (vm, _, _) = CreateSettingsVmWithProfiles();
        var sameNameOtherInstance = new Profile { Name = "profile-a", DisplayName = "Alpha" };

        vm.RequestDeleteProfileCommand.Execute(sameNameOtherInstance);

        Assert.Equal("Cannot delete the currently active profile.", vm.StatusMessage);
        Assert.False(vm.ShowDeleteConfirmation);
        Assert.True(Directory.Exists(Path.Combine(_profilesRoot, "profile-a")));
    }

    // ── Settings path: ConfirmDelete execution ─────────────────────────

    [Fact]
    public async Task Settings_ConfirmDelete_CurrentProfile_InvalidatesPublishesReloadsNoStale_AndClearsCurrent()
    {
        var order = new List<string>();
        var registry = new ProfileSwitchCacheRegistry();
        var invalidations = 0;
        registry.Register(() =>
        {
            Interlocked.Increment(ref invalidations);
            lock (order) order.Add("invalidate");
        });

        // Generation-guarded cache primed with the deleted profile's row; the
        // bus never delivers, so only the synchronous registry seam (driven
        // here through the Settings confirm command) can drop it.
        var chatData = new MutableChatData470(
            new[] { new ChatEventSetting { Platform = "Twitch", EventType = "Follow", AutoReplyMessage = "A" } });
        var chatSvc = new ChatEventSettingsService(
            chatData, NullLogger<ChatEventSettingsService>.Instance, new DroppingBus470(), registry);
        Assert.Equal("A", (await chatSvc.GetSettingAsync("Twitch", "Follow"))?.AutoReplyMessage);
        chatData.Stored =
            new[] { new ChatEventSetting { Platform = "Twitch", EventType = "Follow", AutoReplyMessage = "B" } };

        var bus = new CapturingBus470(order);
        var profileService = CreateIsolatedProfileService(bus, registry);
        var (vm, liveA, _) = CreateSettingsVmWithProfiles(profileService);

        // Arm the confirm dialog exactly as RequestDeleteProfile would for a
        // profile it let through (the same-instance guard is pinned above;
        // this test exercises the confirm execution path itself).
        SetField(vm, "_profileToDelete", liveA);
        vm.ShowDeleteConfirmation = true;

        vm.ConfirmDeleteCommand.Execute(null);

        await WaitUntilAsync(() =>
        {
            try { return !vm.Profiles.Any(p => p.Name == "profile-a"); }
            catch (InvalidOperationException) { return false; }
        });

        Assert.False(Directory.Exists(Path.Combine(_profilesRoot, "profile-a")));
        Assert.False(File.Exists(_currentProfilePath));
        Assert.Equal(1, invalidations);

        var evt = Assert.IsType<ProfileSwitchedEvent>(Assert.Single(bus.Published));
        Assert.Equal("profile-a", evt.OldProfileName);
        Assert.True(string.IsNullOrEmpty(evt.NewProfileName),
            $"NewProfileName should be empty after deleting the current profile, got '{evt.NewProfileName}'");
        Assert.NotEqual(evt.OldProfileName, evt.NewProfileName);
        lock (order)
        {
            Assert.Equal(new[] { "invalidate", "publish" }, order);
        }

        // No stale deleted-profile data: the generation-guarded cache dropped
        // synchronously inside the confirm path, so the next read reloads.
        Assert.Equal("B", (await chatSvc.GetSettingAsync("Twitch", "Follow"))?.AutoReplyMessage);
        Assert.True(chatData.ChatEventReads >= 2,
            $"expected a post-delete re-read, reads={chatData.ChatEventReads}");

        // The Settings VM must not keep presenting the deleted profile as
        // the current one.
        Assert.Null(vm.CurrentProfile);
    }

    [Fact]
    public async Task Settings_RequestAndConfirmDelete_NonCurrent_DeletesWithoutInvalidationOrEvent()
    {
        var registry = new ProfileSwitchCacheRegistry();
        var invalidations = 0;
        registry.Register(() => Interlocked.Increment(ref invalidations));
        var bus = new CapturingBus470(new List<string>());
        var profileService = CreateIsolatedProfileService(bus, registry);
        var (vm, liveA, liveB) = CreateSettingsVmWithProfiles(profileService);

        vm.RequestDeleteProfileCommand.Execute(liveB);
        Assert.True(vm.ShowDeleteConfirmation);

        vm.ConfirmDeleteCommand.Execute(null);

        await WaitUntilAsync(() =>
        {
            try { return !vm.Profiles.Any(p => p.Name == "profile-b"); }
            catch (InvalidOperationException) { return false; }
        });

        Assert.False(Directory.Exists(Path.Combine(_profilesRoot, "profile-b")));
        Assert.Equal("profile-a", File.ReadAllText(_currentProfilePath).Trim());
        Assert.Equal(0, invalidations);
        Assert.Empty(bus.Published);
        Assert.Same(liveA, vm.CurrentProfile);
    }

    // ── Profile selector path: guard ───────────────────────────────────

    [Fact]
    public async Task Selector_LoadProfiles_AndCanDelete_GuardRequiresMoreThanOneProfile()
    {
        var bus = new CapturingBus470(new List<string>());
        var profileService = CreateIsolatedProfileService(bus, new ProfileSwitchCacheRegistry());
        var vm = new ProfileSelectorViewModel(
            profileService, NullLogger<ProfileSelectorViewModel>.Instance);

        await vm.LoadProfilesAsync();

        Assert.Equal(2, vm.Profiles.Count);
        // Auto-selects the most recently used profile (profile-a).
        Assert.Equal("profile-a", vm.SelectedProfile?.Name);
        // Deleting the CURRENT profile is allowed here (unlike Settings):
        // the guard is only "more than one profile exists".
        Assert.True(vm.DeleteProfileCommand.CanExecute(vm.Profiles.Single(p => p.Name == "profile-a")));

        vm.Profiles.Remove(vm.Profiles.Single(p => p.Name == "profile-b"));
        Assert.False(vm.DeleteProfileCommand.CanExecute(vm.Profiles.Single(p => p.Name == "profile-a")));
    }

    [Fact]
    public async Task Selector_DeleteCurrentProfile_ThroughCommand_InvalidatesPublishesAndSelectsSurvivor()
    {
        var order = new List<string>();
        var registry = new ProfileSwitchCacheRegistry();
        var invalidations = 0;
        registry.Register(() =>
        {
            Interlocked.Increment(ref invalidations);
            lock (order) order.Add("invalidate");
        });
        var bus = new CapturingBus470(order);
        var profileService = CreateIsolatedProfileService(bus, registry);
        var vm = new ProfileSelectorViewModel(
            profileService, NullLogger<ProfileSelectorViewModel>.Instance);
        await vm.LoadProfilesAsync();

        // The production confirmation is a modal MessageBox, which no
        // headless test can answer; the internal seam stands in for the
        // user clicking Yes (issue #470).
        var confirmNames = new List<string>();
        vm.ConfirmDeleteOverride = name =>
        {
            confirmNames.Add(name);
            return true;
        };

        var current = vm.Profiles.Single(p => p.Name == "profile-a");
        vm.DeleteProfileCommand.Execute(current);

        await WaitUntilAsync(() =>
        {
            try { return !vm.Profiles.Any(p => p.Name == "profile-a"); }
            catch (InvalidOperationException) { return false; }
        });

        Assert.Equal(new[] { "Alpha" }, confirmNames);
        Assert.False(Directory.Exists(Path.Combine(_profilesRoot, "profile-a")));
        Assert.False(File.Exists(_currentProfilePath));
        Assert.Equal(1, invalidations);

        var evt = Assert.IsType<ProfileSwitchedEvent>(Assert.Single(bus.Published));
        Assert.Equal("profile-a", evt.OldProfileName);
        Assert.True(string.IsNullOrEmpty(evt.NewProfileName),
            $"NewProfileName should be empty after deleting the current profile, got '{evt.NewProfileName}'");
        lock (order)
        {
            Assert.Equal(new[] { "invalidate", "publish" }, order);
        }

        // Selector state stays consistent: the deleted profile is gone from
        // the list and the survivor becomes the selection.
        Assert.Single(vm.Profiles);
        Assert.Equal("profile-b", vm.SelectedProfile?.Name);
    }

    [Fact]
    public async Task Selector_DeleteProfile_DeclinedConfirmation_ChangesNothing()
    {
        var registry = new ProfileSwitchCacheRegistry();
        var invalidations = 0;
        registry.Register(() => Interlocked.Increment(ref invalidations));
        var bus = new CapturingBus470(new List<string>());
        var profileService = CreateIsolatedProfileService(bus, registry);
        var vm = new ProfileSelectorViewModel(
            profileService, NullLogger<ProfileSelectorViewModel>.Instance);
        await vm.LoadProfilesAsync();

        var confirmAsked = false;
        vm.ConfirmDeleteOverride = _ =>
        {
            confirmAsked = true;
            return false;
        };
        var current = vm.Profiles.Single(p => p.Name == "profile-a");

        vm.DeleteProfileCommand.Execute(current);

        // The declined-confirm return happens before the handler's first
        // await, so by the time Execute returns the decision is already
        // made (sentinel check, no fixed wait — see FixedDelay300GuardTests).
        Assert.True(confirmAsked, "confirm seam was not invoked synchronously");

        Assert.Equal(2, vm.Profiles.Count);
        Assert.True(Directory.Exists(Path.Combine(_profilesRoot, "profile-a")));
        Assert.Equal("profile-a", File.ReadAllText(_currentProfilePath).Trim());
        Assert.Equal(0, invalidations);
        Assert.Empty(bus.Published);
    }

    // ── MainViewModel: title + teardown branch ─────────────────────────

    [Fact]
    public async Task MainViewModel_UpdateTitle_AfterDeletingCurrentProfile_FallsBackToPlainVyral()
    {
        var bus = new CapturingBus470(new List<string>());
        var profileService = CreateIsolatedProfileService(bus, new ProfileSwitchCacheRegistry());
        var vm = CreateMainVmShell(profileService);

        await InvokeUpdateTitleAsync(vm);
        Assert.Equal("Vyral (Alpha)", vm.Title);

        await profileService.DeleteProfileAsync("profile-a");

        // GetCurrentProfileAsync returns null! with no current profile; the
        // title must degrade to plain "Vyral", never naming the deleted one.
        await InvokeUpdateTitleAsync(vm);
        Assert.Equal("Vyral", vm.Title);
    }

    [Fact]
    public void MainViewModel_ProfileSwitchedHandler_EmptySuccessorTakesTeardownBranch()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        var path = Path.Combine(root, "VyralBot/src/VyralBot.UI/ViewModels/MainViewModel.cs");
        var source = File.ReadAllText(path);

        var subscribeIdx = source.IndexOf("Subscribe<ProfileSwitchedEvent>", StringComparison.Ordinal);
        Assert.True(subscribeIdx >= 0, "ProfileSwitchedEvent subscription not found");

        // The ONLY skip-teardown path is Old == New (re-selecting the same
        // profile in the selector). Delete-current publishes Old=<deleted>,
        // New="" — unequal, so it must fall into the teardown branch...
        var sameIdx = source.IndexOf("e.OldProfileName == e.NewProfileName", subscribeIdx, StringComparison.Ordinal);
        var updateTitleIdx = source.IndexOf("await UpdateTitleAsync();", subscribeIdx, StringComparison.Ordinal);
        var disconnectIdx = source.IndexOf("await DisconnectAllPlatformsAsync();", subscribeIdx, StringComparison.Ordinal);
        var cleanupIdx = source.IndexOf("_chatViewModel.Cleanup();", subscribeIdx, StringComparison.Ordinal);
        var disposeSettingsIdx = source.IndexOf("_settingsScope?.Dispose();", subscribeIdx, StringComparison.Ordinal);
        var reloadIdx = source.IndexOf("await OnProfileLoadedAsync();", disconnectIdx, StringComparison.Ordinal);

        Assert.True(sameIdx >= 0 && updateTitleIdx > sameIdx, "same-profile check must precede teardown");
        // ...whose same-profile branch returns right after re-initializing,
        // before any teardown call:
        var sameBranchReturn = source.IndexOf("return;", sameIdx, StringComparison.Ordinal);
        Assert.True(sameBranchReturn >= 0 && sameBranchReturn < updateTitleIdx,
            "same-profile branch must return before the teardown sequence");
        // ...and the teardown sequence itself runs in order.
        Assert.True(disconnectIdx > updateTitleIdx, "title update must precede platform disconnect");
        Assert.True(cleanupIdx > disconnectIdx, "chat cleanup must follow disconnect");
        Assert.True(disposeSettingsIdx > cleanupIdx, "scope disposal must follow chat cleanup");
        Assert.True(reloadIdx > disposeSettingsIdx, "profile (re)load must follow scope disposal");
    }

    // ── Helpers ────────────────────────────────────────────────────────

    private void WriteProfileDir(string name, string displayName, int lastUsedDaysAgo)
    {
        var dir = Path.Combine(_profilesRoot, name);
        Directory.CreateDirectory(dir);
        var profile = new Profile
        {
            Name = name,
            DisplayName = displayName,
            CreatedAt = DateTime.UtcNow.AddDays(-30),
            LastUsedAt = DateTime.UtcNow.AddDays(-lastUsedDaysAgo),
        };
        File.WriteAllText(
            Path.Combine(dir, "profile.json"),
            JsonSerializer.Serialize(profile));
    }

    private ProfileService CreateIsolatedProfileService(IEventBus bus, IProfileSwitchCacheRegistry registry)
    {
        var svc = (ProfileService)RuntimeHelpers.GetUninitializedObject(typeof(ProfileService));
        SetField(svc, "_logger", NullLogger<ProfileService>.Instance);
        SetField(svc, "_profilesRootPath", _profilesRoot);
        SetField(svc, "_currentProfilePath", _currentProfilePath);
        SetField(svc, "_eventBus", bus);
        SetField(svc, "_switchCacheRegistry", registry);
        return svc;
    }

    private (SettingsViewModel Vm, Profile LiveA, Profile LiveB) CreateSettingsVmWithProfiles(
        ProfileService? profileService = null)
    {
        profileService ??= CreateIsolatedProfileService(
            new CapturingBus470(new List<string>()), new ProfileSwitchCacheRegistry());

        var vm = (SettingsViewModel)RuntimeHelpers.GetUninitializedObject(typeof(SettingsViewModel));
        SetField(vm, "_logger", NullLogger<SettingsViewModel>.Instance);
        SetField(vm, "_profileService", profileService);
        // A plain (non-ProfileAware) data service: ConfirmDeleteAsync only
        // calls ClearConnection() when the service is ProfileAwareDataService.
        SetField(vm, "_dataService", new Wave2TestDataService());

        var liveA = new Profile
        {
            Name = "profile-a", DisplayName = "Alpha", LastUsedAt = DateTime.UtcNow,
        };
        var liveB = new Profile
        {
            Name = "profile-b", DisplayName = "Beta", LastUsedAt = DateTime.UtcNow.AddDays(-1),
        };
        // Mirror LoadProfilesAsync: CurrentProfile is the same list instance.
        vm.Profiles = new ObservableCollection<Profile> { liveA, liveB };
        vm.CurrentProfile = liveA;
        return (vm, liveA, liveB);
    }

    private static MainViewModel CreateMainVmShell(IProfileService profileService)
    {
        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        SetField(vm, "_logger", NullLogger<MainViewModel>.Instance);
        SetField(vm, "_profileService", profileService);
        vm.Title = "Vyral";
        return vm;
    }

    private static async Task InvokeUpdateTitleAsync(MainViewModel vm)
    {
        var method = typeof(MainViewModel).GetMethod(
            "UpdateTitleAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("MainViewModel.UpdateTitleAsync moved — update the #470 tests");
        await (Task)method.Invoke(vm, null)!;
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{target.GetType().Name}.{name} moved — update the #470 tests");
        field.SetValue(target, value);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        Assert.True(condition(), "condition was not met within the timeout");
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, "VyralBot/src/VyralBot.UI/ViewModels/MainViewModel.cs");
                if (File.Exists(candidate))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return null;
    }

    private sealed class CapturingBus470 : IEventBus
    {
        private readonly List<string> _order;

        public CapturingBus470(List<string> order) => _order = order;

        public List<IEvent> Published { get; } = new();

        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            lock (_order) _order.Add("publish");
            Published.Add(@event);
            return Task.CompletedTask;
        }

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
            => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }

        public int SubscriptionCount => 0;
    }

    /// <summary>Bus whose Publish never dispatches (saturated/DropOldest stand-in).</summary>
    private sealed class DroppingBus470 : IEventBus
    {
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent => Task.CompletedTask;

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }
        public int SubscriptionCount => 0;
    }

    /// <summary>IDataService serving a mutable chat-event row set, counting reads.</summary>
    private sealed class MutableChatData470 : Wave2TestDataService
    {
        public MutableChatData470(IEnumerable<ChatEventSetting> stored) => Stored = stored;

        public IEnumerable<ChatEventSetting> Stored { get; set; }
        public int ChatEventReads { get; private set; }

        public override Task<IEnumerable<ChatEventSetting>> GetAllChatEventSettingsAsync(string? platform = null)
        {
            ChatEventReads++;
            return Task.FromResult(Stored);
        }
    }
}
