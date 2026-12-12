using VyralBot.Core.Services.EventBus;

namespace VyralBot.Core.Models;

/// <summary>
/// Platform-agnostic chat message event published by every chat integration
/// (Twitch IRC, Kick Pusher, YouTube polling) alongside the platform-specific
/// chat events. Unified pipelines — commands, currency, giveaways, polls and
/// watchtime — subscribe to this single event so they work regardless of origin.
/// </summary>
public record ChatMessageReceivedEvent : EventBase
{
    /// <summary>
    /// Platform the message originated from: "Twitch", "Kick", "YouTube", ...
    /// </summary>
    public required string Platform { get; init; }

    /// <summary>
    /// Channel the message was received in (platform-specific format).
    /// </summary>
    public string Channel { get; init; } = "";

    /// <summary>
    /// Platform-assigned channel id when the source platform exposes one
    /// (Discord snowflake id). Feeds assigned-channel gating such as Discord
    /// chat-activity currency (AssignedChannelIds). Null for platforms without
    /// channel ids — callers keep working ungated (back-compat).
    /// </summary>
    public string? ChannelId { get; init; }

    /// <summary>
    /// Username (login name) of the sender.
    /// </summary>
    public required string Username { get; init; }

    /// <summary>
    /// Platform-assigned user id of the sender when the source platform
    /// provides one (Twitch user id, Kick user id, YouTube channel id,
    /// Discord snowflake). Null for platforms that do not expose it.
    /// </summary>
    public string? UserId { get; init; }

    /// <summary>
    /// Role names held by the sender when the source platform exposes them
    /// (Discord guild role names, captured at message time). NULL = the
    /// publisher did not seed roles (consumers fall back to badge flags);
    /// a non-null list — possibly empty (DMs, role-less members) — is the
    /// authoritative seeded role list. Feeds the workflow {userRoles}
    /// variable alongside the badge-derived names.
    /// </summary>
    public IReadOnlyList<string>? RoleNames { get; init; }

    /// <summary>
    /// Raw message text.
    /// </summary>
    public required string Message { get; init; }

    /// <summary>Sender holds a moderator badge.</summary>
    public bool IsModerator { get; init; }

    /// <summary>Sender holds a subscriber/member badge.</summary>
    public bool IsSubscriber { get; init; }

    /// <summary>Sender holds a VIP badge.</summary>
    public bool IsVip { get; init; }

    /// <summary>Sender is the channel's broadcaster/owner.</summary>
    public bool IsBroadcaster { get; init; }

    /// <summary>
    /// Platform-assigned message id when available. Used to deduplicate
    /// messages that can arrive through more than one transport
    /// (e.g. Kick Pusher plus webhooks).
    /// </summary>
    public string? MessageId { get; init; }
}
