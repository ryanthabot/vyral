using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Models;
using VyralBot.Core.Services.Profiles;
using VyralBot.UI.ViewModels;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #472: Settings → Export Profile bypassed the SaveFileDialog and the
/// DPAPI-credentials warning that Data Management export had, hard-coding
/// MyDocuments\<name>_backup.zip — so a second export of the same profile
/// failed with a raw IOException on the already-existing ZIP, and the
/// credentials-bearing backup was written with no warning at all.
///
/// The fix factors the dialog + warning into the shared
/// ProfileBackupExport helper used by both paths. These tests pin that
/// sharing (source) and drive the Settings command through its
/// ExportPathChooserOverride / ExportCredentialsWarningOverride seams
/// (behavioural, following the #470 pattern): cancel and decline write
/// nothing, confirm exports to the chosen path, and re-exporting to a
/// different chosen path succeeds with the final path in the status.
/// </summary>
public class Issue472SettingsExportDialogTests
{
    // ── Source pins: shared helper + both call sites ───────────────────

    [Fact]
    public void SharedHelper_PresentsSaveFileDialog_AndDpapiWarning()
    {
        var helper = ReadViewModelFile("ProfileBackupExport.cs");

        Assert.Contains("SaveFileDialog", helper);
        Assert.Contains("_backup.zip", helper);
        Assert.Contains("SpecialFolder.MyDocuments", helper);
        Assert.Contains("Export anyway?", helper);
        Assert.Contains("Credentials in backup", helper);
        Assert.Contains("MessageBoxButton.YesNo", helper);
        Assert.Contains("DPAPI", helper);
    }

    [Fact]
    public void SettingsExport_UsesSharedHelper_WarningBeforeWrite_NoHardCodedPath()
    {
        var region = SettingsExportRegion();

        Assert.Contains("ProfileBackupExport.ChooseExportPath", region);
        Assert.Contains("ProfileBackupExport.ConfirmExportIncludesCredentials", region);

        var warningIdx = region.IndexOf("ConfirmExportIncludesCredentials", StringComparison.Ordinal);
        var exportCallIdx = region.IndexOf("_profileService.ExportProfileAsync", StringComparison.Ordinal);
        Assert.True(warningIdx >= 0 && exportCallIdx > warningIdx,
            "DPAPI warning must precede the export call");

        Assert.DoesNotContain("TODO: Add file dialog", region);
        Assert.DoesNotContain("Path.Combine(documentsPath", region);
    }

    [Fact]
    public void DataManagementExport_UsesSameSharedHelper()
    {
        var source = ReadViewModelFile("DataManagementViewModel.cs");
        var start = source.IndexOf("private async Task ExportBackupAsync()", StringComparison.Ordinal);
        Assert.True(start >= 0, "ExportBackupAsync not found");
        var end = source.IndexOf("private async Task ImportBackupAsync()", start, StringComparison.Ordinal);
        Assert.True(end > start, "ExportBackupAsync region end not found");
        var region = source[start..end];

        Assert.Contains("ProfileBackupExport.ChooseExportPath", region);
        Assert.Contains("ProfileBackupExport.ConfirmExportIncludesCredentials", region);
    }

    // ── Behavioural: Settings command through its seams ────────────────

    [Fact]
    public void SettingsExport_CancelledDialog_WritesNothingAndShowsNoError()
    {
        var fake = new RecordingProfileService472();
        var vm = CreateSettingsVm(fake);
        var chooserInvoked = false;
        vm.ExportPathChooserOverride = _ =>
        {
            chooserInvoked = true;
            return null; // user cancelled the save dialog
        };
        vm.ExportCredentialsWarningOverride = () =>
            throw new InvalidOperationException("warning must not be asked after cancel");

        vm.ExportProfileCommand.Execute(new Profile { Name = "probe", DisplayName = "Probe" });

        // Cancel returns before the method's first await, so the decision is
        // already made when Execute returns (sentinel, no fixed wait).
        Assert.True(chooserInvoked, "export path chooser was not invoked");
        Assert.Empty(fake.ExportCalls);
        Assert.Null(vm.StatusMessage);
    }

    [Fact]
    public void SettingsExport_DeclinedDpapiWarning_WritesNothing()
    {
        var fake = new RecordingProfileService472();
        var vm = CreateSettingsVm(fake);
        var warningAsked = false;
        vm.ExportPathChooserOverride = _ => Path.Combine(Path.GetTempPath(), "vyral-472-declined.zip");
        vm.ExportCredentialsWarningOverride = () =>
        {
            warningAsked = true;
            return false; // user answered No to "Export anyway?"
        };

        vm.ExportProfileCommand.Execute(new Profile { Name = "probe", DisplayName = "Probe" });

        Assert.True(warningAsked, "credentials warning was not invoked");
        Assert.Empty(fake.ExportCalls);
        Assert.Null(vm.StatusMessage);
    }

    [Fact]
    public async Task SettingsExport_Confirmed_ExportsToChosenPathAndReportsIt()
    {
        var fake = new RecordingProfileService472();
        var vm = CreateSettingsVm(fake);
        var chosen = Path.Combine(Path.GetTempPath(),
            "vyral-472-" + Guid.NewGuid().ToString("N"), "chosen.zip");
        vm.ExportPathChooserOverride = _ => chosen;
        vm.ExportCredentialsWarningOverride = () => true;

        vm.ExportProfileCommand.Execute(new Profile { Name = "probe", DisplayName = "Probe" });

        await WaitUntilAsync(() => vm.StatusMessage != null);
        var call = Assert.Single(fake.ExportCalls);
        Assert.Equal("probe", call.ProfileName);
        Assert.Equal(chosen, call.DestinationPath);
        Assert.Equal($"Profile exported to: {chosen}", vm.StatusMessage);
    }

    [Fact]
    public async Task SettingsExport_ReExportToDifferentChosenPath_Succeeds()
    {
        // Regression for the fixed-path failure: the pre-fix command always
        // targeted MyDocuments\probe_backup.zip, where the second
        // ZipFile.CreateFromDirectory threw IOException ("already exists").
        // With a chosen path per export, back-to-back exports target
        // different files and both succeed.
        var fake = new RecordingProfileService472();
        var vm = CreateSettingsVm(fake);
        var dir = Path.Combine(Path.GetTempPath(), "vyral-472-" + Guid.NewGuid().ToString("N"));
        var first = Path.Combine(dir, "first.zip");
        var second = Path.Combine(dir, "second.zip");
        var choices = new Queue<string?>(new[] { first, second });
        vm.ExportPathChooserOverride = _ => choices.Dequeue();
        vm.ExportCredentialsWarningOverride = () => true;
        var profile = new Profile { Name = "probe", DisplayName = "Probe" };

        vm.ExportProfileCommand.Execute(profile);
        await WaitUntilAsync(() => fake.ExportCalls.Count == 1
            && vm.StatusMessage == $"Profile exported to: {first}");
        // The success status is cleared after a 3s delay by the still-running
        // first invocation; an AsyncRelayCommand ignores Execute while running,
        // so wait for that completion (status cleared) before re-exporting.
        await WaitUntilAsync(() => vm.StatusMessage == null);

        vm.ExportProfileCommand.Execute(profile);
        await WaitUntilAsync(() => fake.ExportCalls.Count == 2
            && vm.StatusMessage == $"Profile exported to: {second}");

        Assert.Equal(new[] { first, second },
            fake.ExportCalls.Select(c => c.DestinationPath).ToArray());
    }

    // ── Behavioural: real ProfileService, same-path re-export ──────────

    [Fact]
    public async Task ProfileService_ExportTwiceToSamePath_SecondSucceedsAndReflectsUpdatedContents()
    {
        // Regression (review of #512): ZipFile.CreateFromDirectory throws
        // IOException when the destination .zip already exists, so the
        // normal second-export flow — accept the dialog default
        // <name>_backup.zip, confirm the overwrite prompt, confirm the DPAPI
        // warning — still failed. The service must replace an existing
        // destination (via temp-file + move) instead. Exercised against a
        // real isolated ProfileService, not the recording fake above.
        var root = Path.Combine(Path.GetTempPath(),
            "vyral-472-same-path-" + Guid.NewGuid().ToString("N"));
        var profilesRoot = Path.Combine(root, "profiles");
        var currentProfilePath = Path.Combine(root, "current_profile.txt");
        var profileDir = Path.Combine(profilesRoot, "probe");
        Directory.CreateDirectory(profileDir);
        File.WriteAllText(Path.Combine(profileDir, "profile.json"),
            "{\"Name\":\"probe\",\"DisplayName\":\"Probe\"}");
        File.WriteAllText(Path.Combine(profileDir, "payload.txt"), "v1");
        try
        {
            var svc = CreateRealProfileService(profilesRoot, currentProfilePath);
            var zipPath = Path.Combine(root, "exports", "probe_backup.zip");

            var first = await svc.ExportProfileAsync("probe", zipPath);
            Assert.Equal(zipPath, first);
            Assert.Equal("v1", ReadZipEntryText(zipPath, "payload.txt"));

            File.WriteAllText(Path.Combine(profileDir, "payload.txt"), "v2-updated");

            // Previously: IOException "...already exists".
            var second = await svc.ExportProfileAsync("probe", zipPath);
            Assert.Equal(zipPath, second);
            Assert.Equal("v2-updated", ReadZipEntryText(zipPath, "payload.txt"));

            // The temp-file-then-move replace must not leave litter behind.
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(zipPath)!, "*.tmp"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private static ProfileService CreateRealProfileService(string profilesRoot, string currentProfilePath)
    {
        // Same pattern as ProfileOnDiskNameValidationTests.CreateIsolatedService.
        var svc = (ProfileService)RuntimeHelpers.GetUninitializedObject(typeof(ProfileService));
        SetField(svc, "_logger", NullLogger<ProfileService>.Instance);
        SetField(svc, "_profilesRootPath", profilesRoot);
        SetField(svc, "_currentProfilePath", currentProfilePath);
        return svc;
    }

    private static string ReadZipEntryText(string zipPath, string entryName)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var entry = archive.GetEntry(entryName)
            ?? throw new InvalidOperationException(
                $"zip entry '{entryName}' not found in {zipPath}: " +
                string.Join(", ", archive.Entries.Select(e => e.FullName)));
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    // ── Helpers ────────────────────────────────────────────────────────

    private static SettingsViewModel CreateSettingsVm(IProfileService profileService)
    {
        var vm = (SettingsViewModel)RuntimeHelpers.GetUninitializedObject(typeof(SettingsViewModel));
        SetField(vm, "_logger", NullLogger<SettingsViewModel>.Instance);
        SetField(vm, "_profileService", profileService);
        return vm;
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{target.GetType().Name}.{name} moved — update the #472 tests");
        field.SetValue(target, value);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        Assert.True(condition(), "condition was not met within the timeout");
    }

    private static string FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 12 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName,
                    "VyralBot/src/VyralBot.UI/ViewModels/SettingsViewModel.cs");
                if (File.Exists(candidate))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        throw new InvalidOperationException(
            "Could not locate the repo root from " + AppContext.BaseDirectory);
    }

    private static string ReadViewModelFile(string fileName)
    {
        var path = Path.Combine(FindRepoRoot(),
            "VyralBot/src/VyralBot.UI/ViewModels", fileName);
        Assert.True(File.Exists(path), $"view model file not found: {path}");
        return File.ReadAllText(path);
    }

    /// <summary>The ExportProfileAsync method body in SettingsViewModel.cs.</summary>
    private static string SettingsExportRegion()
    {
        var source = ReadViewModelFile("SettingsViewModel.cs");
        var start = source.IndexOf("private async Task ExportProfileAsync(Profile profile)",
            StringComparison.Ordinal);
        Assert.True(start >= 0, "SettingsViewModel.ExportProfileAsync not found");
        var end = source.IndexOf("NavigateToKickSettings", start, StringComparison.Ordinal);
        Assert.True(end > start, "ExportProfileAsync region end not found");
        return source[start..end];
    }

    /// <summary>IProfileService recording export calls; everything else unused here.</summary>
    private sealed class RecordingProfileService472 : IProfileService
    {
        public List<(string ProfileName, string DestinationPath)> ExportCalls { get; } = new();

        public Task<string> ExportProfileAsync(string profileName, string destinationPath)
        {
            lock (ExportCalls) ExportCalls.Add((profileName, destinationPath));
            return Task.FromResult(destinationPath);
        }

        public string? GetCurrentProfileName() => throw new NotImplementedException();
        public Task<Profile> GetCurrentProfileAsync() => throw new NotImplementedException();
        public Task<IEnumerable<Profile>> GetProfilesAsync() => throw new NotImplementedException();
        public Task<Profile> CreateProfileAsync(string name, string? displayName = null, string? pinCode = null) => throw new NotImplementedException();
        public Task SwitchProfileAsync(string name, string? pinCode = null) => throw new NotImplementedException();
        public Task DeleteProfileAsync(string name) => throw new NotImplementedException();
        public string GetProfileDataPath(string profileName) => throw new NotImplementedException();
        public string GetProfileCredentialsPath(string profileName) => throw new NotImplementedException();
        public Task<bool> ValidatePinAsync(string profileName, string pinCode) => throw new NotImplementedException();
        public Task UpdateProfilePinAsync(string profileName, string? currentPin, string? newPin) => throw new NotImplementedException();
        public Task UpdateProfileAsync(Profile profile) => throw new NotImplementedException();
        public Task<Profile> ImportProfileAsync(string zipPath) => throw new NotImplementedException();
    }
}
