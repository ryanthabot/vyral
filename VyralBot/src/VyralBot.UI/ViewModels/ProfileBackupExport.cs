using System;
using System.Windows;

namespace VyralBot.UI.ViewModels;

/// <summary>
/// Shared profile-backup export prompts (issue #472): the save-file dialog and
/// the DPAPI credentials warning used by both backup export paths — Settings →
/// Profile Management and Settings → Data Management — so the two cannot drift
/// (the Settings path previously hard-coded MyDocuments\<name>_backup.zip and
/// wrote the credentials-bearing ZIP with no warning at all).
/// </summary>
internal static class ProfileBackupExport
{
    /// <summary>
    /// Shows the export <see cref="Microsoft.Win32.SaveFileDialog"/>, defaulting
    /// to MyDocuments\<profileName>_backup.zip. Returns the chosen path, or
    /// null when the user cancels (callers treat null as a silent no-op).
    /// </summary>
    public static string? ChooseExportPath(string profileName)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export profile backup",
            Filter = "Profile backup (*.zip)|*.zip",
            FileName = $"{profileName}_backup.zip",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    /// <summary>
    /// Warns that the backup includes saved platform logins encrypted with
    /// Windows DPAPI bound to this PC + Windows user, so they cannot be
    /// restored elsewhere. Returns true only when the user answers Yes.
    /// </summary>
    public static bool ConfirmExportIncludesCredentials()
    {
        // The backup includes the profile's credentials folder. Platform tokens
        // are encrypted with Windows DPAPI bound to THIS PC + user, so they
        // cannot be restored on another machine (or another Windows account) —
        // platforms must be reconnected there. Warn before writing the ZIP so
        // users don't discover this only after data loss.
        var warningConfirmed = MessageBox.Show(
            "The backup includes saved platform logins, encrypted so they only work on this PC and this Windows user.\n\n" +
            "On another PC (or Windows account) you will need to reconnect Twitch, Kick, YouTube and Discord after importing.\n\n" +
            "Export anyway?",
            "Credentials in backup",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        return warningConfirmed == MessageBoxResult.Yes;
    }
}
