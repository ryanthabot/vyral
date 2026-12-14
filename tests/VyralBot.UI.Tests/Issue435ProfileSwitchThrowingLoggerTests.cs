using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Profiles;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #435: <see cref="ProfileSwitchCacheRegistry.InvalidateAll"/> documents
/// "Never throws" (IProfileSwitchCacheRegistry.cs:48-52) and catches each
/// callback, but its own failure <c>LogWarning</c> was unguarded. A throwing
/// logger escapes that catch, aborting the loop (remaining callbacks never
/// run — their caches stay stale under the new profile, defeating #389) and
/// propagating into <c>ProfileService.SwitchProfileAsync</c>, which publishes
/// <see cref="ProfileSwitchedEvent"/> only after InvalidateAll returns — so
/// the switch event is skipped too. Same class as WebServer #377 / Deck #414.
/// </summary>
public class Issue435ProfileSwitchThrowingLoggerTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "vyral-profile-switch435-" + Guid.NewGuid().ToString("N"));
    private readonly string _profilesRoot;
    private readonly string _currentProfilePath;

    public Issue435ProfileSwitchThrowingLoggerTests()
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
    public void InvalidateAll_ThrowingCallbackAndThrowingLogger_DoesNotThrowAndRemainingCallbacksRun()
    {
        var logger = new ThrowingOnWarningLogger435();
        var registry = new ProfileSwitchCacheRegistry(logger);

        var before = 0;
        var after = 0;
        var last = 0;
        registry.Register(() => Interlocked.Increment(ref before));
        registry.Register(() => throw new InvalidOperationException("boom callback (test #435)"));
        registry.Register(() => Interlocked.Increment(ref after));
        registry.Register(() => Interlocked.Increment(ref last));

        // Documented contract: never throws — even when the failure log throws.
        registry.InvalidateAll();

        Assert.Equal(1, before);
        Assert.Equal(1, after);
        Assert.Equal(1, last);
        // The failure was still attempted to be logged (the guard swallows
        // the logger fault, it does not skip the attempt entirely).
        Assert.Contains(logger.Entries,
            e => e.Level == LogLevel.Warning && e.Message.Contains("callback failed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void InvalidateAll_MultipleThrowingCallbacksAndThrowingLogger_AllRemainingCallbacksRun()
    {
        var logger = new ThrowingOnWarningLogger435();
        var registry = new ProfileSwitchCacheRegistry(logger);

        var good = 0;
        registry.Register(() => throw new InvalidOperationException("boom 1 (test #435)"));
        registry.Register(() => Interlocked.Increment(ref good));
        registry.Register(() => throw new InvalidOperationException("boom 2 (test #435)"));
        registry.Register(() => Interlocked.Increment(ref good));

        registry.InvalidateAll(); // must not throw

        Assert.Equal(2, good);
    }

    [Fact]
    public async Task SwitchProfile_ThrowingCallbackAndThrowingLogger_CompletesPublishesEventAndRunsRemaining()
    {
        var registryLogger = new ThrowingOnWarningLogger435();
        var registry = new ProfileSwitchCacheRegistry(registryLogger);

        var ranAfterThrowing = 0;
        registry.Register(() => throw new InvalidOperationException("boom callback (test #435)"));
        registry.Register(() => Interlocked.Increment(ref ranAfterThrowing));

        var bus = new CapturingBus435();
        var profileService = CreateIsolatedProfileService(bus, registry);

        // SwitchProfileAsync relies on InvalidateAll's "Never throws" contract
        // and publishes ProfileSwitchedEvent only after it returns.
        await profileService.SwitchProfileAsync("profile-b");

        Assert.Equal("profile-b", File.ReadAllText(_currentProfilePath).Trim());
        Assert.Equal(1, ranAfterThrowing);
        Assert.Single(bus.Published);
        var evt = Assert.IsType<ProfileSwitchedEvent>(bus.Published[0]);
        Assert.Equal("profile-a", evt.OldProfileName);
        Assert.Equal("profile-b", evt.NewProfileName);
    }

    /// <summary>
    /// ProfileService with its storage root pointed at this test's temp dir
    /// (same isolated-construction pattern as the #389 tests).
    /// </summary>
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
            ?? throw new InvalidOperationException($"ProfileService.{name} moved — update the #435 tests");
        field.SetValue(target, value);
    }

    /// <summary>Records entries, then throws on Warning — the staged logger fault.</summary>
    private sealed class ThrowingOnWarningLogger435 : ILogger<ProfileSwitchCacheRegistry>
    {
        private readonly object _gate = new();
        private readonly List<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public IReadOnlyList<(LogLevel Level, string Message, Exception? Exception)> Entries
        {
            get { lock (_gate) return _entries.ToList(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            lock (_gate) _entries.Add((logLevel, message, exception));
            if (logLevel == LogLevel.Warning)
                throw new InvalidOperationException("throwing logger fault (test #435)");
        }
    }

    private sealed class CapturingBus435 : IEventBus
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
