using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Chat;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Profiles;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #457: <see cref="ProfileService.DeleteProfileAsync"/>, when the
/// deleted profile is the current one, deletes the directory, removes
/// current_profile.txt and nulls the cached current profile but never calls
/// <see cref="IProfileSwitchCacheRegistry.InvalidateAll"/> and never publishes
/// <see cref="ProfileSwitchedEvent"/> — unlike
/// <see cref="ProfileService.SwitchProfileAsync"/>, whose contract is that
/// invalidation must be synchronous because ProfileAwareDataService already
/// serves the new context from that instant and EventBus delivery can
/// lag/drop. Generation-guarded caches added since (#391/#395/#410/#413:
/// Currency, ChatEvent settings, SoundService dir, StreamEffects) therefore
/// keep serving the deleted profile's values until process restart/TTL, and
/// subscribers never learn the profile went away.
/// Expected fix (mirroring SwitchProfileAsync): in the deleted-is-current
/// branch, InvalidateAll() synchronously after clearing current, then publish
/// ProfileSwitchedEvent with OldProfileName=&lt;deleted&gt;, NewProfileName empty.
/// </summary>
public class Issue457DeleteCurrentProfileInvalidationTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "vyral-delete-current457-" + Guid.NewGuid().ToString("N"));
    private readonly string _profilesRoot;
    private readonly string _currentProfilePath;

    public Issue457DeleteCurrentProfileInvalidationTests()
    {
        _profilesRoot = Path.Combine(_root, "profiles");
        _currentProfilePath = Path.Combine(_root, "current_profile.txt");
        Directory.CreateDirectory(Path.Combine(_profilesRoot, "profile-a"));
        Directory.CreateDirectory(Path.Combine(_profilesRoot, "profile-b"));
        File.WriteAllText(_currentProfilePath, "profile-a");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task DeleteProfileAsync_CurrentProfile_InvalidatesSwitchCachesAndPublishesProfileSwitchedEvent()
    {
        var order = new List<string>();
        var registry = new ProfileSwitchCacheRegistry();
        var invalidations = 0;
        registry.Register(() =>
        {
            Interlocked.Increment(ref invalidations);
            lock (order) order.Add("invalidate");
        });

        var bus = new CapturingBus457(order);
        var profileService = CreateIsolatedProfileService(bus, registry);

        Assert.Equal("profile-a", File.ReadAllText(_currentProfilePath).Trim());

        await profileService.DeleteProfileAsync("profile-a");

        // Pre-existing behaviour that already works:
        Assert.False(Directory.Exists(Path.Combine(_profilesRoot, "profile-a")));
        Assert.False(File.Exists(_currentProfilePath));

        // Issue #457: synchronous switch-cache invalidation must have run...
        Assert.Equal(1, invalidations);

        // ...and a ProfileSwitchedEvent must have been published naming the
        // deleted profile as Old and no successor as New.
        Assert.Single(bus.Published);
        var evt = Assert.IsType<ProfileSwitchedEvent>(bus.Published[0]);
        Assert.Equal("profile-a", evt.OldProfileName);
        Assert.True(string.IsNullOrEmpty(evt.NewProfileName),
            $"NewProfileName should be null/empty after deleting the current profile, got '{evt.NewProfileName}'");

        // Invalidation is synchronous-before-publish (mirrors SwitchProfileAsync,
        // issue #389): caches drop on the delete thread before the queued bus
        // event can lag or be dropped.
        lock (order)
        {
            Assert.Equal(new[] { "invalidate", "publish" }, order);
        }
    }

    [Fact]
    public async Task DeleteProfileAsync_NonCurrentProfile_DoesNotInvalidateOrPublish()
    {
        var registry = new ProfileSwitchCacheRegistry();
        var invalidations = 0;
        registry.Register(() => Interlocked.Increment(ref invalidations));

        var bus = new CapturingBus457(new List<string>());
        var profileService = CreateIsolatedProfileService(bus, registry);

        await profileService.DeleteProfileAsync("profile-b");

        Assert.False(Directory.Exists(Path.Combine(_profilesRoot, "profile-b")));
        // Current profile untouched: no invalidation, no event.
        Assert.Equal("profile-a", File.ReadAllText(_currentProfilePath).Trim());
        Assert.Equal(0, invalidations);
        Assert.Empty(bus.Published);
    }

    [Fact]
    public async Task DeleteProfileAsync_CurrentProfile_GenerationGuardedChatEventCacheReloadsInsteadOfServingDeletedValues()
    {
        // Real generation-guarded cache (ChatEventSettingsService, #391/#395/#421)
        // wired to the same registry, on a bus that never delivers — only the
        // synchronous registry seam can clear it, exactly as in production
        // under EventBus saturation (DropOldest).
        var registry = new ProfileSwitchCacheRegistry();
        var data = new MutableChatEventDataService457(
            new[] { new ChatEventSetting { Platform = "Twitch", EventType = "Follow", AutoReplyMessage = "A" } });
        var chatSvc = new ChatEventSettingsService(
            data, NullLogger<ChatEventSettingsService>.Instance, new DroppingBus457(), registry);

        // Prime the cache with the (about to be deleted) profile-a row.
        Assert.Equal("A", (await chatSvc.GetSettingAsync("Twitch", "Follow"))?.AutoReplyMessage);
        Assert.Equal(1, data.ChatEventReads);

        // The data context behind the service no longer serves profile-a
        // (ProfileAwareDataService re-points the instant current is cleared):
        // the same IDataService now answers with the successor context's rows.
        data.Stored = new[] { new ChatEventSetting { Platform = "Twitch", EventType = "Follow", AutoReplyMessage = "B" } };

        var bus = new CapturingBus457(new List<string>());
        var profileService = CreateIsolatedProfileService(bus, registry);

        await profileService.DeleteProfileAsync("profile-a");

        // The cache must have been dropped synchronously by the delete, so
        // the next poll reloads instead of serving profile-a's "A" row.
        Assert.Equal("B", (await chatSvc.GetSettingAsync("Twitch", "Follow"))?.AutoReplyMessage);
        Assert.True(data.ChatEventReads >= 2,
            $"expected a post-delete re-read, reads={data.ChatEventReads}");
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

    private static void SetField(object target, string name, object? value)
    {
        var field = typeof(ProfileService).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"ProfileService.{name} moved — update the #457 tests");
        field.SetValue(target, value);
    }

    private sealed class CapturingBus457 : IEventBus
    {
        private readonly List<string> _order;

        public CapturingBus457(List<string> order) => _order = order;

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
    private sealed class DroppingBus457 : IEventBus
    {
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent => Task.CompletedTask;

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }
        public int SubscriptionCount => 0;
    }

    /// <summary>IDataService serving a mutable chat-event row set, counting reads.</summary>
    private sealed class MutableChatEventDataService457 : Wave2TestDataService
    {
        public MutableChatEventDataService457(IEnumerable<ChatEventSetting> stored) => Stored = stored;

        public IEnumerable<ChatEventSetting> Stored { get; set; }
        public int ChatEventReads { get; private set; }

        public override Task<IEnumerable<ChatEventSetting>> GetAllChatEventSettingsAsync(string? platform = null)
        {
            ChatEventReads++;
            return Task.FromResult(Stored);
        }
    }
}
