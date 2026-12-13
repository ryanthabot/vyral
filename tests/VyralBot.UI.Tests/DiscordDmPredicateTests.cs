using System;
using System.IO;
using VyralBot.Core.Models;
using VyralBot.Integrations.Discord.Events;
using VyralBot.UI.Services;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #258 (tech-debt-9): the Discord DM predicate was duplicated and
/// diverged across <c>ChatViewModel</c> handler blocks:
/// <list type="bullet">
/// <item>The unified handler (<c>OnChatMessageReceivedAsync</c>, cross-platform
/// <c>ChatMessageReceivedEvent</c>) used
/// <c>resolvedDmChannelId != null || (Platform == "Discord" &amp;&amp; Channel == "DirectMessage")</c>
/// — platform-gated, no guild leg (that event type has no GuildName).</item>
/// <item>The Discord handler (<c>OnDiscordChatMessageReceivedAsync</c>) repeated
/// <c>Channel == "DirectMessage" || string.IsNullOrEmpty(GuildName)</c> three times
/// (remember-origin, auto-mod skip, DM-conversation routing) — no platform leg
/// (the event is Discord by construction) plus a guild-name fallback leg.</item>
/// <item>The stream-effect gate (<c>TryHandleStreamEffectCommandAsync</c>) used a
/// third shape, <c>string.IsNullOrEmpty(GuildId)</c>, as its guild-only check.</item>
/// </list>
/// The fix extracts ONE shared helper (<c>DiscordDmPredicates</c>) used by every
/// site, preserving each context's exact semantics (differences documented in
/// the helper, not silently unified). The behavioural tests below pin the
/// helper's truth table per call-site context; the source pins fail while any
/// inline predicate copy remains in ChatViewModel. ChatViewModel is a huge WPF
/// view model that cannot be instantiated in a unit test, so wiring is pinned
/// by source inspection (same pattern as <see cref="StreamEffectDiscordOnlyTests"/>).
/// </summary>
public class DiscordDmPredicateTests
{
    // ------------------------------------------------------------------
    // Behavioural truth tables (per call-site context)
    // ------------------------------------------------------------------

    private static DiscordChatMessageEvent DiscordEvent(string channel, string? guildName, string? guildId = null)
        => new()
        {
            Source = "Discord",
            Channel = channel,
            GuildName = guildName,
            GuildId = guildId,
            Username = "alice",
            Message = "hi"
        };

    private static ChatMessageReceivedEvent UnifiedEvent(string platform, string channel)
        => new()
        {
            Source = platform,
            Platform = platform,
            Channel = channel,
            Username = "alice",
            Message = "hi"
        };

    // Discord-event context (OnDiscordChatMessageReceivedAsync):
    // Channel == "DirectMessage" (OrdinalIgnoreCase, NO trim)
    //   || IsNullOrEmpty(GuildName)   [no platform leg, no whitespace trim]
    [Theory]
    [InlineData("DirectMessage", "Some Guild", true)]   // channel leg wins over a present guild name
    [InlineData("DirectMessage", null, true)]
    [InlineData("directmessage", "Some Guild", true)]   // case-insensitive
    [InlineData("DIRECTMESSAGE", "Some Guild", true)]
    [InlineData("general", null, true)]                 // guild-name leg (diverges from unified context)
    [InlineData("general", "", true)]                   // IsNullOrEmpty, empty counts
    [InlineData("general", "Some Guild", false)]
    [InlineData("general", " ", false)]                 // whitespace does NOT count (IsNullOrEmpty, not WhiteSpace)
    [InlineData("", "Some Guild", false)]
    [InlineData("", "", true)]                          // guild-name leg
    [InlineData(" DirectMessage ", "Some Guild", false)] // NO trim (unlike WorkflowTriggerService)
    [InlineData("DirectMessage ", "Some Guild", false)]
    public void IsDiscordDm_DiscordEventContext_TruthTable(string channel, string? guildName, bool expected)
    {
        Assert.Equal(expected, DiscordDmPredicates.IsDiscordDm(DiscordEvent(channel, guildName)));
    }

    // Unified cross-platform context (OnChatMessageReceivedAsync):
    // resolvedDmChannelId != null
    //   || (Platform == "Discord" (CI) && Channel == "DirectMessage" (CI, NO trim))
    // [no guild leg: ChatMessageReceivedEvent has no GuildName]
    [Theory]
    [InlineData("Discord", "DirectMessage", null, true)]
    [InlineData("Discord", "directmessage", null, true)]  // case-insensitive channel
    [InlineData("discord", "DirectMessage", null, true)]  // case-insensitive platform
    [InlineData("Discord", "general", null, false)]       // no guild fallback leg exists here
    [InlineData("Twitch", "DirectMessage", null, false)]  // platform leg: non-Discord DM-named channel is NOT a Discord DM
    [InlineData("Kick", "DirectMessage", null, false)]
    [InlineData("YouTube", "DirectMessage", null, false)]
    [InlineData("", "DirectMessage", null, false)]
    [InlineData("Twitch", "general", "123456789012345678", true)]  // resolved-id leg is platform-independent in the predicate
    [InlineData("Discord", "general", "123456789012345678", true)]
    [InlineData("Discord", "DirectMessage", "123456789012345678", true)]
    [InlineData("Twitch", "general", "", true)]           // resolved leg is != null only (empty string counts); resolver never yields "" in practice
    [InlineData("Discord", " DirectMessage", null, false)] // NO trim
    public void IsDiscordDmMessage_UnifiedContext_TruthTable(string platform, string channel, string? resolvedDmChannelId, bool expected)
    {
        Assert.Equal(expected, DiscordDmPredicates.IsDiscordDmMessage(UnifiedEvent(platform, channel), resolvedDmChannelId));
    }

    // Stream-effect guild-only gate (TryHandleStreamEffectCommandAsync):
    // !IsNullOrEmpty(GuildId) — identity-based, deliberately NOT !IsDiscordDm.
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("123456789012345678", true)]
    [InlineData(" ", true)] // whitespace counts as present (IsNullOrEmpty, preserved)
    public void HasGuildId_StreamEffectGate_TruthTable(string? guildId, bool expected)
    {
        Assert.Equal(expected, DiscordDmPredicates.HasGuildId(
            DiscordEvent("general", "Some Guild", guildId)));
    }

    // The contexts legitimately diverge; pin the divergences so a future
    // "simplification" that unifies them fails loudly instead of silently
    // changing which messages count as DMs / may fire stream effects.
    [Fact]
    public void Contexts_LegitimatelyDiverge_GuildNameLegAndGuildIdGate()
    {
        // Guild message whose guild NAME is unknown: Discord context calls it
        // a DM (guild-name leg); unified context does not (no such leg);
        // stream-effect gate still allows it (guild id present).
        var discordUnknownGuild = DiscordEvent("general", guildName: null, guildId: "123456789012345678");
        Assert.True(DiscordDmPredicates.IsDiscordDm(discordUnknownGuild));
        Assert.True(DiscordDmPredicates.HasGuildId(discordUnknownGuild));
        Assert.False(DiscordDmPredicates.IsDiscordDmMessage(UnifiedEvent("Discord", "general"), resolvedDmChannelId: null));

        // DM-shaped channel carrying a guild id: DM by channel name, yet the
        // stream-effect gate allows it — HasGuildId is not !IsDiscordDm.
        var dmChannelWithGuildId = DiscordEvent("DirectMessage", guildName: "Some Guild", guildId: "123456789012345678");
        Assert.True(DiscordDmPredicates.IsDiscordDm(dmChannelWithGuildId));
        Assert.True(DiscordDmPredicates.HasGuildId(dmChannelWithGuildId));

        // Canonical DM from the producer (Channel="DirectMessage",
        // GuildName=null, GuildId=null): DM in both contexts, no guild.
        var canonicalDm = DiscordEvent("DirectMessage", guildName: null, guildId: null);
        Assert.True(DiscordDmPredicates.IsDiscordDm(canonicalDm));
        Assert.False(DiscordDmPredicates.HasGuildId(canonicalDm));
        Assert.True(DiscordDmPredicates.IsDiscordDmMessage(UnifiedEvent("Discord", "DirectMessage"), resolvedDmChannelId: null));
    }

    // ------------------------------------------------------------------
    // Source pins: no inline copies remain; every site uses the helper
    // ------------------------------------------------------------------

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

    private static string Slice(string src, string startMarker, string endMarker, string name)
    {
        var start = src.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{name} not found in ChatViewModel.cs");
        var end = src.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"End of {name} not found in ChatViewModel.cs");
        return src.Substring(start, end - start);
    }

    private static string UnifiedHandlerSource()
        => Slice(ChatViewModelSource(),
            "private async Task OnChatMessageReceivedAsync",
            "private async Task On",
            "OnChatMessageReceivedAsync");

    private static string DiscordHandlerSource()
        => Slice(ChatViewModelSource(),
            "private async Task OnDiscordChatMessageReceivedAsync",
            "private async Task OnKickFollowAsync",
            "OnDiscordChatMessageReceivedAsync");

    private static string StreamEffectGateSource()
        => Slice(ChatViewModelSource(),
            "private async Task<bool> TryHandleStreamEffectCommandAsync",
            "private async Task<bool> IsStreamEffectChannelAsync",
            "TryHandleStreamEffectCommandAsync");

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while (true)
        {
            index = haystack.IndexOf(needle, index, StringComparison.Ordinal);
            if (index < 0)
            {
                return count;
            }

            count++;
            index += needle.Length;
        }
    }

    [Fact]
    public void ChatViewModel_HasNoInlineDirectMessageLiteral()
    {
        var src = ChatViewModelSource();

        // The "DirectMessage" channel-name literal must live only in the
        // shared helper; four inline copies (one unified, three Discord)
        // is the duplication being removed.
        Assert.DoesNotContain("\"DirectMessage\"", src);
    }

    [Fact]
    public void ChatViewModel_HasNoInlineGuildLegPredicates()
    {
        var src = ChatViewModelSource();

        // Both guild-leg shapes move into the helper (with their differing
        // semantics documented there); no inline copy may remain.
        Assert.DoesNotContain("string.IsNullOrEmpty(evt.GuildName)", src);
        Assert.DoesNotContain("string.IsNullOrEmpty(evt.GuildId)", src);
    }

    [Fact]
    public void UnifiedHandler_UsesSharedDmPredicate()
    {
        var handler = UnifiedHandlerSource();

        Assert.Contains("DiscordDmPredicates.IsDiscordDmMessage(", handler);
        Assert.DoesNotContain("\"DirectMessage\"", handler);
    }

    [Fact]
    public void DiscordHandler_UsesSharedDmPredicateOnce()
    {
        var handler = DiscordHandlerSource();

        // Computed once and reused for remember-origin, the auto-mod skip
        // and DM-conversation routing (previously three inline copies).
        Assert.Equal(1, CountOccurrences(handler, "DiscordDmPredicates.IsDiscordDm("));
        Assert.DoesNotContain("\"DirectMessage\"", handler);
        Assert.DoesNotContain("string.IsNullOrEmpty(evt.GuildName)", handler);
    }

    [Fact]
    public void StreamEffectGate_UsesSharedGuildPredicate()
    {
        var gate = StreamEffectGateSource();

        // The guild-only gate keeps its GuildId-based semantics via the
        // helper's HasGuildId leg (documented divergence from the
        // Channel/GuildName DM predicate); it must not silently switch
        // to the DM predicate.
        Assert.Contains("DiscordDmPredicates.HasGuildId(", gate);
        Assert.DoesNotContain("string.IsNullOrEmpty(evt.GuildId)", gate);
    }
}
