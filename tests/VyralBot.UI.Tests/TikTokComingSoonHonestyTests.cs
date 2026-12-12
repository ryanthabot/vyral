using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression guard for issue #27: TikTok must be honest "Coming Soon" on both
/// surfaces.
///
/// (1) Docs: VyralBot/docs/ui/viewer-hub.md claimed "live chat exists for
/// Twitch, Kick, YouTube, Discord and TikTok", but there is no TikTok chat
/// service at all (ChatHubViewModel.IsCurrentPlatformChatAvailable excludes
/// TikTok; PlatformsViewModel.SelectTikTokAsync refuses the dead wizard and
/// sets a coming-soon StatusMessage). TikTok belongs with the not-yet-live
/// platforms (Facebook/Rumble), while the 7-platform linking-enum note stays.
///
/// (2) UI: PlatformsView.xaml had no binding to StatusMessage at all, so the
/// correctly-computed coming-soon message for TikTok (PlatformsViewModel.cs)
/// was never displayed — clicking the clickable Coming Soon card appeared
/// dead. The platform-selection view must bind StatusMessage with a
/// visible/collapsed-when-empty pattern (as sibling views do) so the message
/// actually shows. (Facebook/Rumble cards became disabled Coming Soon with
/// no click handler in #131 — Issue131HonestyTests pins that.)
/// </summary>
public class TikTokComingSoonHonestyTests
{
    private const string ViewerHubDocRelativePath = "VyralBot/docs/ui/viewer-hub.md";
    private const string PlatformsViewRelativePath =
        "VyralBot/src/VyralBot.UI/Views/PlatformsView.xaml";
    private const string PlatformsViewModelRelativePath =
        "VyralBot/src/VyralBot.UI/ViewModels/PlatformsViewModel.cs";

    [Fact]
    public void ViewerHubDoc_DoesNotClaimLiveTikTokChat()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);

        var docPath = Path.Combine(root, ViewerHubDocRelativePath);
        Assert.True(File.Exists(docPath), $"Expected doc at {docPath}");
        var normalized = Regex.Replace(File.ReadAllText(docPath), @"\s+", " ");

        // The false claim: TikTok grouped with the live-chat platforms.
        Assert.DoesNotContain(
            "live chat exists for Twitch, Kick, YouTube, Discord and TikTok",
            normalized);
        Assert.DoesNotContain("Discord and TikTok — Facebook/Rumble", normalized);

        // The honest grouping: TikTok with the not-yet-live platforms, and the
        // 7-platform linking-enum note stays.
        Assert.Contains("Engine supports 7 platforms (Twitch, Kick, YouTube, Discord, TikTok, Facebook, Rumble)", normalized);
        Assert.Contains("TikTok/Facebook/Rumble can be linked only once their chat integrations ship", normalized);
        Assert.Contains("live chat exists for Twitch, Kick, YouTube, Discord", normalized);
    }

    [Fact]
    public void PlatformsView_BindsStatusMessage_SoComingSoonMessagesShow()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);

        var viewPath = Path.Combine(root, PlatformsViewRelativePath);
        Assert.True(File.Exists(viewPath), $"Expected view at {viewPath}");
        var xaml = File.ReadAllText(viewPath);

        // The TikTok card comment must not claim chat works from Chat Hub —
        // there is no TikTok chat pipeline (ChatHubViewModel gates it off).
        Assert.DoesNotContain("TikTok chat still works from Chat Hub", xaml);

        // The coming-soon feedback must be displayed somewhere in the view...
        Assert.Contains("{Binding StatusMessage}", xaml);

        // ...and hidden when there is nothing to say (visible/collapsed
        // pattern copied from sibling views, e.g. AutomationView /
        // AlertSettingsView): either the string-to-visibility converter or a
        // DataTrigger collapsing on empty.
        var hidesWhenEmpty =
            xaml.Contains("StatusMessage, Converter={StaticResource StringToVisibilityConverter}")
            || xaml.Contains("Binding=\"{Binding StatusMessage}\" Value=\"\"")
            || xaml.Contains("Binding=\"{Binding StatusMessage}\" Value=\"{x:Null}\"");
        Assert.True(hidesWhenEmpty,
            "PlatformsView binds StatusMessage text but never collapses it when empty; " +
            "copy the sibling visible/collapsed pattern (StringToVisibilityConverter or DataTrigger).");

        // The binding must live in the platform-selection view (the grid shown
        // when no platform is selected), because that is where the TikTok card
        // is clicked and where SelectTikTokAsync leaves the user. (Facebook /
        // Rumble cards are disabled with no click handler since #131.)
        var selectionStart = xaml.IndexOf("ShowPlatformSelection", StringComparison.Ordinal);
        var selectionEnd = xaml.IndexOf("<!-- WebView Setup", StringComparison.Ordinal);
        var statusIndex = xaml.IndexOf("{Binding StatusMessage}", StringComparison.Ordinal);
        Assert.True(selectionStart >= 0 && selectionEnd > selectionStart && statusIndex >= selectionStart && statusIndex < selectionEnd,
            "StatusMessage binding must be inside the platform-selection view " +
            "(between the ShowPlatformSelection grid and the WebView setup containers).");
    }

    [Fact]
    public void PlatformsViewModel_SetsComingSoonMessage_ForTikTok()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);

        var vmPath = Path.Combine(root, PlatformsViewModelRelativePath);
        Assert.True(File.Exists(vmPath), $"Expected view model at {vmPath}");
        var source = File.ReadAllText(vmPath);

        // Guard: the TikTok message is computed correctly and the view must
        // display it. Facebook/Rumble no longer set a message at all — their
        // Platforms cards are disabled Coming Soon with no click handler
        // (issue #131; the stub commands were removed, see
        // Issue131HonestyTests). This must stay intact for TikTok.
        Assert.Contains("TikTok integration is coming soon — chat is not available yet.", source);
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 12 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, ViewerHubDocRelativePath);
                if (File.Exists(candidate))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        return null;
    }
}
