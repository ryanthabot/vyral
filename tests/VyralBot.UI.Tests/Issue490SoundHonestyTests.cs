using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VyralBot.Core.Models;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.Profiles;
using VyralBot.UI.Services;
using VyralBot.UI.Services.VyralDeck;
using VyralBot.UI.ViewModels;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Reproduction for issue #490 (held follow-ups from PR #489 review):
///
/// 1. Test-sound unconditional log: AudioSettingsViewModel.TestSoundAsync
///    awaits PlaySoundFileAsync but ignores its bool and logs
///    "Test sound played" even when nothing was dispatched/played
///    (no enabled output, missing file, faulting local player).
/// 2. Local MediaPlayer dispatch vs outcome: PlaySoundFileAsync sets
///    played=true as soon as the local STA thread is fire-and-forget
///    started, so a local playback failure (garbage/undecodable file,
///    missing device, player exception) still reports true and the
///    deck SoundPlay action answers Ok=true.
///
/// Runs in the DisableParallelization broadcaster collection (it drives
/// a real SoundService next to the process-wide broadcaster slot).
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue490SoundHonestyTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "vyral-issue490-" + Guid.NewGuid().ToString("N"));
    private readonly string _profileDir;
    private readonly string _soundsDir;

    public Issue490SoundHonestyTests()
    {
        _profileDir = Path.Combine(_root, "profile");
        _soundsDir = Path.Combine(_profileDir, "sounds");
        Directory.CreateDirectory(_soundsDir);
        // Garbage bytes with a .wav name: exists, but no decodable audio,
        // so a real MediaPlayer start must fail (MediaFailed/exception).
        File.WriteAllText(Path.Combine(_soundsDir, "seed.wav"), "seed");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // ===== 1. Test-sound button must not log success when nothing played =====

    [Fact]
    public async Task TestSound_WhenNothingPlayed_DoesNotLogSuccess()
    {
        var logger = new CapturingLogger490<AudioSettingsViewModel>();
        var vm = new AudioSettingsViewModel(
            logger,
            new IntegrationWave8DataService(),
            new FakeSoundService(playResult: false));

        await vm.TestSoundCommand.ExecuteAsync(null);

        Assert.DoesNotContain(logger.Entries,
            e => e.Message.Contains("Test sound played", StringComparison.Ordinal));
        Assert.Contains(logger.Entries,
            e => e.Message.Contains("did not play", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TestSound_WhenPlayed_LogsSuccess()
    {
        // Control: a real play must still log the success line.
        var logger = new CapturingLogger490<AudioSettingsViewModel>();
        var vm = new AudioSettingsViewModel(
            logger,
            new IntegrationWave8DataService(),
            new FakeSoundService(playResult: true));

        await vm.TestSoundCommand.ExecuteAsync(null);

        Assert.Contains(logger.Entries,
            e => e.Message.Contains("Test sound played", StringComparison.Ordinal));
    }

    // ===== 2. Local MediaPlayer outcome must feed the returned bool =====

    [Fact]
    public async Task PlaySoundFileAsync_StreamerOnlyFaultingLocalPlayer_ReturnsFalse()
    {
        var logger = new CapturingLogger490<SoundService>();
        var svc = CreateSoundService(streamerEnabled: true, streamEnabled: false, logger);

        var played = await svc.PlaySoundFileAsync("seed.wav", 1f);

        Assert.False(played,
            "Streamer-only play of an undecodable file must report not-played, not dispatch-only true");
        Assert.DoesNotContain(logger.Entries,
            e => e.Message.Contains("Played sound", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PlaySoundFileAsync_StreamerOnlyValidWav_ReturnsTrue()
    {
        // Control: a decodable file played locally must still report played.
        WriteValidWav(Path.Combine(_soundsDir, "valid.wav"));
        var logger = new CapturingLogger490<SoundService>();
        var svc = CreateSoundService(streamerEnabled: true, streamEnabled: false, logger);

        var played = await svc.PlaySoundFileAsync("valid.wav", 1f);

        Assert.True(played, "Streamer-only play of a valid wav must report played");
    }

    [Fact]
    public async Task SoundPlay_StreamerOnlyFaultingLocalPlayer_ReportsFailure()
    {
        // Deck consumer: local fault -> PlaySoundFileAsync false -> Ok=false.
        var svc = CreateSoundService(streamerEnabled: true, streamEnabled: false,
            new CapturingLogger490<SoundService>());
        var executor = CreateExecutor(svc);

        var result = await executor.ExecuteAsync(SoundButton("seed.wav"));

        Assert.False(result.Ok,
            $"Faulting local player must not report deck success, got: '{result.Message}'");
    }

    // ===== harness =====

    private SoundService CreateSoundService(bool streamerEnabled, bool streamEnabled, ILogger<SoundService> logger)
    {
        var data = new IntegrationWave8DataService();
        data.ConfigValues["AudioSettings"] =
            $$"""{"StreamerSoundsEnabled":{{(streamerEnabled ? "true" : "false")}},"StreamSoundsEnabled":{{(streamEnabled ? "true" : "false")}},"MasterVolume":100,"WebSocketPort":8080}""";
        return new SoundService(logger, data, new FakeProfileService490(_profileDir));
    }

    private DeckActionExecutor CreateExecutor(ISoundService sounds)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ISoundService>(sounds);
        services.AddSingleton<IAlertService>(new FakeAlertService490());
        var provider = services.BuildServiceProvider();
        return new DeckActionExecutor(
            provider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeckActionExecutor>.Instance,
            new ObsRemoteBridge(Microsoft.Extensions.Logging.Abstractions.NullLogger<ObsRemoteBridge>.Instance));
    }

    private static DeckButton SoundButton(string fileName) => new()
    {
        Label = "Play sound",
        ActionType = DeckActionType.SoundPlay,
        Param1 = fileName,
        Param2 = "1",
    };

    /// <summary>Writes a minimal valid 16-bit PCM wav (0.25s silence, 8kHz mono).</summary>
    private static void WriteValidWav(string path)
    {
        const int sampleRate = 8000;
        const int channels = 1;
        const int bitsPerSample = 16;
        var dataBytes = sampleRate * channels * (bitsPerSample / 8) / 4;
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataBytes);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * channels * (bitsPerSample / 8));
        bw.Write((short)(channels * (bitsPerSample / 8)));
        bw.Write((short)bitsPerSample);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytes);
        bw.Write(new byte[dataBytes]);
    }

    private sealed class FakeSoundService(bool playResult) : ISoundService
    {
        public Task<List<string>> GetSoundFilesAsync() => Task.FromResult(new List<string> { "seed.wav" });
        public Task<string> UploadSoundAsync(string sourceFilePath, string? fileName = null) => throw new NotImplementedException();
        public Task<bool> DeleteSoundAsync(string fileName) => throw new NotImplementedException();
        public Task PlayEventSoundAsync(string eventType, string platform) => Task.CompletedTask;
        public Task<bool> PlaySoundFileAsync(string soundFile, float volume = 1.0f) => Task.FromResult(playResult);
        public bool SoundFileExists(string fileName) => true;
        public string GetSoundsDirectory() => string.Empty;
        public Task InitializeDefaultSoundsAsync() => Task.CompletedTask;
    }

    private sealed class FakeAlertService490 : IAlertService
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

    private sealed class FakeProfileService490(string profileDir) : IProfileService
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

    private sealed class CapturingLogger490<T> : ILogger<T>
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
