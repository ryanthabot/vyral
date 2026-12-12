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
/// Regression tests for issue #88: <see cref="ProfileService.ImportProfileAsync"/>
/// validates only the FIRST archive entry whose file name is "profile.json"
/// (#71). Because <see cref="ZipArchiveEntry.Name"/> strips any directory, a
/// crafted ZIP can put a valid nested decoy (<c>sub/profile.json</c>) first so
/// validation passes on the decoy, while a second, unchecked root
/// <c>profile.json</c> carrying a traversal name (<c>../victim</c>) extracts
/// to the real top-level profile file. Later, <c>GetProfilesAsync</c> returns
/// that poisoned <see cref="Profile.Name"/> and the switch/delete callers pass
/// it straight to recursive delete outside the profiles root.
/// Every profile.json/name-bearing entry must be covered by validation (or
/// extraction restricted to a single validated root profile.json) before
/// anything is extracted; legitimate exports (one root profile.json plus
/// payload files) must import unchanged.
/// </summary>
public class ProfileImportNestedEntryTests : IDisposable
{
    private const string GoodName = "Good_Name-1";
    private const string PoisonName = "../victim";

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "vyral-profile-import-nested-" + Guid.NewGuid().ToString("N"));
    private readonly string _profilesRoot;
    private readonly string _zipDir;
    private readonly string _victimDir;

    public ProfileImportNestedEntryTests()
    {
        _profilesRoot = Path.Combine(_root, "profiles");
        _zipDir = Path.Combine(_root, "zips");
        // "../victim" relative to the profiles root: a directory OUTSIDE it
        // that a poisoned switch/delete would recursively delete.
        _victimDir = Path.Combine(_root, "victim");
        Directory.CreateDirectory(_profilesRoot);
        Directory.CreateDirectory(_zipDir);
        Directory.CreateDirectory(_victimDir);
        File.WriteAllText(Path.Combine(_victimDir, "sentinel.txt"), "keep-me");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Builds a ProfileService whose storage root is the temp dir (same
    /// approach as ProfileImportPathTraversalTests — the public constructor
    /// hard-wires %LOCALAPPDATA%\VyralBot).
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

    private static string ProfileJson(string name) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["Name"] = name,
        ["DisplayName"] = "Crafted",
        ["CreatedAt"] = DateTime.UtcNow,
        ["LastUsedAt"] = DateTime.UtcNow,
    });

    /// <summary>Creates a ZIP with one profile.json-shaped entry per (entryPath, profileName).</summary>
    private string CreateBackupZip(params (string EntryPath, string ProfileName)[] profileEntries)
    {
        var zipPath = Path.Combine(_zipDir, Guid.NewGuid().ToString("N") + ".zip");
        using (var fs = File.Create(zipPath))
        using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            foreach (var (entryPath, profileName) in profileEntries)
            {
                var entry = archive.CreateEntry(entryPath);
                using var w = new StreamWriter(entry.Open(), Encoding.UTF8);
                w.Write(ProfileJson(profileName));
            }
        }
        return zipPath;
    }

    /// <summary>Valid control: the shape ExportProfileAsync actually produces — one root profile.json plus payload files, including in subdirectories.</summary>
    private string CreateLegitimateBackupZip()
    {
        var zipPath = Path.Combine(_zipDir, Guid.NewGuid().ToString("N") + ".zip");
        using (var fs = File.Create(zipPath))
        using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("profile.json");
            using (var w = new StreamWriter(entry.Open(), Encoding.UTF8)) w.Write(ProfileJson(GoodName));
            var payload = archive.CreateEntry("data/note.txt");
            using (var w = new StreamWriter(payload.Open(), Encoding.UTF8)) w.Write("payload");
            var db = archive.CreateEntry("data/vyralbot.db");
            using (var w = new StreamWriter(db.Open(), Encoding.UTF8)) w.Write("db-bytes");
        }
        return zipPath;
    }

    private void AssertRefusedCleanly(Exception? ex)
    {
        Assert.IsType<InvalidOperationException>(ex);
        Assert.False(Directory.EnumerateFileSystemEntries(_profilesRoot).Any(),
            "Refused import must not extract anything (no partial profile directory)");
        Assert.True(File.Exists(Path.Combine(_victimDir, "sentinel.txt")),
            "Victim directory outside the profiles root must be untouched");
    }

    [Fact]
    public async Task ImportProfileAsync_ValidNestedDecoyFirst_RootPoisonName_RefusedAndNothingExtracted()
    {
        // The verified #88 mechanism: the nested decoy is the first entry
        // named "profile.json", so #71 validation approves ITS valid name;
        // the poisoned root entry then lands unchecked at the profile's
        // real top-level profile.json.
        var svc = CreateIsolatedService();
        var zipPath = CreateBackupZip(
            ("sub/profile.json", GoodName),
            ("profile.json", PoisonName));

        var ex = await Record.ExceptionAsync(() => svc.ImportProfileAsync(zipPath));

        AssertRefusedCleanly(ex);
    }

    [Fact]
    public async Task ImportProfileAsync_RootValidFirst_NestedPoisonName_RefusedAndNothingExtracted()
    {
        var svc = CreateIsolatedService();
        var zipPath = CreateBackupZip(
            ("profile.json", GoodName),
            ("sub/profile.json", PoisonName));

        var ex = await Record.ExceptionAsync(() => svc.ImportProfileAsync(zipPath));

        AssertRefusedCleanly(ex);
    }

    [Theory]
    [InlineData("profile.json")]
    [InlineData("./profile.json")]
    [InlineData("sub/../profile.json")]
    [InlineData("PROFILE.JSON")]
    public async Task ImportProfileAsync_SecondEntryNormalizingToRoot_SecondPoisonName_RefusedAndNothingExtracted(string secondEntryPath)
    {
        // A second entry that resolves to the same destination file as the
        // validated root must be refused up front — not collide mid-extraction.
        var svc = CreateIsolatedService();
        var zipPath = CreateBackupZip(
            ("profile.json", GoodName),
            (secondEntryPath, PoisonName));

        var ex = await Record.ExceptionAsync(() => svc.ImportProfileAsync(zipPath));

        AssertRefusedCleanly(ex);
    }

    [Fact]
    public async Task ImportProfileAsync_NestedOnlyProfileJson_NoRootEntry_RefusedAndNothingExtracted()
    {
        // A nested-only profile.json is not a legitimate export shape (Export
        // puts profile.json at the ZIP root); it must not be treated as the
        // profile root.
        var svc = CreateIsolatedService();
        var zipPath = CreateBackupZip(("sub/profile.json", GoodName));

        var ex = await Record.ExceptionAsync(() => svc.ImportProfileAsync(zipPath));

        AssertRefusedCleanly(ex);
    }

    [Fact]
    public async Task ImportProfileAsync_LegitimateExportShape_ImportsUnchanged()
    {
        var svc = CreateIsolatedService();
        var zipPath = CreateLegitimateBackupZip();

        var profile = await svc.ImportProfileAsync(zipPath);

        Assert.Equal(GoodName, profile.Name);
        Assert.True(File.Exists(Path.Combine(_profilesRoot, GoodName, "profile.json")));
        Assert.True(File.Exists(Path.Combine(_profilesRoot, GoodName, "data", "note.txt")));
        Assert.True(File.Exists(Path.Combine(_profilesRoot, GoodName, "data", "vyralbot.db")));
        Assert.True(File.Exists(Path.Combine(_victimDir, "sentinel.txt")));
    }
}
