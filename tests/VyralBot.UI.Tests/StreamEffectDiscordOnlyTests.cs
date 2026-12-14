using System;
using System.IO;
using VyralBot.Core.Services.StreamEffects;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #26: stream-effect verbs (!flashlights / !lightson / !lightsoff /
/// !streamdeck) run only via the Discord handler. On Twitch/Kick/YouTube the
/// unified handler must not stay silent: it must detect the verb (anchored,
/// ! or . prefix, token-boundary match against StreamEffectPayloads.Verbs)
/// and reply exactly once that the command runs only in Discord mod channels,
/// without publishing, auditing or firing any effect. The Settings Stream FX
/// help text must likewise qualify the commands as Discord-only.
///
/// ChatViewModel is a huge WPF view model that cannot be instantiated in a
/// unit test, so the wiring is pinned by source inspection of the generic
/// handler; the token-matching/reply rules themselves are covered by direct
/// tests of StreamEffectPayloads (see the second half of this file).
/// </summary>
public class StreamEffectDiscordOnlyTests
{
    private static string RepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName,
                        "VyralBot", "src", "VyralBot.UI", "ViewModels", "ChatViewModel.cs")))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        throw new DirectoryNotFoundException("Could not locate repo root containing ChatViewModel.cs");
    }

    private static string ChatViewModelSource()
        => File.ReadAllText(Path.Combine(RepoRoot(),
            "VyralBot", "src", "VyralBot.UI", "ViewModels", "ChatViewModel.cs"));

    /// <summary>Source of OnChatMessageReceivedAsync only (up to the next handler).</summary>
    private static string GenericHandlerSource()
    {
        var src = ChatViewModelSource();
        var start = src.IndexOf("private async Task OnChatMessageReceivedAsync", StringComparison.Ordinal);
        Assert.True(start >= 0, "OnChatMessageReceivedAsync not found in ChatViewModel.cs");
        var end = src.IndexOf("private async Task On", start + 10, StringComparison.Ordinal);
        Assert.True(end > start, "End of OnChatMessageReceivedAsync not found");
        return src.Substring(start, end - start);
    }

    [Fact]
    public void GenericHandler_DetectsStreamEffectVerbs_AndRepliesDiscordOnly()
    {
        var handler = GenericHandlerSource();

        // Detection reuses the shared verb list via the payloads helper.
        Assert.Contains("StreamEffectPayloads.TryMatchVerb", handler);
        // The honest Discord-only reply is produced through the pinned helper.
        Assert.Contains("StreamEffectPayloads.BuildDiscordOnlyReply", handler);
        // Replies go out on each non-Discord platform's own chat path.
        Assert.Contains("_twitchService.SendMessageAsync", handler);
        Assert.Contains("_kickService.SendMessageAsync", handler);
        Assert.Contains("_youtubeService.SendMessageAsync", handler);
    }

    [Fact]
    public void GenericHandler_DoesNotFireOrAuditStreamEffects()
    {
        var handler = GenericHandlerSource();

        // Nothing may be published/audited/fired from Twitch/Kick/YouTube:
        // the Discord-only router must not be invoked on this path.
        Assert.DoesNotContain("_streamEffectRouter", handler);
        Assert.DoesNotContain("SaveModActionAsync", handler);
    }

    // ------------------------------------------------------------------
    // Anchored detection (StreamEffectPayloads.TryMatchVerb)
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("!flashlights", "flashlights")]
    [InlineData("!flashlights #00FFAA 7", "flashlights")]
    [InlineData(".lightson", "lightson")]
    [InlineData("!lightsoff", "lightsoff")]
    [InlineData("!streamdeck hype", "streamdeck")]
    [InlineData("!FLASHLIGHTS", "flashlights")]
    [InlineData("  !LightsOn", "lightson")]
    public void TryMatchVerb_MatchesAnchoredVerbs(string message, string expectedVerb)
    {
        Assert.True(StreamEffectPayloads.TryMatchVerb(message, out var verb));
        Assert.Equal(expectedVerb, verb);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("flashlights")]            // no !/. prefix
    [InlineData("say !flashlights please")] // mid-sentence mention
    [InlineData("!flashlightsale")]         // no token boundary
    [InlineData("!")]
    [InlineData(".")]
    [InlineData("!!flashlights")]
    [InlineData("!kick someone")]
    public void TryMatchVerb_IgnoresNonAnchoredOrNonVerbMessages(string? message)
    {
        Assert.False(StreamEffectPayloads.TryMatchVerb(message, out var verb));
        Assert.Equal("", verb);
    }

    [Fact]
    public void BuildDiscordOnlyReply_IsPinnedWording()
    {
        Assert.Equal("'!flashlights' runs only in Discord mod channels.",
            StreamEffectPayloads.BuildDiscordOnlyReply("flashlights"));
        Assert.Equal("'!streamdeck' runs only in Discord mod channels.",
            StreamEffectPayloads.BuildDiscordOnlyReply("STREAMDECK"));
    }

    [Fact]
    public void SettingsStreamFxHelp_QualifiesCommandsAsDiscordOnly()
    {
        var xaml = File.ReadAllText(Path.Combine(RepoRoot(),
            "VyralBot", "src", "VyralBot.UI", "Views", "SettingsView.xaml"));

        var sectionStart = xaml.IndexOf("!flashlights [#hex]", StringComparison.Ordinal);
        Assert.True(sectionStart >= 0, "Stream FX command reference not found in SettingsView.xaml");
        var section = xaml.Substring(sectionStart, Math.Min(6000, xaml.Length - sectionStart));

        Assert.Contains("Discord", section);
        Assert.Contains("Discord mod channel", section);
    }
}
