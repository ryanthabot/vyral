using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using VyralBot.Core.Models;
using VyralBot.Core.Services.Profiles;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression tests for issue #17: <see cref="ProfileService.ImportProfileAsync"/>
/// deserializes profile.json from the picked backup ZIP and feeds the contained
/// name straight into GetProfilePath / ZipFile.ExtractToDirectory without the
/// ^[a-zA-Z0-9_-]+$ validation CreateProfileAsync applies. A crafted backup
/// whose Name contains separators, .. segments or a rooted path must be refused
/// before anything is extracted; legitimate names must import exactly as before.
/// </summary>
public class ProfileImportPathTraversalTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "vyral-profile-import-" + Guid.NewGuid().ToString("N"));
    private readonly string _profilesRoot;
    private readonly string _zipDir;

    public ProfileImportPathTraversalTests()
    {
        _profilesRoot = Path.Combine(_root, "profiles");
        _zipDir = Path.Combine(_root, "zips");
        Directory.CreateDirectory(_profilesRoot);
        Directory.CreateDirectory(_zipDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Builds a ProfileService whose storage root is the temp dir. The public
    /// constructor hard-wires %LOCALAPPDATA%\VyralBot and runs legacy migration
    /// (see Wave10PinValidationTests), so create it uninitialized and set the
    /// storage fields directly — ImportProfileAsync only touches those.
    /// </summary>
    private ProfileService CreateIsolatedService()
    {
        var svc = (ProfileService)RuntimeHelpers.GetUninitializedObject(typeof(ProfileService));
        SetField(svc, "_logger", NullLogger<ProfileService>.Instance);
        SetField(svc, "_profilesRootPath", _profilesRoot);
        SetField(svc, "_currentProfilePath", Path.Combine(_root, "current_profile.txt"));
        return svc;
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = typeof(ProfileService).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"ProfileService.{name} moved — update the import tests");
        field.SetValue(target, value);
    }

    private string CreateBackupZip(string profileName)
    {
        var zipPath = Path.Combine(_zipDir, Guid.NewGuid().ToString("N") + ".zip");
        var json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["Name"] = profileName,
            ["DisplayName"] = "Crafted",
            ["CreatedAt"] = DateTime.UtcNow,
            ["LastUsedAt"] = DateTime.UtcNow,
        });
        using (var fs = File.Create(zipPath))
        using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("profile.json");
            using (var w = new StreamWriter(entry.Open(), Encoding.UTF8)) w.Write(json);
            var payload = archive.CreateEntry("pwned.txt");
            using (var w = new StreamWriter(payload.Open(), Encoding.UTF8)) w.Write("pwned");
        }
        return zipPath;
    }

    [Theory]
    [InlineData("../escaped")]
    [InlineData(@"..\escaped")]
    [InlineData("..")]
    [InlineData("../")]
    [InlineData("sub/evil")]
    [InlineData(@"sub\evil")]
    [InlineData("evil name")]
    [InlineData("")]
    public async Task ImportProfileAsync_TraversalName_RefusedAndNothingExtractedOutsideProfilesRoot(string name)
    {
        var svc = CreateIsolatedService();
        var zipPath = CreateBackupZip(name);

        var ex = await Record.ExceptionAsync(() => svc.ImportProfileAsync(zipPath));

        Assert.False(File.Exists(Path.Combine(_root, "escaped", "pwned.txt")),
            "Import must not extract outside the profiles root");
        Assert.False(File.Exists(Path.Combine(_root, "pwned.txt")),
            "Import must not extract into the data root");
        Assert.NotNull(ex);
        Assert.False(Directory.EnumerateFileSystemEntries(_profilesRoot).Any(),
            "Refused import must not create anything under the profiles root (no subdir/profile from a separator name)");
    }

    [Fact]
    public async Task ImportProfileAsync_RootedName_RefusedAndNothingExtractedThere()
    {
        var svc = CreateIsolatedService();
        var rootedTarget = Path.Combine(_root, "abs-escaped");
        var zipPath = CreateBackupZip(rootedTarget);

        var ex = await Record.ExceptionAsync(() => svc.ImportProfileAsync(zipPath));

        Assert.False(File.Exists(Path.Combine(rootedTarget, "pwned.txt")),
            "Import must not extract to a rooted path taken from profile.json");
        Assert.NotNull(ex);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_profilesRoot));
    }

    [Fact]
    public async Task ImportProfileAsync_LegitimateName_ImportsInsideProfilesRoot()
    {
        var svc = CreateIsolatedService();
        const string name = "Good_Name-1";
        var zipPath = CreateBackupZip(name);

        var profile = await svc.ImportProfileAsync(zipPath);

        Assert.Equal(name, profile.Name);
        Assert.True(File.Exists(Path.Combine(_profilesRoot, name, "profile.json")));
        Assert.True(File.Exists(Path.Combine(_profilesRoot, name, "pwned.txt")));
    }
}
