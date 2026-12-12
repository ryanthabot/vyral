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
using VyralBot.Core.Services.Profiles;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression tests for issue #167 (follow-ups of PR #155 / issues #103/#125,
/// all in <see cref="ProfileService"/>):
/// 1. ImportProfileAsync's upfront pass catches escapes and exact duplicate
///    destinations, but crafted ZIPs with (a) file-vs-directory prefix
///    conflicts ("a" plus "a/b.txt"), (b) all-dot/all-space segments
///    ("a/.../b.txt", "...", " . ") that Win32 trims at extraction, or
///    (c) ADS colons ("note.txt:hidden") only fail mid-ExtractToDirectory —
///    after a partial profile is on disk (or silently create ADS). All three
///    must be refused up front with InvalidOperationException, nothing extracted.
/// 2. GetCurrentProfileAsync trusts the Name inside the current profile's
///    profile.json without comparing it to the directory/current_profile.txt
///    name that selected it; a valid-but-mismatched Name becomes the current
///    profile and later saves write to a sibling directory. It must fall back
///    to the selecting name instead of adopting the contained one.
/// 3. Trailing dot/space duplicate entries and the GetProfilePath backstop
///    (GetProfileDataPath/GetProfileCredentialsPath with traversal names)
///    are pinned permanently. Legitimate shapes must behave exactly as before.
/// </summary>
public class ProfileImportHardeningIssue167Tests : IDisposable
{
    private const string GoodName = "Good_Name-1";
    private const string Alice = "alice";

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "vyral-profile-167-" + Guid.NewGuid().ToString("N"));
    private readonly string _profilesRoot;
    private readonly string _zipDir;
    private readonly string _victimDir;
    private readonly string _currentProfilePath;

    public ProfileImportHardeningIssue167Tests()
    {
        _profilesRoot = Path.Combine(_root, "profiles");
        _zipDir = Path.Combine(_root, "zips");
        _victimDir = Path.Combine(_root, "victim");
        _currentProfilePath = Path.Combine(_root, "current_profile.txt");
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
            ?? throw new InvalidOperationException($"ProfileService.{name} moved — update the #167 tests");
        field.SetValue(target, value);
    }

    private static string ProfileJson(string name) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["Name"] = name,
        ["DisplayName"] = "Crafted",
        ["CreatedAt"] = DateTime.UtcNow,
        ["LastUsedAt"] = DateTime.UtcNow,
    });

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
                    continue;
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
        Assert.True(File.Exists(Path.Combine(_victimDir, "sentinel.txt")),
            "Victim directory outside the profiles root must be untouched");
    }

    // ---- 1a. File-vs-directory prefix conflicts ----

    [Fact]
    public async Task ImportProfileAsync_FileThenNestedUnderIt_RefusedCleanly()
    {
        var svc = CreateIsolatedService();
        var zipPath = CreateZip(
            ("profile.json", ProfileJson(GoodName)),
            ("a", "file-a"),
            ("a/b.txt", "nested"));

        var ex = await Record.ExceptionAsync(() => svc.ImportProfileAsync(zipPath));

        AssertImportRefusedCleanly(ex);
    }

    [Fact]
    public async Task ImportProfileAsync_NestedThenFileAboveIt_RefusedCleanly()
    {
        var svc = CreateIsolatedService();
        var zipPath = CreateZip(
            ("profile.json", ProfileJson(GoodName)),
            ("a/b.txt", "nested"),
            ("a", "file-a"));

        var ex = await Record.ExceptionAsync(() => svc.ImportProfileAsync(zipPath));

        AssertImportRefusedCleanly(ex);
    }

    [Fact]
    public async Task ImportProfileAsync_FilePrefixCaseVariant_RefusedCleanly()
    {
        var svc = CreateIsolatedService();
        var zipPath = CreateZip(
            ("profile.json", ProfileJson(GoodName)),
            ("A", "file-a"),
            ("a/b.txt", "nested"));

        var ex = await Record.ExceptionAsync(() => svc.ImportProfileAsync(zipPath));

        AssertImportRefusedCleanly(ex);
    }

    [Fact]
    public async Task ImportProfileAsync_FileThenDirectoryUnderIt_RefusedCleanly()
    {
        var svc = CreateIsolatedService();
        var zipPath = CreateZip(
            ("profile.json", ProfileJson(GoodName)),
            ("a", "file-a"),
            ("a/b/", ""));

        var ex = await Record.ExceptionAsync(() => svc.ImportProfileAsync(zipPath));

        AssertImportRefusedCleanly(ex);
    }

    // ---- 1b. All-dot / all-space segments ----

    [Theory]
    [InlineData("a/.../b.txt")]
    [InlineData("...")]
    [InlineData("a/ . /b.txt")]
    [InlineData("data/ /note.txt")]
    [InlineData(" . ")]
    public async Task ImportProfileAsync_AllDotOrSpaceSegment_RefusedCleanly(string entryPath)
    {
        var svc = CreateIsolatedService();
        var zipPath = CreateZip(
            ("profile.json", ProfileJson(GoodName)),
            (entryPath, "payload"));

        var ex = await Record.ExceptionAsync(() => svc.ImportProfileAsync(zipPath));

        AssertImportRefusedCleanly(ex);
    }

    // ---- 1c. ADS colons ----

    [Theory]
    [InlineData("note.txt:hidden")]
    [InlineData("data/note.txt:hidden")]
    [InlineData("data/note.txt:evil")]
    [InlineData("a:b/c.txt")]
    public async Task ImportProfileAsync_AdsColonInEntryName_RefusedCleanly(string entryPath)
    {
        var svc = CreateIsolatedService();
        var zipPath = CreateZip(
            ("profile.json", ProfileJson(GoodName)),
            (entryPath, "payload"));

        var ex = await Record.ExceptionAsync(() => svc.ImportProfileAsync(zipPath));

        AssertImportRefusedCleanly(ex);
    }

    // ---- 3a. Trailing dot/space duplicate destinations ----

    [Theory]
    [InlineData("data/note.txt", "data/note.txt.")]
    [InlineData("data/note.txt.", "data/note.txt")]
    [InlineData("data/note.txt", "data/note.txt ")]
    [InlineData("data/note.txt ", "data/note.txt")]
    public async Task ImportProfileAsync_TrailingDotSpaceDuplicate_RefusedCleanly(string first, string second)
    {
        var svc = CreateIsolatedService();
        var zipPath = CreateZip(
            ("profile.json", ProfileJson(GoodName)),
            (first, "first"),
            (second, "second"));

        var ex = await Record.ExceptionAsync(() => svc.ImportProfileAsync(zipPath));

        AssertImportRefusedCleanly(ex);
    }

    // ---- Legitimate shapes unchanged ----

    [Fact]
    public async Task ImportProfileAsync_LegitimateNestedProfile_ImportsUnchanged()
    {
        var svc = CreateIsolatedService();
        var zipPath = CreateZip(
            ("profile.json", ProfileJson(GoodName)),
            ("data/", ""),
            ("data/note.txt", "payload"),
            ("data/sub/other.txt", "other"));

        var profile = await svc.ImportProfileAsync(zipPath);

        Assert.Equal(GoodName, profile.Name);
        Assert.True(File.Exists(Path.Combine(_profilesRoot, GoodName, "data", "note.txt")));
        Assert.True(File.Exists(Path.Combine(_profilesRoot, GoodName, "data", "sub", "other.txt")));
    }

    // ---- 2. GetCurrentProfileAsync contained-Name validation ----

    private void PlantCurrentProfileDir(string dirName, string containedName)
    {
        var dir = Path.Combine(_profilesRoot, dirName);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "profile.json"), ProfileJson(containedName));
        File.WriteAllText(_currentProfilePath, dirName);
    }

    [Fact]
    public async Task GetCurrentProfileAsync_ValidButMismatchedContainedName_NotAdoptedNoSiblingWrite()
    {
        var svc = CreateIsolatedService();
        PlantCurrentProfileDir(Alice, "bob");

        var ex = await Record.ExceptionAsync(async () =>
            await svc.GetCurrentProfileAsync());
        Assert.Null(ex);

        var profile = await svc.GetCurrentProfileAsync();
        Assert.Equal(Alice, profile.Name);
        Assert.False(Directory.Exists(Path.Combine(_profilesRoot, "bob")),
            "Mismatched contained name must never cause a write into a sibling profile directory");
    }

    [Theory]
    [InlineData("../victim")]
    [InlineData("evil name")]
    [InlineData("")]
    public async Task GetCurrentProfileAsync_InvalidContainedName_FallsBackToSelectingName(string containedName)
    {
        var svc = CreateIsolatedService();
        PlantCurrentProfileDir(Alice, containedName);

        var ex = await Record.ExceptionAsync(async () =>
            await svc.GetCurrentProfileAsync());
        Assert.Null(ex);

        var profile = await svc.GetCurrentProfileAsync();
        Assert.Equal(Alice, profile.Name);
        Assert.True(File.Exists(Path.Combine(_victimDir, "sentinel.txt")));
        Assert.False(File.Exists(Path.Combine(_victimDir, "profile.json")),
            "Invalid contained name must never be used as a path");
    }

    [Fact]
    public async Task GetCurrentProfileAsync_MatchingContainedName_LoadsAsBefore()
    {
        var svc = CreateIsolatedService();
        PlantCurrentProfileDir(Alice, Alice);

        var profile = await svc.GetCurrentProfileAsync();

        Assert.Equal(Alice, profile.Name);
    }

    // ---- 3b. GetProfilePath backstop via data/credentials paths ----

    [Theory]
    [InlineData("../victim")]
    [InlineData(@"..\victim")]
    [InlineData("..")]
    [InlineData("sub/evil")]
    [InlineData(@"sub\evil")]
    [InlineData("evil name")]
    [InlineData("")]
    [InlineData("   ")]
    public void GetProfileDataAndCredentialsPath_TraversalName_Refused(string name)
    {
        var svc = CreateIsolatedService();

        Assert.Throws<ArgumentException>(() => svc.GetProfileDataPath(name));
        Assert.Throws<ArgumentException>(() => svc.GetProfileCredentialsPath(name));
    }

    [Fact]
    public void GetProfileDataAndCredentialsPath_LegitimateName_Unchanged()
    {
        var svc = CreateIsolatedService();

        Assert.Equal(Path.Combine(_profilesRoot, Alice, "data"), svc.GetProfileDataPath(Alice));
        Assert.Equal(Path.Combine(_profilesRoot, Alice), svc.GetProfileCredentialsPath(Alice));
    }
}
