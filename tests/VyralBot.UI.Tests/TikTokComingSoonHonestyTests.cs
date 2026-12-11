using System;
using System.IO;
using System.Linq;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression tests for the TikTok "Coming Soon" honesty issue (issue #27).
///
/// Two surfaces must not present TikTok as live:
/// 1. <c>VyralBot/docs/ui/viewer-hub.md</c> must not claim live chat exists for
///    TikTok (there is no TikTok chat service at all — see
///    ChatHubViewModel.IsCurrentPlatformChatAvailable and
///    PlatformsViewModel.SelectTikTokAsync, which sets a coming-soon
///    StatusMessage instead of opening any wizard).
/// 2. <c>PlatformsView.xaml</c> must actually display that StatusMessage:
///    the platform-selection view needs a visible/collapsed binding for it
///    (sibling views such as SettingsView bind StatusMessage with
///    StringToVisibilityConverter, which App.xaml already provides), so the
///    TikTok / Facebook / Rumble coming-soon clicks are not silent no-ops.
/// </summary>
public class TikTokComingSoonHonestyTests
{
    [Fact]
    public void ViewerHubDoc_DoesNotClaimLiveChatForTikTok()
    {
        var doc = ReadRepoFile(Path.Combine("VyralBot", "docs", "ui", "viewer-hub.md"));
        var normalized = NormalizeWhitespace(doc);

        // The dishonest sentence: "live chat exists for Twitch, Kick, YouTube,
        // Discord and TikTok". TikTok must be grouped with the not-yet-live
        // platforms instead; the 7-platform linking-enum note stays.
        Assert.DoesNotContain(
            "live chat exists for Twitch, Kick, YouTube, Discord and TikTok",
            normalized);
        Assert.Contains(
            "Engine supports 7 platforms (Twitch, Kick, YouTube, Discord, TikTok, Facebook, Rumble)",
            normalized);
    }

    [Fact]
    public void PlatformsView_BindsStatusMessage_InPlatformSelectionView()
    {
        var xaml = ReadRepoFile(Path.Combine(
            "VyralBot", "src", "VyralBot.UI", "Views", "PlatformsView.xaml"));

        // The coming-soon handlers in PlatformsViewModel (TikTok / Facebook /
        // Rumble) only set StatusMessage; with no binding in the view the
        // click appears dead. The status text and its visibility must both
        // be bound, using the StringToVisibilityConverter sibling views use
        // (already registered in App.xaml).
        Assert.Contains("{Binding StatusMessage}", xaml);
        Assert.Contains(
            "Visibility=\"{Binding StatusMessage, Converter={StaticResource StringToVisibilityConverter}}\"",
            xaml);

        // The binding must sit inside the platform-selection view (the grid
        // gated on ShowPlatformSelection), which is the view visible when a
        // coming-soon card is clicked.
        var selectionStart = xaml.IndexOf("ShowPlatformSelection", StringComparison.Ordinal);
        var statusIndex = xaml.IndexOf("{Binding StatusMessage}", StringComparison.Ordinal);
        // The platform-selection Grid ends where the next top-level section
        // (WebView setup ContentControls) begins.
        var selectionEnd = xaml.IndexOf("WebView Setup (lazy loaded", StringComparison.Ordinal);
        Assert.True(selectionStart >= 0, "Platform-selection view not found in PlatformsView.xaml.");
        Assert.True(statusIndex > selectionStart && (selectionEnd < 0 || statusIndex < selectionEnd),
            "StatusMessage binding must be inside the platform-selection view.");
    }

    private static string NormalizeWhitespace(string text) =>
        string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string ReadRepoFile(params string[] pathParts)
    {
        var root = FindRepoRoot();
        var path = Path.Combine(new[] { root }.Concat(pathParts).ToArray());
        Assert.True(File.Exists(path), $"Expected source file at '{path}'.");
        return File.ReadAllText(path);
    }

    private static string FindRepoRoot()
    {
        // Walk up from the test output directory until the repo layout
        // (docs + source tree) is found. Works for the normal
        // tests/VyralBot.UI.Tests/bin/<config>/<tfm> output location.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VyralBot", "docs", "ui", "viewer-hub.md")) &&
                File.Exists(Path.Combine(dir.FullName, "VyralBot", "src", "VyralBot.UI", "Views", "PlatformsView.xaml")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException(
            "Could not locate the repository root (VyralBot/docs/ui/viewer-hub.md) walking up from " +
            AppContext.BaseDirectory);
    }
}
