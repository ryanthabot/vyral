using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #17: <c>ProfileService.ImportProfileAsync</c> must not trust the
/// <c>Name</c> inside a backup ZIP's profile.json as a filesystem path.
/// <c>CreateProfileAsync</c> already restricts names to
/// <c>^[a-zA-Z0-9_-]+$</c>, but the import path fed the ZIP-supplied name
/// straight into <c>GetProfilePath</c> / <c>ZipFile.ExtractToDirectory</c>,
/// so a crafted backup (e.g. <c>Name = "../evil"</c>) extracts the whole
/// archive outside the profiles root.
///
/// Seam note: ProfileService's constructor hard-wires the real
/// %LOCALAPPDATA%\VyralBot root and runs legacy migration against it
/// (see Wave10PinValidationTests), so this test builds the service with
/// <see cref="RuntimeHelpers.GetUninitializedObject"/> and points its
/// private path fields at a throwaway temp root — real profile data is
/// never read, moved, or written.
/// </summary>
public class ProfileImportPathTraversalTests : IDisposable
{
    private readonly string _tempRoot =
        Path.Combine(Path.GetTempPath(), "vyral-issue17-" + Guid.NewGuid().ToString("N"));
    private readonly string _profilesRoot;

    public ProfileImportPathTraversalTests()
    {
        _profilesRoot = Path.Combine(_tempRoot, "profiles");
        Directory.CreateDirectory(_profilesRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of the throwaway temp tree.
        }
    }

    private VyralBot.Core.Services.Profiles.ProfileService CreateService()
    {
        var service = (VyralBot.Core.Services.Profiles.ProfileService)
            RuntimeHelpers.GetUninitializedObject(
                typeof(VyralBot.Core.Services.Profiles.ProfileService));

        void SetField(string name, object? value) =>
            typeof(VyralBot.Core.Services.Profiles.ProfileService)
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, value);

        SetField("_logger", NullLogger<VyralBot.Core.Services.Profiles.ProfileService>.Instance);
        SetField("_eventBus", null);
        SetField("_profilesRootPath", _profilesRoot);
        SetField("_currentProfilePath", Path.Combine(_tempRoot, "current_profile.txt"));
        SetField("_currentProfile", null);

        return service;
    }

    private string CreateBackupZip(string profileName)
    {
        var zipPath = Path.Combine(_tempRoot, Guid.NewGuid().ToString("N") + ".zip");
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);

        var profileJson = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["Name"] = profileName,
            ["DisplayName"] = profileName,
        });
        var profileEntry = archive.CreateEntry("profile.json");
        using (var writer = new StreamWriter(profileEntry.Open()))
            writer.Write(profileJson);

        var markerEntry = archive.CreateEntry("marker.txt");
        using (var writer = new StreamWriter(markerEntry.Open()))
            writer.Write("extracted");

        return zipPath;
    }

    [Fact]
    public async Task Import_TraversalName_ThrowsAndDoesNotExtractOutsideProfilesRoot()
    {
        // "../evil" resolves to <tempRoot>/evil — OUTSIDE <tempRoot>/profiles.
        var zipPath = CreateBackupZip("../evil");
        var service = CreateService();

        await Assert.ThrowsAsync<ArgumentException>(
            () => service.ImportProfileAsync(zipPath));

        var escapeDir = Path.GetFullPath(Path.Combine(_profilesRoot, "..", "evil"));
        Assert.False(Directory.Exists(escapeDir),
            $"Import extracted outside the profiles root to '{escapeDir}'");
        Assert.False(File.Exists(Path.Combine(escapeDir, "marker.txt")));
    }

    [Theory]
    [InlineData("..\\evil")]
    [InlineData("sub/evil")]
    [InlineData("sub\\evil")]
    [InlineData("..")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("evil.txt")]
    [InlineData("evil profile")]
    public async Task Import_InvalidName_ThrowsAndExtractsNothing(string badName)
    {
        var zipPath = CreateBackupZip(badName);
        var service = CreateService();

        await Assert.ThrowsAsync<ArgumentException>(
            () => service.ImportProfileAsync(zipPath));

        // Nothing may be created or extracted: no new directory under the
        // profiles root, and (for "../evil"-style names) nothing outside it.
        Assert.Empty(Directory.GetDirectories(_profilesRoot));
        Assert.Empty(Directory.GetFiles(_profilesRoot));
    }

    [Fact]
    public async Task Import_RootedName_ThrowsAndDoesNotExtractToRootedPath()
    {
        // A rooted Name makes Path.Combine discard the profiles root entirely.
        var rootedTarget = Path.Combine(_tempRoot, "rooted_evil");
        var zipPath = CreateBackupZip(rootedTarget);
        var service = CreateService();

        await Assert.ThrowsAsync<ArgumentException>(
            () => service.ImportProfileAsync(zipPath));

        Assert.False(Directory.Exists(rootedTarget),
            $"Import extracted to the rooted path '{rootedTarget}'");
    }

    [Fact]
    public async Task Import_NullName_IsRefusedAndExtractsNothing()
    {
        // profile.json with an explicit null Name. Deserialization may refuse
        // it before the name check runs — either way nothing is extracted.
        var zipPath = Path.Combine(_tempRoot, Guid.NewGuid().ToString("N") + ".zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("profile.json");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("{\"Name\":null,\"DisplayName\":\"x\"}");
        }
        var service = CreateService();

        var ex = await Record.ExceptionAsync(() => service.ImportProfileAsync(zipPath));

        Assert.NotNull(ex);
        Assert.Empty(Directory.GetDirectories(_profilesRoot));
    }

    [Fact]
    public async Task Import_AlreadyExistsProfile_RefusalUnchanged()
    {
        Directory.CreateDirectory(Path.Combine(_profilesRoot, "good_profile-1"));
        var zipPath = CreateBackupZip("good_profile-1");
        var service = CreateService();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ImportProfileAsync(zipPath));

        Assert.Contains("already exists", ex.Message);
        Assert.False(File.Exists(Path.Combine(_profilesRoot, "good_profile-1", "marker.txt")));
    }

    [Fact]
    public async Task Import_ValidName_ImportsUnderProfilesRoot()
    {
        // Control: the harness itself works and legitimate imports are unaffected.
        var zipPath = CreateBackupZip("good_profile-1");
        var service = CreateService();

        var profile = await service.ImportProfileAsync(zipPath);

        Assert.Equal("good_profile-1", profile.Name);
        Assert.True(File.Exists(Path.Combine(_profilesRoot, "good_profile-1", "marker.txt")));
        Assert.True(File.Exists(Path.Combine(_profilesRoot, "good_profile-1", "profile.json")));
    }
}
