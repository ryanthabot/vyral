using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Models;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Profiles;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #257: <see cref="WebServerService.StartAsync"/> installs a static
/// <see cref="AudioWebSocketBroadcaster.BroadcastAsync"/> delegate capturing
/// the per-instance audio-client set, but <see cref="WebServerService.StopAsync"/>
/// only reset the client counter (<c>ResetClientCount</c>) and never cleared
/// the delegate. After stop, <c>SoundService</c> still saw a non-null delegate
/// and awaited the stale closure (sending to sockets of the disposed app
/// instance, faulting/logging per sound event) instead of taking the clean
/// "No AudioWebSocketBroadcaster available" warning path, and the captured
/// dictionary kept dead socket references alive until the next start.
///
/// Pins: stop clears the delegate; a restart installs a fresh one bound to
/// the new client set; and after stop, <see cref="SoundService"/> playback
/// takes the null-delegate warning path with no error.
///
/// Runs in the existing <see cref="SoundServiceBroadcasterCollectionDefinition"/>
/// (DisableParallelization) because the broadcaster slot is process-wide
/// static state shared with <c>SoundServicePathTraversalTests</c> and the
/// real-server <c>WebServerService</c> harnesses in other collections.
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue257WebServerBroadcasterStopTests
{
    [Fact]
    public async Task StopAsync_ClearsBroadcastAsyncDelegate()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness();
        try
        {
            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0");

            // Start installs the broadcast delegate (capturing this instance's
            // audioClients set) — this half is the documented contract.
            Assert.NotNull(AudioWebSocketBroadcaster.BroadcastAsync);

            await harness.Server.StopAsync();

            // Issue #257 pin: after stop the delegate must be cleared so
            // SoundService takes its null branch instead of awaiting the
            // stale closure over the disposed app instance's client set.
            Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);
        }
        finally
        {
            await harness.DisposeAsync();
            // No parallel collection can be running (DisableParallelization),
            // so restoring the pre-test slot value is safe even on failure.
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
        }
    }

    [Fact]
    public async Task Restart_ReinstallsBroadcastAsyncDelegate_AndStopClearsItAgain()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness();
        try
        {
            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0 (first start)");
            var firstBroadcast = AudioWebSocketBroadcaster.BroadcastAsync;
            Assert.NotNull(firstBroadcast);

            await harness.Server.StopAsync();
            Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);

            // The next successful start re-installs a working delegate bound
            // to the new audioClients set (a fresh closure, not the stale one).
            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to restart on ephemeral port 0");
            var secondBroadcast = AudioWebSocketBroadcaster.BroadcastAsync;
            Assert.NotNull(secondBroadcast);
            Assert.NotSame(firstBroadcast, secondBroadcast);

            await harness.Server.StopAsync();
            Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);
        }
        finally
        {
            await harness.DisposeAsync();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
        }
    }

    [Fact]
    public async Task SoundService_AfterWebServerStop_TakesNullBroadcastPath()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness();
        var root = Path.Combine(Path.GetTempPath(), "vyral-issue257-" + Guid.NewGuid().ToString("N"));
        var profileDir = Path.Combine(root, "profile");
        var soundsDir = Path.Combine(profileDir, "sounds");

        try
        {
            // Pre-seed one legitimate sound so the constructor's one-time
            // legacy migration stays a no-op (profile folder authoritative).
            Directory.CreateDirectory(soundsDir);
            File.WriteAllText(Path.Combine(soundsDir, "test.wav"), "fake audio bytes");

            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0");
            Assert.NotNull(AudioWebSocketBroadcaster.BroadcastAsync);

            await harness.Server.StopAsync();
            Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);

            // Streamer (local) playback off, stream (broadcast) on: playback
            // is observable purely through the broadcast branch + log.
            var data = new IntegrationWave8DataService();
            data.ConfigValues["AudioSettings"] =
                """{"StreamerSoundsEnabled":false,"StreamSoundsEnabled":true,"MasterVolume":100,"WebSocketPort":8080}""";
            var logger = new CapturingLogger257<SoundService>();
            var soundService = new SoundService(
                logger,
                data,
                new StubProfileService257(profileDir));

            await soundService.PlaySoundFileAsync("test.wav", 1f);

            // Null branch: clean warning, no stale-closure invocation and
            // no per-event error from faulting sends to disposed sockets.
            Assert.Contains(logger.Entries,
                e => e.Level == LogLevel.Warning
                     && e.Message.Contains("No AudioWebSocketBroadcaster available"));
            Assert.DoesNotContain(logger.Entries,
                e => e.Level == LogLevel.Error
                     && e.Message.Contains("Error playing sound file"));
        }
        finally
        {
            await harness.DisposeAsync();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private sealed record Harness257(WebServerService Server, EventBus Bus, ServiceProvider Provider)
    {
        public async Task DisposeAsync()
        {
            try { await Server.StopAsync(); } catch { }
            Server.Dispose();
            Bus.Dispose();
            Provider.Dispose();
        }
    }

    private static Harness257 CreateHarness()
    {
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();
        var server = new WebServerService(NullLogger<WebServerService>.Instance, provider);
        return new Harness257(server, eventBus, provider);
    }

    private sealed class CapturingLogger257<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public IReadOnlyCollection<(LogLevel Level, string Message, Exception? Exception)> Entries
            => _entries.ToArray();

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _entries.Enqueue((logLevel, formatter(state, exception), exception));

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }

    /// <summary>Profile seam pinned to a temp dir so sounds land in <c>&lt;dir&gt;/sounds</c>.</summary>
    private sealed class StubProfileService257 : IProfileService
    {
        private readonly string _profileDir;

        public StubProfileService257(string profileDir) => _profileDir = profileDir;

        public string? GetCurrentProfileName() => "test";
        public string GetProfileDataPath(string profileName) => _profileDir;
        public string GetProfileCredentialsPath(string profileName) => _profileDir;

        public Task<Profile> GetCurrentProfileAsync() => throw new NotImplementedException();
        public Task<IEnumerable<Profile>> GetProfilesAsync() => throw new NotImplementedException();
        public Task<Profile> CreateProfileAsync(string name, string? displayName = null, string? pinCode = null) => throw new NotImplementedException();
        public Task SwitchProfileAsync(string name, string? pinCode = null) => throw new NotImplementedException();
        public Task DeleteProfileAsync(string name) => throw new NotImplementedException();
        public Task<bool> ValidatePinAsync(string profileName, string pinCode) => throw new NotImplementedException();
        public Task UpdateProfilePinAsync(string profileName, string? currentPin, string? newPin) => throw new NotImplementedException();
        public Task UpdateProfileAsync(Profile profile) => throw new NotImplementedException();
        public Task<string> ExportProfileAsync(string profileName, string destinationPath) => throw new NotImplementedException();
        public Task<Profile> ImportProfileAsync(string zipPath) => throw new NotImplementedException();
    }
}
