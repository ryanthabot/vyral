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
/// Regression tests for issue #125 (follow-ups from PR #103):
/// 1. <see cref="ProfileService"/> validates ZIP entry names at import
///    (#88/#103), but already-on-disk profile dirs whose contained
///    <see cref="Profile.Name"/> is poisoned (e.g. "../victim") are trusted by
///    GetProfilesAsync / SwitchProfileAsync / DeleteProfileAsync — a planted
///    traversal name escapes the profiles root on switch/delete (recursive
///    delete). On-disk names must be validated at enumeration/switch/delete.
/// 2. Duplicate ZIP entries (duplicate payload destinations, including
///    normalizing/case variants) must be refused deterministically before
///    extraction instead of colliding mid-extraction with partial state.
/// Legitimate profiles must behave exactly as before.
/// </summary>
public class ProfileOnDiskNameValidationTests : IDisposable
{
    private const string GoodName = "Good_Name-1";
    private const string PoisonName = "../victim";

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "vyral-profile-ondisk-" + Guid.NewGuid().ToString("N"));
    private readonly string _profilesRoot;
    private readonly string _zipDir;
    private readonly string _victimDir;
    private readonly string _currentProfilePath;

    public ProfileOnDiskNameValidationTests()
    {
        _profilesRoot = Path.Combine(_root, "profiles");
        _zipDir = Path.Combine(_root, "zips");
        // "../victim" relative to the profiles root: OUTSIDE it.
        _victimDir = Path.Combine(_root, "victim");
        _currentProfilePath = Path.Combine(_root, "current_profile.txt");
        Directory.CreateDirectory(_profilesRoot);
        Directory.CreateDirectory(_zipDir);
        Directory.CreateDirectory(_victimDir);
        File.WriteAllText(Path.Combine(_victimDir, "sentinel.txt"), "keep-me");
        File.WriteAllText(Path.Combine(_victimDir, "profile.json"), ProfileJson("victim"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private ProfileService CreateIsolatedService()
    {
        var svc = (ProfileService)RuntimeHelpers.GetUninitializedObject(typeof(ProfileService));
        SetField(svc, "_logger", NullLogger<ProfileService>.Instance);
        SetField(svc, "_profilesRootPath", _profilesRoot);
        SetField(svc, "_currentProfilePath", _currentProfilePath);
        return svc;
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = typeof(ProfileService).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"ProfileService.{name} moved — update the on-disk tests");
        field.SetValue(target, value);
    }

    private static string ProfileJson(string name) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["Name"] = name,
        ["DisplayName"] = "Crafted",
        ["CreatedAt"] = DateTime.UtcNow,
        ["LastUsedAt"] = DateTime.UtcNow,
    });

    private void PlantOnDiskProfile(string dirName, string containedName)
    {
        var dir = Path.Combine(_profilesRoot, dirName);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "profile.json"), ProfileJson(containedName));
    }

    // ---- 1. On-disk poisoned Name ----

    [Fact]
    public async Task GetProfilesAsync_PoisonedOnDiskName_Quarantined_LegitimateStillListed()
    {
        var svc = CreateIsolatedService();
        PlantOnDiskProfile(GoodName, GoodName);
        // Directory name is innocuous; the Name inside profile.json is the poison.
        PlantOnDiskProfile("innocent-looking", PoisonName);

        var profiles = (await svc.GetProfilesAsync()).ToList();

        Assert.Contains(profiles, p => p.Name == GoodName);
        Assert.DoesNotContain(profiles, p => p.Name == PoisonName);
        Assert.DoesNotContain(profiles, p => p.Name.Contains(".."));
    }

    [Theory]
    [InlineData("../victim")]
    [InlineData(@"..\victim")]
    [InlineData("sub/evil")]
    [InlineData("evil name")]
    [InlineData("")]
    public async Task GetProfilesAsync_InvalidOnDiskName_Quarantined(string containedName)
    {
        var svc = CreateIsolatedService();
        PlantOnDiskProfile("somedir", containedName);

        var profiles = (await svc.GetProfilesAsync()).ToList();

        Assert.Empty(profiles);
    }

    [Fact]
    public async Task GetProfilesAsync_ContainedNameValidButMismatchedToDirectory_Quarantined()
    {
        // App-created profiles always have Name == directory name; a mismatch
        // (hand-planted or hand-edited) must not be handed out as a switchable
        // profile whose name resolves to a different directory than the one
        // enumerated.
        var svc = CreateIsolatedService();
        PlantOnDiskProfile("somedir", "OtherValid-1");

        var profiles = (await svc.GetProfilesAsync()).ToList();

        Assert.Empty(profiles);
    }

    [Fact]
    public async Task SwitchProfileAsync_PoisonedName_RefusedNoTraversalNoCurrentWrite()
    {
        var svc = CreateIsolatedService();
        File.WriteAllText(_currentProfilePath, GoodName);

        var ex = await Record.ExceptionAsync(() => svc.SwitchProfileAsync(PoisonName));

        Assert.NotNull(ex);
        Assert.Equal(GoodName, File.ReadAllText(_currentProfilePath).Trim());
        Assert.True(File.Exists(Path.Combine(_victimDir, "sentinel.txt")));
    }

    [Theory]
    [InlineData("../victim")]
    [InlineData(@"..\victim")]
    [InlineData("sub/../../victim")]
    public async Task DeleteProfileAsync_PoisonedName_RefusedVictimSurvives(string name)
    {
        var svc = CreateIsolatedService();

        var ex = await Record.ExceptionAsync(() => svc.DeleteProfileAsync(name));

        Assert.NotNull(ex);
        Assert.True(File.Exists(Path.Combine(_victimDir, "sentinel.txt")),
            "Delete with a traversal name must never recursively delete outside the profiles root");
        Assert.True(Directory.Exists(_victimDir));
    }

    [Fact]
    public async Task SwitchAndDelete_LegitimateProfile_BehaveAsBefore()
    {
        var svc = CreateIsolatedService();
        PlantOnDiskProfile(GoodName, GoodName);

        await svc.SwitchProfileAsync(GoodName);
        Assert.Equal(GoodName, File.ReadAllText(_currentProfilePath).Trim());

        await svc.DeleteProfileAsync(GoodName);
        Assert.False(Directory.Exists(Path.Combine(_profilesRoot, GoodName)));
        Assert.True(File.Exists(Path.Combine(_victimDir, "sentinel.txt")));
    }

    // ---- 2. Duplicate ZIP entries ----

    private string CreateZip(params (string EntryPath, string Content)[] entries)
    {
        var zipPath = Path.Combine(_zipDir, Guid.NewGuid().ToString("N") + ".zip");
        using (var fs = File.Create(zipPath))
        using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            foreach (var (entryPath, content) in entries)
            {
                var entry = archive.CreateEntry(entryPath);
                if (entryPath.EndsWith('/'))
                    continue; // directory entry: no payload (a UTF-8 BOM counts as data)
                using var w = new StreamWriter(entry.Open(), Encoding.UTF8);
                w.Write(content);
            }
        }
        return zipPath;
    }

    private void AssertImportRefusedCleanly(Exception? ex)
    {
        Assert.IsType<InvalidOperationException>(ex);
        Assert.False(Directory.EnumerateFileSystemEntries(_profilesRoot).Any(),
            "Refused import must not extract anything (no partial profile directory)");
        Assert.True(File.Exists(Path.Combine(_victimDir, "sentinel.txt")));
    }

    [Fact]
    public async Task ImportProfileAsync_DuplicatePayloadEntries_RefusedCleanly()
    {
        var svc = CreateIsolatedService();
        var zipPath = CreateZip(
            ("profile.json", ProfileJson(GoodName)),
            ("data/note.txt", "first"),
            ("data/note.txt", "second"));

        var ex = await Record.ExceptionAsync(() => svc.ImportProfileAsync(zipPath));

        AssertImportRefusedCleanly(ex);
    }

    [Theory]
    [InlineData("data/note.txt", "./data/note.txt")]
    [InlineData("data/note.txt", "data/./note.txt")]
    [InlineData("data/note.txt", "x/../data/note.txt")]
    [InlineData("data/note.txt", "DATA/NOTE.TXT")]
    public async Task ImportProfileAsync_DuplicatePayloadViaNormalizingVariant_RefusedCleanly(
        string first, string second)
    {
        var svc = CreateIsolatedService();
        var zipPath = CreateZip(
            ("profile.json", ProfileJson(GoodName)),
            (first, "first"),
            (second, "second"));

        var ex = await Record.ExceptionAsync(() => svc.ImportProfileAsync(zipPath));

        AssertImportRefusedCleanly(ex);
    }

    [Fact]
    public async Task ImportProfileAsync_DuplicateRootProfileJsonBothValid_RefusedCleanly()
    {
        var svc = CreateIsolatedService();
        var zipPath = CreateZip(
            ("profile.json", ProfileJson(GoodName)),
            ("profile.json", ProfileJson("Other_Name-2")));

        var ex = await Record.ExceptionAsync(() => svc.ImportProfileAsync(zipPath));

        AssertImportRefusedCleanly(ex);
    }

    [Fact]
    public async Task ImportProfileAsync_LegitimateZipWithSubdirectoryPayload_ImportsUnchanged()
    {
        var svc = CreateIsolatedService();
        var zipPath = CreateZip(
            ("profile.json", ProfileJson(GoodName)),
            ("data/note.txt", "payload"),
            ("data/sub/other.txt", "other"));

        var profile = await svc.ImportProfileAsync(zipPath);

        Assert.Equal(GoodName, profile.Name);
        Assert.True(File.Exists(Path.Combine(_profilesRoot, GoodName, "profile.json")));
        Assert.True(File.Exists(Path.Combine(_profilesRoot, GoodName, "data", "note.txt")));
        Assert.True(File.Exists(Path.Combine(_profilesRoot, GoodName, "data", "sub", "other.txt")));
    }

    [Fact]
    public async Task ImportProfileAsync_LegitimateZipWithDirectoryEntries_ImportsUnchanged()
    {
        // ExportProfileAsync (ZipFile.CreateFromDirectory) emits explicit
        // directory entries; repeated directory entries are not duplicate
        // payload files and must not be refused.
        var svc = CreateIsolatedService();
        var zipPath = CreateZip(
            ("profile.json", ProfileJson(GoodName)),
            ("data/", ""),
            ("data/", ""),
            ("data/note.txt", "payload"));

        var profile = await svc.ImportProfileAsync(zipPath);

        Assert.Equal(GoodName, profile.Name);
        Assert.True(File.Exists(Path.Combine(_profilesRoot, GoodName, "data", "note.txt")));
    }
}
