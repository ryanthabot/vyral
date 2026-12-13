using VyralBot.Core.Models;
using VyralBot.Integrations.Discord.Events;

namespace VyralBot.UI.Services;

/// <summary>
/// The single Discord DM predicate helper for <c>ChatViewModel</c> (issue #258).
/// Replaces the duplicated, diverged inline checks that lived in the unified
/// and Discord-specific chat handlers and in the stream-effect gate.
///
/// The call sites legitimately differ, so each context keeps its own method
/// with its exact pre-extraction semantics — the differences are documented
/// per method below and pinned by <c>DiscordDmPredicateTests</c>, NOT silently
/// unified:
/// <list type="bullet">
/// <item><see cref="IsDiscordDm"/> (Discord-specific event): channel-name leg
/// OR empty-guild-name leg, no platform check.</item>
/// <item><see cref="IsDiscordDmMessage"/> (cross-platform event): resolved-id
/// leg OR (Discord platform AND channel-name leg), no guild leg — that event
/// type carries no GuildName at all.</item>
/// <item><see cref="HasGuildId"/> (stream-effect guild-only gate): guild-id
/// presence only, deliberately not the negation of <see cref="IsDiscordDm"/>.</item>
/// </list>
/// All channel-name/platform comparisons are ordinal case-insensitive with NO
/// trimming, exactly as the inline copies behaved. (WorkflowTriggerService has
/// its own trimming channel check for a different event shape; that file is
/// out of scope for this extraction and intentionally untouched.)
/// </summary>
internal static class DiscordDmPredicates
{
    /// <summary>Stable channel name DiscordService assigns to DM conversations.</summary>
    private const string DirectMessageChannelName = "DirectMessage";

    private static bool IsDirectMessageChannel(string? channel)
        => string.Equals(channel, DirectMessageChannelName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Discord-event context (<c>OnDiscordChatMessageReceivedAsync</c>):
    /// <c>Channel == "DirectMessage" || string.IsNullOrEmpty(GuildName)</c>.
    /// There is no platform check because <see cref="DiscordChatMessageEvent"/>
    /// is Discord by construction. The guild-name leg is a fallback for DM
    /// events whose channel name did not come through as the stable DM name;
    /// note it is <c>IsNullOrEmpty</c>, so a whitespace-only guild name does
    /// NOT count as a DM, and a guild message whose guild name is unknown
    /// (null/empty) DOES count as one — preserved as-is.
    /// </summary>
    public static bool IsDiscordDm(DiscordChatMessageEvent evt)
        => IsDirectMessageChannel(evt.Channel) || string.IsNullOrEmpty(evt.GuildName);

    /// <summary>
    /// Unified cross-platform context (<c>OnChatMessageReceivedAsync</c>):
    /// <c>resolvedDmChannelId != null || (Platform == "Discord" &amp;&amp; Channel == "DirectMessage")</c>.
    /// The platform leg matters here because the event is cross-platform: a
    /// Twitch/Kick/YouTube message in a channel literally named
    /// "DirectMessage" is not a Discord DM. There is no guild leg because
    /// <see cref="ChatMessageReceivedEvent"/> has no GuildName field. The
    /// resolved-id leg is platform-independent within this predicate (the
    /// resolver that produces it already gates on Discord platform, message
    /// id and freshness window).
    /// </summary>
    public static bool IsDiscordDmMessage(ChatMessageReceivedEvent evt, string? resolvedDmChannelId)
        => resolvedDmChannelId != null
           || (string.Equals(evt.Platform, "Discord", StringComparison.OrdinalIgnoreCase)
               && IsDirectMessageChannel(evt.Channel));

    /// <summary>
    /// Stream-effect guild-only gate (<c>TryHandleStreamEffectCommandAsync</c>):
    /// <c>!string.IsNullOrEmpty(GuildId)</c>, exactly as before. This is an
    /// identity-based guild-presence check, NOT the negation of
    /// <see cref="IsDiscordDm"/>: a message with a guild id but an empty guild
    /// name passes here while <see cref="IsDiscordDm"/> calls it a DM, and a
    /// "DirectMessage"-named channel carrying a guild id likewise passes here.
    /// Do not "simplify" this to <c>!IsDiscordDm(evt)</c> — that would change
    /// which messages may fire stream effects. Whitespace-only ids count as
    /// present (<c>IsNullOrEmpty</c>, not <c>IsNullOrWhiteSpace</c>), preserved.
    /// </summary>
    public static bool HasGuildId(DiscordChatMessageEvent evt)
        => !string.IsNullOrEmpty(evt.GuildId);
}
