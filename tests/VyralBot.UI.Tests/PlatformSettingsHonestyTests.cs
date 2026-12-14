using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression guard for issue #97: Settings/Platforms must not invert availability
/// or claim stale-DB "All systems operational".
///
/// Expected honest state:
/// - Settings grid: Facebook/Rumble disabled + Coming Soon (TikTok pattern), not
///   enabled "Configure integration" buttons that only set a status message.
/// - Settings grid: Discord/OBS enabled and routing to a real surface, not
///   disabled "not available yet" (both are live: Discord chat, OBS sidebar).
/// - Twitch: no stub "Configuration settings coming soon..." page behind the card.
/// - Platforms: OBS card not "Coming Soon"/"Not Available"; TikTok detail section
///   labelled Coming Soon (no pipeline), not fully operational.
/// - Platforms detail cards: no hard-coded "All systems operational"/"Connected"
///   and no static ✓ permission checklists; status comes from live state
///   (PlatformConnectionService.IsPlatformConnected) with configured-vs-connected
///   distinction, not only persisted DB Status == "Connected".
/// </summary>
public class PlatformSettingsHonestyTests
{
    private const string SettingsViewRelativePath =
        "VyralBot/src/VyralBot.UI/Views/SettingsView.xaml";
    private const string PlatformsViewRelativePath =
        "VyralBot/src/VyralBot.UI/Views/PlatformsView.xaml";
    private const string PlatformsViewModelRelativePath =
        "VyralBot/src/VyralBot.UI/ViewModels/PlatformsViewModel.cs";
    private const string TwitchSettingsViewRelativePath =
        "VyralBot/src/VyralBot.UI/Views/TwitchSettingsView.xaml";
    private const string TwitchSettingsViewModelRelativePath =
        "VyralBot/src/VyralBot.UI/ViewModels/TwitchSettingsViewModel.cs";

    [Fact]
    public void SettingsView_FacebookCard_IsDisabledComingSoon_NotFakeConfigure()
    {
        var xaml = ReadRepoFile(SettingsViewRelativePath);
        var section = Slice(xaml, "<!-- Facebook Gaming Platform Card", "<!-- Rumble Platform Card");

        Assert.Contains("IsEnabled=\"False\"", section);
        Assert.Contains("Coming Soon", section, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Configure Facebook integration", section);
        Assert.DoesNotContain("SelectFacebookCommand", section);
    }

    [Fact]
    public void SettingsView_RumbleCard_IsDisabledComingSoon_NotFakeConfigure()
    {
        var xaml = ReadRepoFile(SettingsViewRelativePath);
        var section = Slice(xaml, "<!-- Rumble Platform Card", "</UniformGrid>");

        Assert.Contains("IsEnabled=\"False\"", section);
        Assert.Contains("Coming Soon", section, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Configure Rumble integration", section);
        Assert.DoesNotContain("SelectRumbleCommand", section);
    }

    [Fact]
    public void SettingsView_DiscordCard_IsEnabledAndRoutes_NotUnavailable()
    {
        var xaml = ReadRepoFile(SettingsViewRelativePath);
        var section = Slice(xaml, "<!-- Discord Platform Card", "<!-- OBS Platform Card");

        Assert.DoesNotContain("IsEnabled=\"False\"", section);
        Assert.DoesNotContain("not available yet", section, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Command=", section);
    }

    [Fact]
    public void SettingsView_ObsCard_IsEnabledAndRoutes_NotUnavailable()
    {
        var xaml = ReadRepoFile(SettingsViewRelativePath);
        var section = Slice(xaml, "<!-- OBS Platform Card", "<!-- Facebook Gaming Platform Card");

        Assert.DoesNotContain("IsEnabled=\"False\"", section);
        Assert.DoesNotContain("not available yet", section, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Command=", section);
    }

    [Fact]
    public void TwitchSettings_DoesNotShipComingSoonStubPage()
    {
        // Either the stub view is removed/relabeled to a real surface, or it no
        // longer presents "coming soon" as its content. A live stub behind an
        // enabled Twitch Configure card is the dishonesty in #97.
        var root = FindRepoRoot() ?? throw new InvalidOperationException("repo root not found");

        var viewPath = Path.Combine(root, TwitchSettingsViewRelativePath);
        if (File.Exists(viewPath))
        {
            var view = File.ReadAllText(viewPath);
            Assert.DoesNotContain("Configuration settings coming soon", view, StringComparison.OrdinalIgnoreCase);
        }

        var vmPath = Path.Combine(root, TwitchSettingsViewModelRelativePath);
        if (File.Exists(vmPath))
        {
            var vm = File.ReadAllText(vmPath);
            Assert.DoesNotContain("configuration settings coming soon", vm, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void PlatformsView_HasNoHardcodedOperationalOrConnectedClaims()
    {
        var xaml = ReadRepoFile(PlatformsViewRelativePath);

        Assert.DoesNotContain("All systems operational", xaml);
        Assert.DoesNotContain("Text=\"Connected\"", xaml);
    }

    [Fact]
    public void PlatformsView_HasNoStaticPermissionChecklists()
    {
        var xaml = ReadRepoFile(PlatformsViewRelativePath);

        // Static ✓ checklists claim granted scopes nobody verified. Remove them
        // or bind them to granted scopes — either way the literal ✓ rows go.
        Assert.DoesNotContain("✓", xaml);
    }

    [Fact]
    public void PlatformsView_ObsCard_IsNotComingSoon()
    {
        var xaml = ReadRepoFile(PlatformsViewRelativePath);
        var section = Slice(xaml, "<!-- OBS Card", "<!-- Facebook Gaming Card");

        Assert.DoesNotContain("Coming Soon", section);
        Assert.DoesNotContain("Not Available", section);
        Assert.True(section.Contains("Command") || section.Contains("MouseBinding"),
            "Platforms OBS card must route to the live OBS surface (embedded OBS is in the sidebar), not sit inert as Coming Soon.");
    }

    [Fact]
    public void PlatformsView_TikTokDetailSection_IsComingSoonNotOperational()
    {
        var xaml = ReadRepoFile(PlatformsViewRelativePath);
        var start = xaml.IndexOf("<!-- TikTok Connection Section", StringComparison.Ordinal);
        if (start < 0)
        {
            // Section removed entirely is also honest (no fake-operational card).
            return;
        }

        var end = xaml.IndexOf("<!-- Discord Connection Section", start, StringComparison.Ordinal);
        var section = end > start ? xaml[start..end] : xaml[start..];

        Assert.DoesNotContain("All systems operational", section);
        Assert.Contains("Coming Soon", section);
    }

    [Fact]
    public void PlatformsViewModel_StatusUsesLiveConnectionState_NotOnlyDbStatus()
    {
        var source = ReadRepoFile(PlatformsViewModelRelativePath);

        // Live truth, as PlatformStartupSettingsViewModel already does.
        Assert.Contains("IsPlatformConnected(", source);

        // Honest configured-vs-connected distinction (e.g. "Configured — not
        // connected" / "Signed in — not connected") rather than DB status echo.
        Assert.Matches(new Regex("Configured|Signed in|not connected", RegexOptions.IgnoreCase), source);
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
                var candidate = Path.Combine(dir.FullName, PlatformsViewRelativePath);
                if (File.Exists(candidate))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return null;
    }
}
