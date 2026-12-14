using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Moderation;
using VyralBot.Data;

namespace VyralBot.Core.Services.StreamEffects;

/// <summary>Context for one Discord chat message that may be a stream-effect command.</summary>
/// <param name="BotId">Id of the bot instance that received the message.</param>
/// <param name="GuildId">Snowflake id of the guild the message was posted in (null for DMs).</param>
/// <param name="ChannelId">Snowflake id of the channel the message was posted in.</param>
/// <param name="SenderUserId">Discord snowflake id of the sender (mod tier lookup key).</param>
/// <param name="SenderUsername">Display name of the sender (replies + audit log).</param>
/// <param name="Message">Raw message text.</param>
public sealed record StreamEffectCommandContext(
    string BotId,
    string? GuildId,
    string ChannelId,
    string SenderUserId,
    string SenderUsername,
    string Message);

/// <summary>
/// Handles stream-effect commands (flashlights, lightson, lightsoff, streamdeck)
/// typed with an optional !/. prefix in any Discord channel. Gated by
/// <see cref="ModTiers"/> via <see cref="IModTierResolver"/>; after the tier
/// check, validation, audit-before-publish and the event construction are
/// shared with the ModCommandEngine path in
/// <see cref="StreamEffectPayloads.DispatchAsync"/> so both entry points
/// behave (and reply) identically.
/// </summary>
public sealed class StreamEffectCommandRouter
{
    /// <summary>The stream-effect command verbs, matched case-insensitively.</summary>
    public static readonly string[] Verbs = StreamEffectPayloads.Verbs;

    private readonly IModTierResolver _tiers;
    private readonly IEventBus _eventBus;
    private readonly IDataService _data;

    public StreamEffectCommandRouter(IModTierResolver tiers, IEventBus eventBus, IDataService data)
    {
        _tiers = tiers ?? throw new ArgumentNullException(nameof(tiers));
        _eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
        _data = data ?? throw new ArgumentNullException(nameof(data));
    }

    /// <summary>
    /// Optional lights guardrail preflight (issue #139): given the verb,
    /// returns the block reason when the effect must not fire, or null to
    /// proceed. Set by the DI composition (App.xaml.cs) from the lights
    /// manager's gate so a gated-off effect replies ⛔ blocked with the
    /// reason instead of a false "triggered" claim. Null keeps the legacy
    /// behaviour (the subscriber's manager gate still applies at execution).
    /// </summary>
    public Func<string, Task<string?>>? LightsGateCheck { get; set; }

    /// <summary>Chat reply when the message is a stream-effect command, or null to fall through to other handlers.</summary>
    public async Task<string?> TryHandleAsync(StreamEffectCommandContext ctx)
    {
        var tokens = (ctx.Message ?? "").Trim().TrimStart('!', '.')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return null;
        }

        var verb = tokens[0].ToLowerInvariant();
        if (!Verbs.Contains(verb))
        {
            return null;
        }

        var tier = await _tiers.ResolveTierAsync(
            ctx.BotId, ctx.GuildId, ctx.SenderUserId, ctx.SenderUsername).ConfigureAwait(false);
        if (!ModTiers.CanRun(tier, verb))
        {
            return $"⛔ {ctx.SenderUsername}, '{verb}' requires {ModTiers.MinimumTier(verb)} tier or higher.";
        }

        // Shared path: validates arguments (❌ usage reply, nothing published
        // or audited), audits BEFORE publishing, then publishes. Tier denial
        // above is unchanged and still runs before any validation.
        var result = await StreamEffectPayloads.DispatchAsync(
            _eventBus, _data, verb, tokens,
            source: "Discord",
            requestedBy: ctx.SenderUsername,
            requestedByUserId: ctx.SenderUserId,
            channelId: ctx.ChannelId,
            commandPrefix: "!",
            lightsGateCheck: LightsGateCheck).ConfigureAwait(false);

        return result.Reply;
    }
}
