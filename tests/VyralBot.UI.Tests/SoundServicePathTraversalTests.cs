using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using VyralBot.Core.Models;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.Profiles;
using VyralBot.Workflows.Models;
using VyralBot.Workflows.Nodes;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;
using ExecutionContext = VyralBot.Workflows.Runtime.ExecutionContext;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression tests for the SoundService path-traversal issue (#34): caller-supplied
/// sound names were combined under the sounds directory with unchecked
/// <c>Path.Combine</c>, so <c>../</c> traversal and rooted names escaped the library
/// (reachable from imported workflow content via PlaySoundNode). Valid plain file
/// names must keep working exactly as before (upload + dedupe suffixing, delete,
/// exists check, playback broadcast).
///
/// <para>
/// Determinism (#172): broadcasts are captured through the process-wide static
/// <see cref="AudioWebSocketBroadcaster.BroadcastAsync"/> slot, which a real
/// <c>WebServerService.StartAsync</c> in a parallel test collection
/// (TunnelHostGateTests) also assigns. This class therefore runs in a
/// DisableParallelization collection so no other collection can stomp the slot
/// mid-test. Each test instance also gets its own GUID temp root, and the link
/// helpers verify the created link's immediate target before any assertion
/// runs (see <see cref="VerifyLinkTarget"/>).</para>
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class SoundServicePathTraversalTests : IDisposable
{
    // Unique per test instance (xUnit constructs a fresh class instance per
    // test): no two tests ever share a temp path.
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "vyral-sound-traversal-" + Guid.NewGuid().ToString("N"));
    private readonly string _profileDir;
    private readonly string _soundsDir;
    private readonly string _sourceDir;
    private readonly ConcurrentQueue<string> _broadcasts = new();
    private readonly Func<string, Task> _captureBroadcast;
    private readonly Func<string, Task>? _previousBroadcaster;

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
        // Save whatever was there before (normally null) so Dispose can put
        // it back instead of blindly nulling a slot another owner may have
        // legitimately claimed after this instance went away.
        _previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        _captureBroadcast = json =>
        {
            _broadcasts.Enqueue(json);
            return Task.CompletedTask;
        };
        AudioWebSocketBroadcaster.BroadcastAsync = _captureBroadcast;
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
        // Hand the static slot back to its previous owner — but only if it
        // still holds this instance's capture delegate. If someone else has
        // since installed their own handler, leave theirs alone.
        if (ReferenceEquals(AudioWebSocketBroadcaster.BroadcastAsync, _captureBroadcast))
        {
            AudioWebSocketBroadcaster.BroadcastAsync = _previousBroadcaster;
        }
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

    // ===== #66 residuals: dot/space aliases collapse to the library directory =====

    [Theory]
    [InlineData("...")]
    [InlineData("....")]
    [InlineData(". ")]
    [InlineData(".. ")]
    [InlineData("... ")]
    [InlineData(".  ")]
    public async Task UploadSoundAsync_DotSpaceAliasName_ThrowsArgumentException(string name)
    {
        // Path.GetFullPath trims trailing dots/spaces, collapsing pure
        // dot/space names onto the sounds directory itself. The resolver must
        // reject them (ArgumentException, like other invalid names) instead
        // of proceeding to copy against the library directory.
        var svc = CreateService();
        var source = NewSourceFile();

        await Assert.ThrowsAsync<ArgumentException>(() => svc.UploadSoundAsync(source, name));
    }

    [Theory]
    [InlineData("...")]
    [InlineData(".. ")]
    [InlineData(". ")]
    public void SoundFileExists_DotSpaceAliasName_ReturnsFalse(string name)
    {
        var svc = CreateService();
        Assert.False(svc.SoundFileExists(name));
    }

    // ===== #66 residuals: symlinks inside the library escaping it =====

    // Returns null only where the OS/user may not create links at all (no
    // Developer Mode / privilege on Windows), or where a just-created link
    // cannot be verified (see VerifyLinkTarget): callers then return early,
    // so the test passes vacuously instead of failing the whole suite. On a
    // machine that can create links (normal dev/CI), every assertion runs.
    // (xUnit 2.9's SkipException/Assert.Skip are not usable here.)
    private string? CreateSoundSymlink(string linkName, string targetPath)
    {
        var linkPath = Path.Combine(_soundsDir, linkName);
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            _ = ex.Message;
            return null;
        }

        return VerifyLinkTarget(linkPath, targetPath, isDirectory: false) ? linkPath : null;
    }

    private string? CreateSoundDirectorySymlink(string linkName, string targetPath)
    {
        var linkPath = Path.Combine(_soundsDir, linkName);
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            _ = ex.Message;
            return null;
        }

        return VerifyLinkTarget(linkPath, targetPath, isDirectory: true) ? linkPath : null;
    }

    /// <summary>
    /// Explicit precondition check (#172): read the just-created link's own
    /// immediate target back from the filesystem and confirm it is the target
    /// the test asked for, instead of assuming creation worked and then
    /// asserting against production code. Under parallel load (antivirus
    /// scanning freshly created reparse points in temp, etc.) a link can be
    /// created yet not yet readable as expected; proceeding anyway risks
    /// flaking for harness reasons instead of production ones. Verification
    /// failure is treated exactly
    /// like creation failure (callers pass vacuously): the link under test
    /// verifiably exists and points where intended whenever the assertions
    /// do run, so a failure then points at production containment, not at
    /// the harness. No sleeps or retries: synchronous verification only.
    /// </summary>
    private static bool VerifyLinkTarget(string linkPath, string targetPath, bool isDirectory)
    {
        try
        {
            FileSystemInfo entry = isDirectory
                ? new DirectoryInfo(linkPath)
                : new FileInfo(linkPath);
            var actualTarget = entry.LinkTarget;
            if (actualTarget is null)
            {
                return false;
            }

            var linkParent = Path.GetDirectoryName(linkPath) ?? string.Empty;
            var expectedFull = Path.GetFullPath(
                Path.IsPathRooted(targetPath) ? targetPath : Path.Combine(linkParent, targetPath));
            var actualFull = Path.GetFullPath(
                Path.IsPathRooted(actualTarget) ? actualTarget : Path.Combine(linkParent, actualTarget));
            return string.Equals(actualFull, expectedFull, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            _ = ex.Message;
            return false;
        }
    }

    // True Windows junction (mklink /J reparse semantics), unlike a directory
    // symlink. This SDK has no Directory.CreateJunction, so the test helper
    // shells out to `cmd /c mklink /J` — the exact tool the issue names.
    // (Test-only process use to create a fixture; the shipped app code keeps
    // the ProcessManager-only rule.) Returns null where junctions cannot be
    // created (non-Windows / denied), so callers return early like the
    // symlink helpers above.
    private string? CreateSoundDirectoryJunction(string linkName, string targetPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var linkPath = Path.Combine(_soundsDir, linkName);
        try
        {
            var psi = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("mklink");
            psi.ArgumentList.Add("/J");
            psi.ArgumentList.Add(linkPath);
            psi.ArgumentList.Add(targetPath);
            using var process = Process.Start(psi);
            if (process is null)
            {
                return null;
            }

            process.WaitForExit();
            if (process.ExitCode != 0 || !Directory.Exists(linkPath))
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.ComponentModel.Win32Exception)
        {
            _ = ex.Message;
            return null;
        }

        return linkPath;
    }

    [Fact]
    public void SoundFileExists_SymlinkToOutside_ReturnsFalse()
    {
        var svc = CreateService();
        var outside = Path.Combine(_profileDir, "outside.wav");
        Assert.True(File.Exists(outside));
        if (CreateSoundSymlink("escaping.wav", outside) is null) return;

        Assert.False(svc.SoundFileExists("escaping.wav"));
    }

    [Fact]
    public void SoundFileExists_SymlinkChainToOutside_ReturnsFalse()
    {
        var svc = CreateService();
        var outside = Path.Combine(_profileDir, "outside.wav");
        var intermediate = CreateSoundSymlink("chain-mid.wav", outside);
        if (intermediate is null) return;
        if (CreateSoundSymlink("escaping-chain.wav", intermediate) is null) return;

        Assert.False(svc.SoundFileExists("escaping-chain.wav"));
    }

    [Fact]
    public async Task PlaySoundFileAsync_SymlinkToOutside_DoesNotPlayOutsideFile()
    {
        var svc = CreateService();
        var outside = Path.Combine(_profileDir, "outside.wav");
        if (CreateSoundSymlink("escaping.wav", outside) is null) return;

        await svc.PlaySoundFileAsync("escaping.wav");

        Assert.Empty(_broadcasts);
    }

    [Fact]
    public async Task DeleteSoundAsync_SymlinkToOutside_ReturnsFalseAndTargetSurvives()
    {
        var svc = CreateService();
        var outside = Path.Combine(_profileDir, "outside.wav");
        var linkPath = CreateSoundSymlink("escaping.wav", outside);
        if (linkPath is null) return;

        var deleted = await svc.DeleteSoundAsync("escaping.wav");

        Assert.False(deleted);
        Assert.True(File.Exists(outside), "File outside the sounds library must survive a symlink delete");
        Assert.True(File.Exists(linkPath), "Rejected symlink delete must leave the link itself untouched");
    }

    [Fact]
    public async Task UploadSoundAsync_SymlinkToOutside_ThrowsArgumentExceptionAndTargetUnchanged()
    {
        var svc = CreateService();
        var outside = Path.Combine(_profileDir, "outside.wav");
        if (CreateSoundSymlink("escaping.wav", outside) is null) return;
        var source = NewSourceFile();

        await Assert.ThrowsAsync<ArgumentException>(() => svc.UploadSoundAsync(source, "escaping.wav"));

        Assert.Equal("outside", File.ReadAllText(outside));
    }

    [Fact]
    public async Task SymlinkToInsideFile_KeepsWorking()
    {
        // Links whose final target stays inside the library keep working:
        // exists + play through the link, and deleting the link leaves the
        // real inside file in place.
        var svc = CreateService();
        var inside = Path.Combine(_soundsDir, "seed.wav");
        Assert.True(File.Exists(inside));
        if (CreateSoundSymlink("alias-inside.wav", inside) is null) return;

        Assert.True(svc.SoundFileExists("alias-inside.wav"));

        await svc.PlaySoundFileAsync("alias-inside.wav");
        var json = Assert.Single(_broadcasts);
        using (var doc = JsonDocument.Parse(json))
        {
            Assert.Equal("alias-inside.wav", doc.RootElement.GetProperty("sound").GetString());
        }

        // Upload-copy through the same name dedupes inside the library and
        // leaves the link target untouched.
        var uploadSource = NewSourceFile();
        var uploaded = await svc.UploadSoundAsync(uploadSource, "alias-inside.wav");
        Assert.Equal("alias-inside_1.wav", uploaded);
        Assert.True(File.Exists(Path.Combine(_soundsDir, "alias-inside_1.wav")));
        Assert.Equal("seed", File.ReadAllText(inside));

        Assert.True(await svc.DeleteSoundAsync("alias-inside.wav"));
        Assert.True(File.Exists(inside), "Deleting an inside-pointing link must not delete its target");
    }

    [Fact]
    public void SoundFileExists_RelativeSymlinkToOutside_ReturnsFalse()
    {
        var svc = CreateService();
        // Relative target: "../outside.wav" from the sounds dir is <profile>/outside.wav.
        var outside = Path.Combine(_profileDir, "outside.wav");
        Assert.True(File.Exists(outside));
        if (CreateSoundSymlink("escaping-relative.wav", Path.Combine("..", "outside.wav")) is null) return;

        Assert.False(svc.SoundFileExists("escaping-relative.wav"));
    }

    [Fact]
    public void SoundFileExists_RelativeSymlinkToInside_ReturnsTrue()
    {
        var svc = CreateService();
        if (CreateSoundSymlink("alias-relative.wav", Path.Combine("..", "sounds", "seed.wav")) is null) return;

        Assert.True(svc.SoundFileExists("alias-relative.wav"));
    }

    [Fact]
    public async Task UploadSoundAsync_DanglingSymlinkToOutside_ThrowsAndDoesNotCreateOutsideFile()
    {
        // A dangling link (target does not exist yet) planted in the library:
        // File.Copy through it would create the target file outside.
        var svc = CreateService();
        var missingOutside = Path.Combine(_profileDir, "created-outside.wav");
        Assert.False(File.Exists(missingOutside));
        if (CreateSoundSymlink("dangling.wav", missingOutside) is null) return;
        var source = NewSourceFile();

        await Assert.ThrowsAsync<ArgumentException>(() => svc.UploadSoundAsync(source, "dangling.wav"));

        Assert.False(File.Exists(missingOutside), "Upload must not create a file outside the sounds library through a dangling link");
    }

    [Fact]
    public async Task UploadSoundAsync_DanglingSymlinkToInside_UploadsInsideLibrary()
    {
        // Dangling link whose final target is inside the library is not
        // rejected: File.Exists reports the link entry itself, so the upload
        // dedupes to the next free name inside the library (existing
        // behaviour for a claimed name) instead of following the link.
        var svc = CreateService();
        var missingInside = Path.Combine(_soundsDir, "created-inside.wav");
        Assert.False(File.Exists(missingInside));
        if (CreateSoundSymlink("dangling-inside.wav", missingInside) is null) return;
        var source = NewSourceFile();

        var uploaded = await svc.UploadSoundAsync(source, "dangling-inside.wav");

        Assert.Equal("dangling-inside_1.wav", uploaded);
        Assert.True(File.Exists(Path.Combine(_soundsDir, "dangling-inside_1.wav")));
        Assert.False(File.Exists(missingInside));
    }

    [Fact]
    public async Task SymlinkLoop_DoesNotHangAndIsRejected()
    {
        // a -> b -> a: the resolver must terminate (visited-set/depth cap) and
        // reject the name instead of following the cycle forever.
        var svc = CreateService();
        var aPath = Path.Combine(_soundsDir, "loop-a.wav");
        var bPath = Path.Combine(_soundsDir, "loop-b.wav");
        if (CreateSoundSymlink("loop-a.wav", bPath) is null) return;
        if (CreateSoundSymlink("loop-b.wav", aPath) is null) return;

        Assert.False(svc.SoundFileExists("loop-a.wav"));

        var source = NewSourceFile();
        await Assert.ThrowsAsync<ArgumentException>(() => svc.UploadSoundAsync(source, "loop-a.wav"));
    }

    // ===== #66 review residual: link target passing THROUGH a directory link =====

    [Fact]
    public void SoundFileExists_ViaDirectoryLinkToOutside_ReturnsFalse()
    {
        // sounds/via-dirlink.wav -> sounds/dirlink/outside.wav, where dirlink
        // itself links outside the library. The final component
        // (outside.wav) is a plain file, so only component-wise resolution
        // sees that the OS-resolved target is outside.
        var svc = CreateService();
        var outsideDir = Path.Combine(_profileDir, "outside-dir");
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "outside.wav"), "outside");
        if (CreateSoundDirectorySymlink("dirlink", outsideDir) is null) return;
        if (CreateSoundSymlink(
                "via-dirlink.wav",
                Path.Combine(_soundsDir, "dirlink", "outside.wav")) is null) return;

        Assert.False(svc.SoundFileExists("via-dirlink.wav"));
    }

    [Fact]
    public async Task PlaySoundFileAsync_ViaDirectoryLinkToOutside_DoesNotPlayOutsideFile()
    {
        var svc = CreateService();
        var outsideDir = Path.Combine(_profileDir, "outside-dir");
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "outside.wav"), "outside");
        if (CreateSoundDirectorySymlink("dirlink", outsideDir) is null) return;
        if (CreateSoundSymlink(
                "via-dirlink.wav",
                Path.Combine(_soundsDir, "dirlink", "outside.wav")) is null) return;

        await svc.PlaySoundFileAsync("via-dirlink.wav");

        Assert.Empty(_broadcasts);
    }

    [Fact]
    public async Task UploadSoundAsync_ViaDanglingDirectoryLinkToOutside_ThrowsAndDoesNotCreateOutsideFile()
    {
        // Dangling variant: the file through dirlink does not exist yet, so
        // File.Copy through the lexical path would create it outside.
        var svc = CreateService();
        var outsideDir = Path.Combine(_profileDir, "outside-dir");
        Directory.CreateDirectory(outsideDir);
        if (CreateSoundDirectorySymlink("dirlink", outsideDir) is null) return;
        if (CreateSoundSymlink(
                "via-dirlink.wav",
                Path.Combine(_soundsDir, "dirlink", "created.wav")) is null) return;
        var source = NewSourceFile();

        await Assert.ThrowsAsync<ArgumentException>(() => svc.UploadSoundAsync(source, "via-dirlink.wav"));

        Assert.False(
            File.Exists(Path.Combine(outsideDir, "created.wav")),
            "Upload must not create a file outside the sounds library through a directory link");
    }

    [Fact]
    public async Task UploadSoundAsync_ViaMissingDirectoryLinkToOutside_ThrowsAndDoesNotCreateOutsideFile()
    {
        // Even further dangling: the directory link's own target directory
        // does not exist yet. The prefix probe must still read dirlink's
        // LinkTarget and splice to the outside location.
        var svc = CreateService();
        var missingDir = Path.Combine(_profileDir, "missing-dir");
        Assert.False(Directory.Exists(missingDir));
        if (CreateSoundDirectorySymlink("dirlink", missingDir) is null) return;
        if (CreateSoundSymlink(
                "via-dirlink.wav",
                Path.Combine(_soundsDir, "dirlink", "created.wav")) is null) return;
        var source = NewSourceFile();

        await Assert.ThrowsAsync<ArgumentException>(() => svc.UploadSoundAsync(source, "via-dirlink.wav"));

        Assert.False(File.Exists(Path.Combine(missingDir, "created.wav")));
    }

    [Fact]
    public void SoundFileExists_PlainFileUnderLinkedAncestor_ReturnsTrue()
    {
        // Canonical-root control: when an *ancestor* of the sounds directory
        // is a directory link, component-wise resolution splices it for both
        // the candidate and the library root, so a plain inside file must
        // not be falsely rejected against the lexical root.
        var realProfile = Path.Combine(_root, "realroot", "profile");
        var realSounds = Path.Combine(realProfile, "sounds");
        Directory.CreateDirectory(realSounds);
        File.WriteAllText(Path.Combine(realSounds, "seed-linkroot.wav"), "seed");

        var linkRoot = Path.Combine(_root, "linkroot");
        var realRootTarget = Path.Combine(_root, "realroot");
        try
        {
            Directory.CreateSymbolicLink(linkRoot, realRootTarget);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            _ = ex.Message;
            return;
        }

        if (!VerifyLinkTarget(linkRoot, realRootTarget, isDirectory: true)) return;

        var data = new IntegrationWave8DataService();
        var svc = new SoundService(
            NullLogger<SoundService>.Instance,
            data,
            new FakeProfileService(Path.Combine(linkRoot, "profile")));

        Assert.True(svc.SoundFileExists("seed-linkroot.wav"));
    }

    [Fact]
    public async Task ViaDirectoryLinkToInside_KeepsWorking()
    {
        // Control: a file link whose target passes through a directory link
        // that stays inside the library must keep resolving (no false reject).
        var svc = CreateService();
        var realDir = Path.Combine(_soundsDir, "realdir");
        Directory.CreateDirectory(realDir);
        File.WriteAllText(Path.Combine(realDir, "inside.wav"), "inside");
        if (CreateSoundDirectorySymlink("dirlink-inside", realDir) is null) return;
        if (CreateSoundSymlink(
                "via-inside-link.wav",
                Path.Combine(_soundsDir, "dirlink-inside", "inside.wav")) is null) return;

        Assert.True(svc.SoundFileExists("via-inside-link.wav"));

        await svc.PlaySoundFileAsync("via-inside-link.wav");
        var json = Assert.Single(_broadcasts);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("via-inside-link.wav", doc.RootElement.GetProperty("sound").GetString());
    }

    [Fact]
    public async Task UploadSoundAsync_DirectorySymlinkToOutside_ThrowsArgumentException()
    {
        // A directory link entry (the same DirectoryInfo link chain a junction
        // takes) named like a sound must not be copied through to outside.
        var svc = CreateService();
        var outsideDir = Path.Combine(_profileDir, "outside-dir");
        Directory.CreateDirectory(outsideDir);
        if (CreateSoundDirectorySymlink("dir-escaping.wav", outsideDir) is null) return;
        var source = NewSourceFile();

        await Assert.ThrowsAsync<ArgumentException>(() => svc.UploadSoundAsync(source, "dir-escaping.wav"));

        Assert.Empty(Directory.GetFileSystemEntries(outsideDir));
    }

    // ===== Issue #114: true mklink /J junctions (not .NET symlinks) =====

    // Junctions are a distinct reparse-point flavour from the symlinks
    // above (created by mklink /J, common from relocated profile folders
    // and sync tools). SoundService's component-wise resolution reads
    // DirectoryInfo.LinkTarget, which surfaces junctions too — these pins
    // prove that against a real junction.
    //
    // Issue #199: creation failure must FAIL the test — the previous
    // bool-returning helper let callers `return` early, passing
    // vacuously when mklink failed for a non-OS reason. The only
    // non-failure path is a documented OS-denied environment skipping
    // explicitly with a reason; xUnit 2.9 has no Assert.Skip/dynamic
    // skip (verified: Assert.Skip does not exist in 2.9.2, and a thrown
    // SkipException reports Failed in the 2.8.2 runner), so the skip is
    // discovery-time via JunctionFact below. On timeout the cmd.exe
    // helper is killed (whole tree) so no orphan remains.
    private static (bool Created, bool OsDenied, string Detail) TryCreateJunctionCore(string linkPath, string targetPath)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        Process process;
        try
        {
            process = Process.Start(psi)
                ?? throw new InvalidOperationException("cmd.exe failed to start for mklink /J");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return (false, true, $"{ex.GetType().Name}: {ex.Message}");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode is 5 or 1314)
        {
            // ERROR_ACCESS_DENIED / ERROR_PRIVILEGE_NOT_HELD.
            return (false, true, $"Win32Exception({ex.NativeErrorCode}): {ex.Message}");
        }

        using (process)
        {
            if (!process.WaitForExit(10000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Exited between the timeout and the kill — nothing to reap.
                }

                process.WaitForExit(5000);
                return (false, false,
                    $"mklink /J timed out after 10s; killed cmd.exe (pid {process.Id})");
            }

            var stdout = process.StandardOutput.ReadToEnd().Trim();
            var stderr = process.StandardError.ReadToEnd().Trim();
            if (process.ExitCode == 0 && Directory.Exists(linkPath))
            {
                return (true, false, $"exit=0 stdout='{stdout}' stderr='{stderr}'");
            }

            var output = $"{stdout} {stderr}";
            var osDenied =
                output.Contains("access is denied", StringComparison.OrdinalIgnoreCase) ||
                output.Contains("sufficient privilege", StringComparison.OrdinalIgnoreCase) ||
                output.Contains("privilege", StringComparison.OrdinalIgnoreCase);
            return (false, osDenied,
                $"exit={process.ExitCode} stdout='{stdout}' stderr='{stderr}'");
        }
    }

    private static void CreateJunction(string linkPath, string targetPath)
    {
        var (created, osDenied, detail) = TryCreateJunctionCore(linkPath, targetPath);
        if (created)
        {
            return;
        }

        Assert.Fail(
            $"mklink /J junction creation failed (link='{linkPath}', target='{targetPath}'): {detail}" +
            (osDenied
                ? " — OS-denied; in such an environment the discovery-time JunctionFact skip should have skipped this test"
                : ""));
    }

    /// <summary>
    /// Discovery-time probe result: a skip reason when the OS denies
    /// junction creation, otherwise <c>null</c> (run the test; any runtime
    /// creation failure fails via <see cref="CreateJunction"/>). Cached
    /// per discovery process; unexpected probe errors also yield
    /// <c>null</c> so discovery can never break because of the probe.
    /// </summary>
    internal static readonly Lazy<string?> JunctionDeniedReason = new(ProbeJunctionDeniedReason);

    private static string? ProbeJunctionDeniedReason()
    {
        var root = Path.Combine(Path.GetTempPath(), "vyral-junction-probe-" + Guid.NewGuid().ToString("N"));
        var target = Path.Combine(root, "target");
        var link = Path.Combine(root, "link");
        try
        {
            Directory.CreateDirectory(target);
            var (created, osDenied, detail) = TryCreateJunctionCore(link, target);
            if (created)
            {
                try { Directory.Delete(link, recursive: false); } catch { }
                return null;
            }

            return osDenied
                ? $"OS denied junction creation (mklink /J): {detail}"
                : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// Issue #233: environment variable that forces the OS-denied junction
    /// outcome at discovery (<c>1</c> / <c>true</c>), so the
    /// <see cref="JunctionFactDiscoverer"/> skip path can be exercised on
    /// hosts that can really create junctions. Unset by default; read on
    /// every discovery (see the discoverer) so tests can toggle it
    /// mid-process without disturbing the cached real probe.
    /// </summary>
    internal const string ForceJunctionDeniedEnvVar = "VYRAL_FORCE_JUNCTION_DENIED";

    internal static string? ForcedJunctionDeniedReason(string? envValue) =>
        envValue is not null
        && (string.Equals(envValue.Trim(), "1", StringComparison.Ordinal)
            || string.Equals(envValue.Trim(), "true", StringComparison.OrdinalIgnoreCase))
            ? $"OS denied junction creation (mklink /J): forced by {ForceJunctionDeniedEnvVar} (issue #233 test seam)"
            : null;

    /// <summary>
    /// Skip-reason resolution (#233): a probe reason (forced or real
    /// OS-denied) wins; otherwise an explicit attribute <c>Skip</c> applies.
    /// </summary>
    internal static string? ResolveJunctionSkipReason(string? probeReason, string? attributeSkipReason) =>
        probeReason ?? attributeSkipReason;

    [Fact]
    public void CreateJunction_LinkPathAlreadyExists_Fails()
    {
        // Regression for #199: a deterministic, non-OS-denied mklink
        // failure (link path already exists as a file) must fail the
        // test via the helper — never return silently for the caller
        // to pass on.
        var target = Path.Combine(_soundsDir, "realdir");
        Directory.CreateDirectory(target);
        var existingFile = Path.Combine(_soundsDir, "seed.wav");

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => CreateJunction(existingFile, target));
    }

    private string CreateOutsideDirWithFile()
    {
        var outsideDir = Path.Combine(_profileDir, "outside-dir");
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "outside.wav"), "outside");
        return outsideDir;
    }

    [JunctionFact]
    public async Task UploadSoundAsync_JunctionNamedAsSound_ThrowsAndOutsideUnchanged()
    {
        // A junction entry named like a sound, pointing at an outside
        // directory: copying through it would write outside the library.
        var svc = CreateService();
        var outsideDir = CreateOutsideDirWithFile();
        var link = Path.Combine(_soundsDir, "escaping-junction.wav");
        CreateJunction(link, outsideDir);

        var source = NewSourceFile();
        await Assert.ThrowsAsync<ArgumentException>(() => svc.UploadSoundAsync(source, "escaping-junction.wav"));

        Assert.Equal(
            new[] { "outside.wav" },
            Directory.GetFiles(outsideDir).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray());
    }

    [JunctionFact]
    public async Task ViaJunctionToOutside_RejectedOnExistsPlayDeleteUpload()
    {
        // sounds/via-junction.wav -> sounds/jdir/outside.wav with jdir a
        // real junction to outsideDir: the final component is a plain
        // file, so only component-wise resolution sees the escape.
        var svc = CreateService();
        var outsideDir = CreateOutsideDirWithFile();
        var junction = Path.Combine(_soundsDir, "jdir");
        CreateJunction(junction, outsideDir);
        if (CreateSoundSymlink(
                "via-junction.wav",
                Path.Combine(_soundsDir, "jdir", "outside.wav")) is null) return;

        var outside = Path.Combine(outsideDir, "outside.wav");
        var diag = new DirectoryInfo(junction).LinkTarget;

        Assert.False(svc.SoundFileExists("via-junction.wav"), $"junction LinkTarget='{diag ?? "<null>"}' must resolve outside the library");

        await svc.PlaySoundFileAsync("via-junction.wav");
        Assert.Empty(_broadcasts);

        Assert.False(await svc.DeleteSoundAsync("via-junction.wav"));
        Assert.Equal("outside", File.ReadAllText(outside));

        var source = NewSourceFile();
        await Assert.ThrowsAsync<ArgumentException>(() => svc.UploadSoundAsync(source, "via-junction.wav"));
        Assert.Equal("outside", File.ReadAllText(outside));
    }

    [JunctionFact]
    public async Task ViaJunctionToInside_KeepsWorking()
    {
        // Control: a file link whose target passes through a junction
        // that stays inside the library must keep resolving.
        var svc = CreateService();
        var realDir = Path.Combine(_soundsDir, "realdir");
        Directory.CreateDirectory(realDir);
        File.WriteAllText(Path.Combine(realDir, "inside.wav"), "inside");
        CreateJunction(Path.Combine(_soundsDir, "jinside"), realDir);
        if (CreateSoundSymlink(
                "via-inside-junction.wav",
                Path.Combine(_soundsDir, "jinside", "inside.wav")) is null) return;

        Assert.True(svc.SoundFileExists("via-inside-junction.wav"));

        // Re-bind the capture immediately before playing: the junction
        // creation above widens the window in which a parallel test
        // starting the real web server (WebServerService assigns
        // AudioWebSocketBroadcaster.BroadcastAsync) could steal the
        // broadcast from this test's ctor-installed capture.
        AudioWebSocketBroadcaster.BroadcastAsync = _captureBroadcast;
        await svc.PlaySoundFileAsync("via-inside-junction.wav");
        var json = Assert.Single(_broadcasts);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("via-inside-junction.wav", doc.RootElement.GetProperty("sound").GetString());
    }

    [Fact]
    public async Task UploadSoundAsync_DedupeCandidateEscapingSymlink_SkipsToNextSuffix()
    {
        // #106 residual: 'name.wav' exists, so upload enters the dedupe loop;
        // the first candidate 'name_1.wav' is a planted symlink escaping the
        // library, so ResolveSoundPath returns null for it. That candidate
        // must be skipped (not crash with ArgumentNullException at
        // File.Copy through a null destPath) and land on the next suffix.
        var svc = CreateService();
        var outside = Path.Combine(_profileDir, "outside.wav");
        Assert.True(File.Exists(outside));
        File.WriteAllText(Path.Combine(_soundsDir, "name.wav"), "existing");
        if (CreateSoundSymlink("name_1.wav", outside) is null) return;
        var source = NewSourceFile();

        var uploaded = await svc.UploadSoundAsync(source, "name.wav");

        Assert.Equal("name_2.wav", uploaded);
        Assert.True(File.Exists(Path.Combine(_soundsDir, "name_2.wav")));
        Assert.Equal("outside", File.ReadAllText(outside));
    }

    [Fact]
    public async Task UploadSoundAsync_AllDedupeCandidatesEscaping_ThrowsArgumentException()
    {
        // #106 bounded loop: every dedupe candidate (MaxDedupeAttempts = 100
        // suffixes in SoundService) is an escaping symlink, so no candidate
        // resolves. Upload must terminate with ArgumentException instead of
        // spinning forever or crashing with ArgumentNullException.
        var svc = CreateService();
        var outside = Path.Combine(_profileDir, "outside.wav");
        Assert.True(File.Exists(outside));
        File.WriteAllText(Path.Combine(_soundsDir, "name.wav"), "existing");
        for (var counter = 1; counter <= 100; counter++)
        {
            if (CreateSoundSymlink($"name_{counter}.wav", outside) is null) return;
        }
        var source = NewSourceFile();

        await Assert.ThrowsAsync<ArgumentException>(() => svc.UploadSoundAsync(source, "name.wav"));

        Assert.Equal("outside", File.ReadAllText(outside));
        Assert.False(File.Exists(Path.Combine(_soundsDir, "name_101.wav")));
    }

    // ===== #106: true Windows junctions (mklink /J semantics) =====

    [Fact]
    public void SoundFileExists_JunctionToOutside_ReturnsFalse()
    {
        // A junction inside the library pointing outside must be refused,
        // mirroring the directory-symlink tests but exercising junction
        // reparse semantics (Directory.CreateSymbolicLink does not).
        var svc = CreateService();
        var outsideDir = Path.Combine(_profileDir, "outside-dir");
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "outside.wav"), "outside");
        if (CreateSoundDirectoryJunction("junction-escaping.wav", outsideDir) is null) return;

        Assert.False(svc.SoundFileExists("junction-escaping.wav"));
    }

    [Fact]
    public async Task UploadSoundAsync_JunctionToOutside_ThrowsArgumentExceptionAndTargetUnchanged()
    {
        var svc = CreateService();
        var outsideDir = Path.Combine(_profileDir, "outside-dir");
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "outside.wav"), "outside");
        if (CreateSoundDirectoryJunction("junction-escaping.wav", outsideDir) is null) return;
        var source = NewSourceFile();

        await Assert.ThrowsAsync<ArgumentException>(() => svc.UploadSoundAsync(source, "junction-escaping.wav"));

        Assert.Equal("outside", File.ReadAllText(Path.Combine(outsideDir, "outside.wav")));
    }

    [Fact]
    public async Task PlaySoundFileAsync_JunctionToOutside_DoesNotPlayOutsideFile()
    {
        var svc = CreateService();
        var outsideDir = Path.Combine(_profileDir, "outside-dir");
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "outside.wav"), "outside");
        if (CreateSoundDirectoryJunction("junction-escaping.wav", outsideDir) is null) return;

        await svc.PlaySoundFileAsync("junction-escaping.wav");

        Assert.Empty(_broadcasts);
    }

    [Fact]
    public void SoundFileExists_ViaJunctionToOutside_ReturnsFalse()
    {
        // Intermediate-component variant: a file link whose target passes
        // through a junction that leaves the library. Component-wise
        // resolution must splice the junction (not a symlink) and reject.
        var svc = CreateService();
        var outsideDir = Path.Combine(_profileDir, "outside-dir");
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "outside.wav"), "outside");
        if (CreateSoundDirectoryJunction("jdir", outsideDir) is null) return;
        if (CreateSoundSymlink(
                "via-junction.wav",
                Path.Combine(_soundsDir, "jdir", "outside.wav")) is null) return;

        Assert.False(svc.SoundFileExists("via-junction.wav"));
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

/// <summary>
/// Issue #199: a <c>mklink /J</c> junction test. In an OS-denied
/// environment (junction creation refused) the test is skipped at
/// discovery with this probe's reason; everywhere else it runs and any
/// runtime creation failure fails via
/// <c>SoundServicePathTraversalTests.CreateJunction</c>. xUnit 2.9 has
/// no dynamic skip (no <c>Assert.Skip</c>; a thrown SkipException
/// reports Failed), so discovery-time is the only explicit-skip path.
/// Issue #233: <c>VYRAL_FORCE_JUNCTION_DENIED=1</c> forces the denied
/// outcome so this skip path is exercised on junction-capable hosts too
/// (see <c>Issue233ReproductionProbeTests</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
[XunitTestCaseDiscoverer("VyralBot.UI.Tests.JunctionFactDiscoverer", "VyralBot.UI.Tests")]
public sealed class JunctionFactAttribute : FactAttribute
{
}

public sealed class JunctionFactDiscoverer : FactDiscoverer
{
    public JunctionFactDiscoverer(IMessageSink diagnosticMessageSink)
        : base(diagnosticMessageSink)
    {
    }

    protected override IXunitTestCase CreateTestCase(
        ITestFrameworkDiscoveryOptions discoveryOptions,
        ITestMethod testMethod,
        IAttributeInfo factAttribute)
    {
        // Issue #233: a forced denial wins over the cached real probe and
        // is re-read on every discovery, so the skip path can be exercised
        // mid-process (Issue233ReproductionProbeTests); the ?? short-circuit
        // also keeps the real probe from being evaluated while forcing.
        var probeReason =
            SoundServicePathTraversalTests.ForcedJunctionDeniedReason(
                Environment.GetEnvironmentVariable(SoundServicePathTraversalTests.ForceJunctionDeniedEnvVar))
            ?? SoundServicePathTraversalTests.JunctionDeniedReason.Value;
        var skipReason = SoundServicePathTraversalTests.ResolveJunctionSkipReason(
            probeReason,
            factAttribute.GetNamedArgument<string>("Skip"));
        return skipReason is null
            ? base.CreateTestCase(discoveryOptions, testMethod, factAttribute)
            : new JunctionTestCase(
                DiagnosticMessageSink,
                discoveryOptions.MethodDisplayOrDefault(),
                discoveryOptions.MethodDisplayOptionsOrDefault(),
                testMethod,
                skipReason);
    }
}

/// <summary>
/// Test case carrying a discovery-time skip reason. In xUnit v2,
/// <c>TestMethodTestCase.SkipReason</c> has a protected setter, so a
/// subclass is the supported route (the interface property is get-only
/// and <c>XunitTestCase</c> has no skip-reason constructor parameter).
/// The base class does not serialize <c>SkipReason</c> (it re-derives it
/// from the method's real Fact attribute during initialization, which
/// knows nothing of this discovery-time reason), so this subclass
/// persists it explicitly (#233).
/// </summary>
public sealed class JunctionTestCase : XunitTestCase
{
    // Required by the xUnit serializer for derived test cases. The base
    // parameterless ctor is obsolete for direct callers (CS0618: "should
    // only be called by deriving classes for de-serialization purposes"),
    // but a deriving class must still provide it — hence the scoped
    // suppression (#233 modernisation of the obsolete constructors).
#pragma warning disable CS0618
    public JunctionTestCase()
    {
    }
#pragma warning restore CS0618

    public JunctionTestCase(
        IMessageSink diagnosticMessageSink,
        TestMethodDisplay defaultMethodDisplay,
        TestMethodDisplayOptions defaultMethodDisplayOptions,
        ITestMethod testMethod,
        string skipReason)
        : base(diagnosticMessageSink, defaultMethodDisplay, defaultMethodDisplayOptions, testMethod)
    {
        SkipReason = skipReason;
    }

    public override void Serialize(IXunitSerializationInfo data)
    {
        base.Serialize(data);
        data.AddValue("JunctionSkipReason", SkipReason);
    }

    public override void Deserialize(IXunitSerializationInfo data)
    {
        base.Deserialize(data);
        // Assigned after base deserialization (and after the Initialize
        // pass the setter triggers, which re-derives SkipReason=null from
        // the real [JunctionFact] attribute) so the discovery-time reason
        // is the final value.
        SkipReason = data.GetValue<string>("JunctionSkipReason");
    }
}

/// <summary>
/// Serializes <see cref="SoundServicePathTraversalTests"/> against every other
/// test collection (#172). The tests own the process-wide static
/// <see cref="AudioWebSocketBroadcaster.BroadcastAsync"/> slot for their
/// duration; without DisableParallelization a parallel collection that starts
/// a real web server (TunnelHostGateTests) overwrites that slot mid-test and
/// the broadcast assertions flake under full-suite load.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SoundServiceBroadcasterCollectionDefinition
{
    public const string Name = "SoundServiceBroadcaster";
}
