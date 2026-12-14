using System;
using System.IO;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression guard for issue #131 (held follow-ups from the #123 review):
///
/// 1. ChatHubViewModel must bind connection status to LIVE state
///    (PlatformConnectionService.IsPlatformConnected) with honest
///    Configured/Error/Not-connected states — same pattern as
///    PlatformsViewModel.ResolveLiveStatus (#123) — never the stale DB row
///    alone (`Status == "Connected"`). The Chat Hub view must display that
///    live status text instead of a hard-coded Connected/Not Connected pair.
/// 2. Platforms page Facebook/Rumble cards must be consistently disabled
///    "Coming Soon" cards (Settings/TikTok pattern from #123): no clickable
///    MouseBinding, no Hand cursor, no SelectFacebook/SelectRumble stub
///    commands whose only job is setting a StatusMessage that duplicates the
///    already-visible "Coming Soon" text on the card.
/// </summary>
public class Issue131HonestyTests
{
    private const string ChatHubViewModelRelativePath =
        "VyralBot/src/VyralBot.UI/ViewModels/ChatHubViewModel.cs";
    private const string ChatHubViewRelativePath =
        "VyralBot/src/VyralBot.UI/Views/ChatHubView.xaml";
    private const string PlatformsViewRelativePath =
        "VyralBot/src/VyralBot.UI/Views/PlatformsView.xaml";
    private const string PlatformsViewModelRelativePath =
        "VyralBot/src/VyralBot.UI/ViewModels/PlatformsViewModel.cs";

    [Fact]
    public void ChatHubViewModel_StatusUsesLiveConnectionState_NotOnlyDbStatus()
    {
        var source = ReadRepoFile(ChatHubViewModelRelativePath);

        // Live truth, as PlatformsViewModel.ResolveLiveStatus does.
        Assert.Contains("IsPlatformConnected(", source);

        // The stale-DB pattern being fixed must be gone entirely.
        Assert.DoesNotContain("Status == \"Connected\"", source);

        // Honest configured/error/not-connected distinction, not a bare bool
        // echo of the persisted row.
        Assert.Contains("Configured — not connected", source);
        Assert.Contains("Error — not connected", source);
        Assert.Contains("Not connected", source);
    }

    [Fact]
    public void ChatHubViewModel_ExposesCurrentPlatformStatus_AndViewDisplaysIt()
    {
        var source = ReadRepoFile(ChatHubViewModelRelativePath);
        var xaml = ReadRepoFile(ChatHubViewRelativePath);

        Assert.Contains("_currentPlatformStatus", source);
        Assert.Contains("{Binding CurrentPlatformStatus}", xaml);
    }

    [Fact]
    public void PlatformsView_FacebookCard_IsDisabledComingSoon_NoClickHandler()
    {
        var xaml = ReadRepoFile(PlatformsViewRelativePath);
        var section = Slice(xaml, "<!-- Facebook Gaming Card", "<!-- Rumble Card");

        Assert.Contains("IsEnabled=\"False\"", section);
        Assert.Contains("Opacity=\"0.6\"", section);
        Assert.Contains("Coming Soon", section);
        Assert.DoesNotContain("SelectFacebookCommand", section);
        Assert.DoesNotContain("MouseBinding", section);
        Assert.DoesNotContain("Cursor=\"Hand\"", section);
    }

    [Fact]
    public void PlatformsView_RumbleCard_IsDisabledComingSoon_NoClickHandler()
    {
        var xaml = ReadRepoFile(PlatformsViewRelativePath);
        var section = Slice(xaml, "<!-- Rumble Card", "<!-- WebView Setup");

        Assert.Contains("IsEnabled=\"False\"", section);
        Assert.Contains("Opacity=\"0.6\"", section);
        Assert.Contains("Coming Soon", section);
        Assert.DoesNotContain("SelectRumbleCommand", section);
        Assert.DoesNotContain("MouseBinding", section);
        Assert.DoesNotContain("Cursor=\"Hand\"", section);
    }

    [Fact]
    public void PlatformsViewModel_HasNoFacebookRumbleClickStubCommands()
    {
        var source = ReadRepoFile(PlatformsViewModelRelativePath);

        // The stub commands only set a StatusMessage duplicating the card's
        // visible "Coming Soon" text — with the cards disabled they must go.
        Assert.DoesNotContain("SelectFacebookAsync", source);
        Assert.DoesNotContain("SelectRumbleAsync", source);
        Assert.DoesNotContain("Facebook Gaming support is coming soon — account linking is already compatible.", source);
        Assert.DoesNotContain("Rumble support is coming soon — account linking is already compatible.", source);
    }

    private static string Slice(string text, string startMarker, string endMarker)
    {
        var start = text.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Marker not found: {startMarker}");
        var end = text.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"End marker not found after {startMarker}: {endMarker}");
        return text[start..end];
    }

    private static string ReadRepoFile(string relativePath)
    {
        var root = FindRepoRoot() ?? throw new InvalidOperationException("repo root not found");
        var path = Path.Combine(root, relativePath);
        Assert.True(File.Exists(path), $"Expected file at {path}");
        return File.ReadAllText(path);
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 12 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, ChatHubViewModelRelativePath);
                if (File.Exists(candidate))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return null;
    }
}
