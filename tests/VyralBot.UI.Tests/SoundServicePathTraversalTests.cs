using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using VyralBot.Core.Models;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.Profiles;
using VyralBot.Workflows.Models;
using VyralBot.Workflows.Nodes;
using Xunit;
using ExecutionContext = VyralBot.Workflows.Runtime.ExecutionContext;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression tests for the SoundService path-traversal issue (#34): caller-supplied
/// sound names were combined under the sounds directory with unchecked
/// <c>Path.Combine</c>, so <c>../</c> traversal and rooted names escaped the library
/// (reachable from imported workflow content via PlaySoundNode). Valid plain file
/// names must keep working exactly as before (upload + dedupe suffixing, delete,
/// exists check, playback broadcast).
/// </summary>
public class SoundServicePathTraversalTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "vyral-sound-traversal-" + Guid.NewGuid().ToString("N"));
    private readonly string _profileDir;
    private readonly string _soundsDir;
    private readonly string _sourceDir;
    private readonly List<string> _broadcasts = new();

    public SoundServicePathTraversalTests()
    {
        _profileDir = Path.Combine(_root, "profile");
        _soundsDir = Path.Combine(_profileDir, "sounds");
        _sourceDir = Path.Combine(_root, "source");
        Directory.CreateDirectory(_soundsDir);
        Directory.CreateDirectory(_sourceDir);

        // Pre-seed one legitimate sound so the constructor's one-time legacy
        // migration stays a no-op (profile folder already authoritative).
        File.WriteAllText(Path.Combine(_soundsDir, "seed.wav"), "seed");

        // Victims OUTSIDE the sounds library (parent of sounds/, i.e. "../").
        File.WriteAllText(Path.Combine(_profileDir, "victim.wav"), "victim");
        File.WriteAllText(Path.Combine(_profileDir, "outside.wav"), "outside");
        // Grandparent victim for "../../victim.wav", plus a "sub/../" hop target
        // and an existing subdir so separator cases resolve to real files too.
        File.WriteAllText(Path.Combine(_root, "victim.wav"), "victim");
        Directory.CreateDirectory(Path.Combine(_soundsDir, "sub"));
        File.WriteAllText(Path.Combine(_soundsDir, "victim.wav"), "victim");

        // Capture browser-source broadcasts to observe PlaySoundFileAsync.
        AudioWebSocketBroadcaster.BroadcastAsync = json =>
        {
            _broadcasts.Add(json);
            return Task.CompletedTask;
        };
    }

    private SoundService CreateService()
    {
        var data = new IntegrationWave8DataService();
        // Streamer (local MediaPlayer) off, stream (broadcast) on: playback is
        // observable purely through the captured broadcast, no audio thread.
        data.ConfigValues["AudioSettings"] =
            """{"StreamerSoundsEnabled":false,"StreamSoundsEnabled":true,"MasterVolume":100,"WebSocketPort":8080}""";
        return new SoundService(
            NullLogger<SoundService>.Instance,
            data,
            new FakeProfileService(_profileDir));
    }

    private string NewSourceFile(string name = "source.wav")
    {
        var path = Path.Combine(_sourceDir, name);
        File.WriteAllText(path, "fake audio bytes");
        return path;
    }

    public void Dispose()
    {
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ===== Traversal must be rejected: SoundFileExists =====

    [Theory]
    [InlineData("../victim.wav")]
    [InlineData("..\\victim.wav")]
    [InlineData("../../victim.wav")]
    [InlineData("sub/../victim.wav")]
    public void SoundFileExists_TraversalName_ReturnsFalse(string name)
    {
        var svc = CreateService();
        Assert.False(svc.SoundFileExists(name));
    }

    [Fact]
    public void SoundFileExists_AbsolutePath_ReturnsFalse()
    {
        var svc = CreateService();
        var absoluteVictim = Path.Combine(_profileDir, "victim.wav");
        Assert.True(File.Exists(absoluteVictim));
        Assert.False(svc.SoundFileExists(absoluteVictim));
    }

    [Fact]
    public void SoundFileExists_SubdirectorySeparator_ReturnsFalse()
    {
        // Even a path that stays inside the library is rejected: sound names
        // are plain file names, never relative paths.
        Directory.CreateDirectory(Path.Combine(_soundsDir, "sub"));
        File.WriteAllText(Path.Combine(_soundsDir, "sub", "nested.wav"), "nested");
        var svc = CreateService();
        Assert.False(svc.SoundFileExists("sub/nested.wav"));
        Assert.False(svc.SoundFileExists("sub\\nested.wav"));
    }

    // ===== Traversal must be rejected: DeleteSoundAsync =====

    [Theory]
    [InlineData("../victim.wav")]
    [InlineData("..\\victim.wav")]
    public async Task DeleteSoundAsync_TraversalName_DoesNotDeleteOutsideFile(string name)
    {
        var svc = CreateService();
        var victim = Path.Combine(_profileDir, "victim.wav");

        var deleted = await svc.DeleteSoundAsync(name);

        Assert.False(deleted);
        Assert.True(File.Exists(victim), "File outside the sounds library must survive a traversal delete");
    }

    [Fact]
    public async Task DeleteSoundAsync_AbsolutePath_DoesNotDeleteOutsideFile()
    {
        var svc = CreateService();
        var victim = Path.Combine(_profileDir, "victim.wav");

        var deleted = await svc.DeleteSoundAsync(victim);

        Assert.False(deleted);
        Assert.True(File.Exists(victim));
    }

    // ===== Traversal must be rejected: UploadSoundAsync =====

    [Fact]
    public async Task UploadSoundAsync_TraversalName_DoesNotWriteOutsideLibrary()
    {
        var svc = CreateService();
        var source = NewSourceFile();
        var escaped = Path.Combine(_profileDir, "escaped.wav");

        await Assert.ThrowsAnyAsync<Exception>(() => svc.UploadSoundAsync(source, "../escaped.wav"));

        Assert.False(File.Exists(escaped), "Upload must not copy audio outside the sounds library");
    }

    [Fact]
    public async Task UploadSoundAsync_AbsoluteName_DoesNotWriteOutsideLibrary()
    {
        var svc = CreateService();
        var source = NewSourceFile();
        var escaped = Path.Combine(_root, "abs-escaped.wav");

        await Assert.ThrowsAnyAsync<Exception>(() => svc.UploadSoundAsync(source, escaped));

        Assert.False(File.Exists(escaped), "Upload must not copy audio to a rooted destination");
    }

    [Fact]
    public async Task UploadSoundAsync_SeparatorName_DoesNotWriteOutsideLibrary()
    {
        var svc = CreateService();
        var source = NewSourceFile();

        await Assert.ThrowsAnyAsync<Exception>(() => svc.UploadSoundAsync(source, "sub/escaped.wav"));

        Assert.False(File.Exists(Path.Combine(_soundsDir, "sub", "escaped.wav")));
    }

    // ===== Traversal must be rejected: PlaySoundFileAsync =====

    [Theory]
    [InlineData("../outside.wav")]
    [InlineData("..\\outside.wav")]
    public async Task PlaySoundFileAsync_TraversalName_DoesNotPlayOutsideFile(string name)
    {
        var svc = CreateService();

        await svc.PlaySoundFileAsync(name);

        Assert.Empty(_broadcasts);
    }

    [Fact]
    public async Task PlaySoundFileAsync_AbsolutePath_DoesNotPlayOutsideFile()
    {
        var svc = CreateService();
        var absolute = Path.Combine(_profileDir, "outside.wav");

        await svc.PlaySoundFileAsync(absolute);

        Assert.Empty(_broadcasts);
    }

    // ===== Valid plain names keep working unchanged =====

    [Fact]
    public void SoundFileExists_PlainName_ReflectsLibraryContents()
    {
        var svc = CreateService();
        Assert.True(svc.SoundFileExists("seed.wav"));
        Assert.False(svc.SoundFileExists("missing.wav"));
        Assert.False(svc.SoundFileExists(""));
    }

    [Fact]
    public async Task DeleteSoundAsync_PlainName_DeletesInsideLibrary()
    {
        var svc = CreateService();
        var target = Path.Combine(_soundsDir, "deletable.wav");
        File.WriteAllText(target, "x");

        Assert.True(await svc.DeleteSoundAsync("deletable.wav"));
        Assert.False(File.Exists(target));
        Assert.False(await svc.DeleteSoundAsync("deletable.wav")); // already gone
    }

    [Fact]
    public async Task UploadSoundAsync_PlainName_CopiesInside_AndDedupesWithSuffix()
    {
        var svc = CreateService();
        var source = NewSourceFile();

        var first = await svc.UploadSoundAsync(source, "dup.wav");
        var second = await svc.UploadSoundAsync(source, "dup.wav");

        Assert.Equal("dup.wav", first);
        Assert.Equal("dup_1.wav", second);
        Assert.True(File.Exists(Path.Combine(_soundsDir, "dup.wav")));
        Assert.True(File.Exists(Path.Combine(_soundsDir, "dup_1.wav")));
    }

    [Fact]
    public async Task UploadSoundAsync_NullName_UsesSourceFileName()
    {
        var svc = CreateService();
        var source = NewSourceFile("mysound.wav");

        var uploaded = await svc.UploadSoundAsync(source);

        Assert.Equal("mysound.wav", uploaded);
        Assert.True(File.Exists(Path.Combine(_soundsDir, "mysound.wav")));
    }

    [Fact]
    public async Task PlaySoundFileAsync_PlainName_BroadcastsThatName()
    {
        var svc = CreateService();

        await svc.PlaySoundFileAsync("seed.wav", 0.5f);

        var json = Assert.Single(_broadcasts);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("seed.wav", doc.RootElement.GetProperty("sound").GetString());
    }

    // ===== Workflow seam: imported play_sound content cannot escape =====

    [Fact]
    public async Task PlaySoundNode_TraversalSoundName_FailsWithoutPlayingOutsideFile()
    {
        // Real SoundService behind the node (not a fake): a sharecode workflow
        // whose substituted SoundName traverses must fail the node and never
        // reach playback/broadcast for the outside file.
        var svc = CreateService();
        var services = new ServiceCollection();
        services.AddSingleton<ISoundService>(svc);
        await using var provider = services.BuildServiceProvider();
        var ctx = new ExecutionContext(provider);

        var result = await new PlaySoundNode().ExecuteAsync(
            new WorkflowNode
            {
                Id = "n1",
                Type = "play_sound",
                Config = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["SoundName"] = "../outside.wav",
                    ["Volume"] = "100"
                }
            }, ctx);

        Assert.False(result.Succeeded);
        Assert.Empty(_broadcasts);
    }

    [Fact]
    public async Task PlaySoundNode_PlainSoundName_PlaysViaRealService()
    {
        var svc = CreateService();
        var services = new ServiceCollection();
        services.AddSingleton<ISoundService>(svc);
        await using var provider = services.BuildServiceProvider();
        var ctx = new ExecutionContext(provider);

        var result = await new PlaySoundNode().ExecuteAsync(
            new WorkflowNode
            {
                Id = "n1",
                Type = "play_sound",
                Config = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["SoundName"] = "seed.wav",
                    ["Volume"] = "100"
                }
            }, ctx);

        Assert.True(result.Succeeded, result.Error);
        Assert.Single(_broadcasts);
    }

    /// <summary>Profile seam pinned to a temp dir so sounds land in <c>&lt;root&gt;/profile/sounds</c>.</summary>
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
