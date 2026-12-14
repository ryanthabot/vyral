using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Models;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.Profiles;
using VyralBot.UI.Services;
using VyralBot.UI.Services.VyralDeck;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Reproduction for issue #459: VyralDeck sound/alert actions report success
/// unconditionally.
///
/// <see cref="SoundService.PlaySoundFileAsync"/> returns a plain Task and
/// swallows every no-op (invalid name, missing file, both
/// StreamerSoundsEnabled/StreamSoundsEnabled off — nothing plays, yet the
/// executor still answers Ok=true "Played …"). Likewise the deck AlertShow
/// action awaits the void-ish ShowAlertAsync (which discards
/// TryShowAlertAsync's bool) and always answers Ok=true "shown" even when
/// the alert was not accepted.
///
/// These tests drive the real <see cref="DeckActionExecutor"/> against a
/// real <see cref="SoundService"/> (temp sounds library) for the sound
/// cases and a fake <see cref="IAlertService"/> whose TryShowAlertAsync
/// reports the acceptance honestly for the alert cases. The no-op cases
/// must come back Ok=false with an honest message; the valid controls must
/// stay Ok=true. Runs in the DisableParallelization broadcaster collection
/// because it owns the process-wide AudioWebSocketBroadcaster slot (same
/// rule as SoundServicePathTraversalTests, #172).
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue459DeckSoundAlertHonestyTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "vyral-issue459-" + Guid.NewGuid().ToString("N"));
    private readonly string _profileDir;
    private readonly string _soundsDir;
    private readonly List<string> _broadcasts = new();
    private readonly Func<string, Task> _captureBroadcast;
    private readonly Func<string, Task>? _previousBroadcaster;

    public Issue459DeckSoundAlertHonestyTests()
    {
        _profileDir = Path.Combine(_root, "profile");
        _soundsDir = Path.Combine(_profileDir, "sounds");
        Directory.CreateDirectory(_soundsDir);

        // Pre-seed one legitimate sound so the constructor's one-time legacy
        // migration stays a no-op, plus a victim outside the library.
        File.WriteAllText(Path.Combine(_soundsDir, "seed.wav"), "seed");
        File.WriteAllText(Path.Combine(_profileDir, "outside.wav"), "outside");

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

    private SoundService CreateSoundService(bool streamerEnabled, bool streamEnabled)
    {
        var data = new IntegrationWave8DataService();
        data.ConfigValues["AudioSettings"] =
            $$"""{"StreamerSoundsEnabled":{{(streamerEnabled ? "true" : "false")}},"StreamSoundsEnabled":{{(streamEnabled ? "true" : "false")}},"MasterVolume":100,"WebSocketPort":8080}""";
        return new SoundService(
            NullLogger<SoundService>.Instance,
            data,
            new FakeProfileService(_profileDir));
    }

    private DeckActionExecutor CreateExecutor(ISoundService sounds, IAlertService alerts)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ISoundService>(sounds);
        services.AddSingleton<IAlertService>(alerts);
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

    private static DeckButton AlertButton() => new()
    {
        Label = "Show alert",
        ActionType = DeckActionType.AlertShow,
        Param1 = "Hello",
        Param2 = "",
    };

    // ===== SoundPlay: no-ops must not report success =====

    [Fact]
    public async Task SoundPlay_MissingFile_ReportsFailure()
    {
        // Streamer off / stream on so a real play would broadcast (observable).
        var executor = CreateExecutor(CreateSoundService(streamerEnabled: false, streamEnabled: true), new FakeAlertService(tryResult: true));

        var result = await executor.ExecuteAsync(SoundButton("missing.wav"));

        Assert.False(result.Ok, $"Missing sound must not report success, got: '{result.Message}'");
        Assert.Contains("missing.wav", result.Message, StringComparison.Ordinal);
        Assert.Empty(_broadcasts);
    }

    [Fact]
    public async Task SoundPlay_InvalidTraversalName_ReportsFailure()
    {
        var executor = CreateExecutor(CreateSoundService(streamerEnabled: false, streamEnabled: true), new FakeAlertService(tryResult: true));

        var result = await executor.ExecuteAsync(SoundButton("../outside.wav"));

        Assert.False(result.Ok, $"Traversal sound name must not report success, got: '{result.Message}'");
        Assert.Empty(_broadcasts);
    }

    [Fact]
    public async Task SoundPlay_BothSoundTogglesOff_ReportsFailure()
    {
        // seed.wav exists, but with both StreamerSoundsEnabled and
        // StreamSoundsEnabled off nothing plays anywhere.
        var executor = CreateExecutor(CreateSoundService(streamerEnabled: false, streamEnabled: false), new FakeAlertService(tryResult: true));

        var result = await executor.ExecuteAsync(SoundButton("seed.wav"));

        Assert.False(result.Ok, $"Sound with both output toggles off must not report success, got: '{result.Message}'");
        Assert.Empty(_broadcasts);
    }

    [Fact]
    public async Task SoundPlay_ExistingFileWithStreamOn_ReportsSuccessAndBroadcasts()
    {
        // Control: the honest-failure fix must not turn a real play into a failure.
        var executor = CreateExecutor(CreateSoundService(streamerEnabled: false, streamEnabled: true), new FakeAlertService(tryResult: true));

        var result = await executor.ExecuteAsync(SoundButton("seed.wav"));

        Assert.True(result.Ok, $"Existing sound with stream sounds on must succeed, got: '{result.Message}'");
        Assert.Single(_broadcasts);
    }

    // ===== SoundService result contract (the seam the executor maps) =====

    [Fact]
    public async Task SoundService_PlaySoundFileAsync_WithBroadcast_ReturnsTrue()
    {
        var svc = CreateSoundService(streamerEnabled: false, streamEnabled: true);

        Assert.True(await svc.PlaySoundFileAsync("seed.wav", 1f));
        Assert.Single(_broadcasts);
    }

    [Fact]
    public async Task SoundService_PlaySoundFileAsync_StreamOnlyWithoutBroadcaster_ReturnsFalse()
    {
        // Stream-only playback with no broadcaster installed (web server
        // stopped) dispatches nowhere, so it must report not-played.
        var svc = CreateSoundService(streamerEnabled: false, streamEnabled: true);
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        try
        {
            Assert.False(await svc.PlaySoundFileAsync("seed.wav", 1f));
        }
        finally
        {
            AudioWebSocketBroadcaster.BroadcastAsync = _captureBroadcast;
        }

        Assert.Empty(_broadcasts);
    }

    // ===== AlertShow: not-accepted must not report success =====

    [Fact]
    public async Task AlertShow_NotAccepted_ReportsFailure()
    {
        // TryShowAlertAsync-false models a suppressed/failed alert (the real
        // AlertService.ShowAlertAsync completes normally in that case while
        // discarding the bool — AlertService.cs:154-163).
        var alerts = new FakeAlertService(tryResult: false);
        var executor = CreateExecutor(CreateSoundService(streamerEnabled: false, streamEnabled: true), alerts);

        var result = await executor.ExecuteAsync(AlertButton());

        Assert.False(result.Ok, $"Unaccepted alert must not report success, got: '{result.Message}'");
    }

    [Fact]
    public async Task AlertShow_Accepted_ReportsSuccess()
    {
        // Control: an accepted alert stays a success.
        var alerts = new FakeAlertService(tryResult: true);
        var executor = CreateExecutor(CreateSoundService(streamerEnabled: false, streamEnabled: true), alerts);

        var result = await executor.ExecuteAsync(AlertButton());

        Assert.True(result.Ok, $"Accepted alert must succeed, got: '{result.Message}'");
    }

    /// <summary>
    /// IAlertService fake: ShowAlertAsync completes (like the real
    /// fire-and-forget path), while TryShowAlertAsync reports the configured
    /// acceptance honestly.
    /// </summary>
    private sealed class FakeAlertService : IAlertService
    {
        private readonly bool _tryResult;

        public FakeAlertService(bool tryResult) => _tryResult = tryResult;

        public Task ShowAlertAsync(
            string title, string username, string? message = null, string? imageUrl = null,
            VyralBot.UI.Views.AlertAnimation animation = VyralBot.UI.Views.AlertAnimation.SlideInFromTop,
            VyralBot.UI.Views.AlertPosition position = VyralBot.UI.Views.AlertPosition.TopCenter,
            int durationSeconds = 5, bool applySettings = true)
            => Task.CompletedTask;

        public Task<bool> TryShowAlertAsync(
            string title, string username, string? message = null, string? imageUrl = null,
            VyralBot.UI.Views.AlertAnimation animation = VyralBot.UI.Views.AlertAnimation.SlideInFromTop,
            VyralBot.UI.Views.AlertPosition position = VyralBot.UI.Views.AlertPosition.TopCenter,
            int durationSeconds = 5, bool applySettings = true)
            => Task.FromResult(_tryResult);

        public Task HideCurrentAlertAsync() => Task.CompletedTask;

        public bool IsAlertVisible => false;

        public Task<AlertSettings> GetAlertSettingsAsync() => Task.FromResult(new AlertSettings());

        public Task SaveAlertSettingsAsync(AlertSettings settings) => Task.CompletedTask;
    }

    /// <summary>Profile seam pinned to a temp dir so sounds land in <c>&lt;dir&gt;/sounds</c>.</summary>
    private sealed class FakeProfileService : IProfileService
    {
        private readonly string _profileDir;

        public FakeProfileService(string profileDir) => _profileDir = profileDir;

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
