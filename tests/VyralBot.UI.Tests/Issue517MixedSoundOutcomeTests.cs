using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Models;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.Profiles;
using VyralBot.UI.Services;
using VyralBot.UI.Services.VyralDeck;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Pin test for issue #517 (held follow-up from the PR #511/#490 review):
/// the mixed sound outcome was the one unpinned case — the local
/// MediaPlayer leg fails (MediaFailed/exception before playback starts)
/// but the stream broadcast leg succeeds. Per #459/#490 semantics,
/// <see cref="SoundService.PlaySoundFileAsync"/> must still return true
/// ("at least one enabled output actually played"), the success log line
/// must fire exactly once, and the deck SoundPlay action must map that
/// true onto Ok=true. The inverse (all legs fail =&gt; false) is already
/// pinned streamer-only by Issue490SoundHonestyTests and stream-only
/// without a broadcaster by Issue459DeckSoundAlertHonestyTests.
///
/// Runs in the DisableParallelization broadcaster collection (it owns
/// the process-wide <see cref="AudioWebSocketBroadcaster.BroadcastAsync"/>
/// slot, same rule as the #459/#490 suites).
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue517MixedSoundOutcomeTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "vyral-issue517-" + Guid.NewGuid().ToString("N"));
    private readonly string _profileDir;
    private readonly string _soundsDir;
    private readonly List<string> _broadcasts = new();
    private readonly Func<string, Task> _captureBroadcast;
    private readonly Func<string, Task>? _previousBroadcaster;

    public Issue517MixedSoundOutcomeTests()
    {
        _profileDir = Path.Combine(_root, "profile");
        _soundsDir = Path.Combine(_profileDir, "sounds");
        Directory.CreateDirectory(_soundsDir);

        // Garbage bytes with a .wav name: exists, but no decodable audio,
        // so a real MediaPlayer start must fail (MediaFailed/exception) —
        // the same faulting local leg Issue490 pins streamer-only.
        File.WriteAllText(Path.Combine(_soundsDir, "seed.wav"), "seed");

        _previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        _captureBroadcast = json =>
        {
            lock (_broadcasts) _broadcasts.Add(json);
            return Task.CompletedTask;
        };
        AudioWebSocketBroadcaster.BroadcastAsync = _captureBroadcast;
    }

    public void Dispose()
    {
        if (ReferenceEquals(AudioWebSocketBroadcaster.BroadcastAsync, _captureBroadcast))
        {
            AudioWebSocketBroadcaster.BroadcastAsync = _previousBroadcaster;
        }

        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task PlaySoundFileAsync_LocalFaultAndStreamBroadcastSuccess_ReturnsTrueAndLogsSuccessOnce()
    {
        var logger = new CapturingLogger517<SoundService>();
        // Both outputs enabled: local leg will fault, stream leg broadcasts.
        var svc = CreateSoundService(streamerEnabled: true, streamEnabled: true, logger);

        var played = await svc.PlaySoundFileAsync("seed.wav", 1f);

        Assert.True(played,
            "Local leg failed but the stream broadcast was dispatched, so at least one enabled output played and the overall result must be true (#459/#490)");
        Assert.Single(_broadcasts);
        Assert.Contains("seed.wav", _broadcasts[0], StringComparison.Ordinal);

        // Non-vacuous: the local leg really did fault, it did not silently
        // succeed (which would make the true above meaningless as a pin).
        Assert.Contains(logger.Entries,
            e => e.Message.Contains("Local playback failed", StringComparison.Ordinal)
                 || e.Message.Contains("Error playing local sound", StringComparison.Ordinal));

        // Success logged exactly once for the mixed outcome.
        Assert.Equal(1, logger.Entries.Count(
            e => e.Message.Contains("Played sound", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task SoundPlay_LocalFaultAndStreamBroadcastSuccess_ReportsDeckSuccess()
    {
        // Deck consumer of the same mixed outcome: PlaySoundFileAsync true
        // (stream leg) must map to Ok=true, not be dragged down by the
        // faulting local leg.
        var svc = CreateSoundService(streamerEnabled: true, streamEnabled: true,
            new CapturingLogger517<SoundService>());
        var executor = CreateExecutor(svc);

        var result = await executor.ExecuteAsync(SoundButton("seed.wav"));

        Assert.True(result.Ok,
            $"Mixed outcome (local fault + broadcast success) must report deck success, got: '{result.Message}'");
        Assert.Single(_broadcasts);
    }

    // ===== harness =====

    private SoundService CreateSoundService(bool streamerEnabled, bool streamEnabled, ILogger<SoundService> logger)
    {
        var data = new IntegrationWave8DataService();
        data.ConfigValues["AudioSettings"] =
            $$"""{"StreamerSoundsEnabled":{{(streamerEnabled ? "true" : "false")}},"StreamSoundsEnabled":{{(streamEnabled ? "true" : "false")}},"MasterVolume":100,"WebSocketPort":8080}""";
        return new SoundService(logger, data, new FakeProfileService517(_profileDir));
    }

    private DeckActionExecutor CreateExecutor(ISoundService sounds)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ISoundService>(sounds);
        services.AddSingleton<IAlertService>(new FakeAlertService517());
        var provider = services.BuildServiceProvider();
        return new DeckActionExecutor(
            provider,
            NullLogger<DeckActionExecutor>.Instance,
            new ObsRemoteBridge(NullLogger<ObsRemoteBridge>.Instance));
    }

    private static DeckButton SoundButton(string fileName) => new()
    {
        Label = "Play sound",
        ActionType = DeckActionType.SoundPlay,
        Param1 = fileName,
        Param2 = "1",
    };

    private sealed class FakeAlertService517 : IAlertService
    {
        public Task ShowAlertAsync(string title, string username, string? message = null, string? imageUrl = null,
            VyralBot.UI.Views.AlertAnimation animation = VyralBot.UI.Views.AlertAnimation.SlideInFromTop,
            VyralBot.UI.Views.AlertPosition position = VyralBot.UI.Views.AlertPosition.TopCenter,
            int durationSeconds = 5, bool applySettings = true) => Task.CompletedTask;

        public Task<bool> TryShowAlertAsync(string title, string username, string? message = null, string? imageUrl = null,
            VyralBot.UI.Views.AlertAnimation animation = VyralBot.UI.Views.AlertAnimation.SlideInFromTop,
            VyralBot.UI.Views.AlertPosition position = VyralBot.UI.Views.AlertPosition.TopCenter,
            int durationSeconds = 5, bool applySettings = true) => Task.FromResult(true);

        public Task HideCurrentAlertAsync() => Task.CompletedTask;
        public bool IsAlertVisible => false;
        public Task<AlertSettings> GetAlertSettingsAsync() => Task.FromResult(new AlertSettings());
        public Task SaveAlertSettingsAsync(AlertSettings settings) => Task.CompletedTask;
    }

    private sealed class FakeProfileService517(string profileDir) : IProfileService
    {
        public string? GetCurrentProfileName() => "test";
        public string GetProfileDataPath(string profileName) => profileDir;
        public string GetProfileCredentialsPath(string profileName) => profileDir;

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

    private sealed class CapturingLogger517<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public IReadOnlyCollection<(LogLevel Level, string Message, Exception? Exception)> Entries
            => _entries.ToArray();

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _entries.Enqueue((logLevel, formatter(state, exception), exception));

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }
}
