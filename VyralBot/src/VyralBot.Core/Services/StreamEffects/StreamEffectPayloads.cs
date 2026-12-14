using System.Text.Json;
using VyralBot.Core.Services.EventBus;
using VyralBot.Data;
using VyralBot.Data.Entities;

namespace VyralBot.Core.Services.StreamEffects;

/// <summary>Outcome of <see cref="StreamEffectPayloads.DispatchAsync"/>.</summary>
/// <param name="Reply">Chat-ready reply (the ✨ triggered claim, a ⛔ blocked refusal, or a ❌ usage error).</param>
/// <param name="Executed">True only when the effect was audited and published.</param>
public sealed record StreamEffectDispatchResult(string Reply, bool Executed);

/// <summary>
/// Builds, validates, audits and publishes the effect for the stream-effect
/// command verbs (flashlights, lightson, lightsoff, streamdeck). This is the
/// single shared path for both Discord entry points
/// (<see cref="StreamEffectCommandRouter"/> and the ModCommandEngine streamfx
/// actions) so both construct identical events, reply identically and audit
/// with the same canonical action — validation runs once here, after each
/// caller's existing tier check. Invalid arguments get a ❌ usage reply and
/// publish/write nothing: a claim of firing must mean it fired. Lights
/// verbs also run the guardrail preflight here (issue #139): a gated-off
/// effect gets a ⛔ blocked reply with the reason and likewise
/// publishes/writes nothing.
/// </summary>
public static class StreamEffectPayloads
{
    /// <summary>The stream-effect command verbs, matched case-insensitively.</summary>
    public static readonly string[] Verbs = { "flashlights", "lightson", "lightsoff", "streamdeck" };

    /// <summary>Canonical audit action prefix for stream-effect runs (both entry points).</summary>
    public const string AuditPrefix = "streamfx:";

    /// <summary>
    /// Generic blocked reason when the lights gate check itself faults
    /// (issue #191): the raw exception message is NEVER echoed into the
    /// chat reply. Exception text routinely embeds credential/path/URL
    /// material (connection URLs with user-info or tokens, local file
    /// paths, a Hue app key sitting in a URL path segment — none of
    /// which ScrubUrlTokens-style redaction can reliably strip), so the
    /// only safe chat-bound reason is this generic one. The effect still
    /// fails closed: blocked, nothing published, nothing audited.
    /// </summary>
    public const string GateCheckFailedMessage = "⚠️ Lights gate check failed.";

    /// <summary>
    /// Anchored stream-effect detection for non-Discord platforms: the message
    /// must start (after leading whitespace) with a ! or . prefix followed by
    /// a token-boundary verb from <see cref="Verbs"/> (case-insensitive).
    /// Mid-sentence verb mentions and prefix-less text do not match. On a
    /// match, <paramref name="verb"/> receives the canonical lowercase verb.
    /// </summary>
    public static bool TryMatchVerb(string? message, out string verb)
    {
        verb = "";
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        var trimmed = message.TrimStart();
        if (trimmed.Length < 2 || (trimmed[0] != '!' && trimmed[0] != '.'))
        {
            return false;
        }

        var rest = trimmed.Substring(1);
        var end = rest.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
        var token = end < 0 ? rest : rest.Substring(0, end);
        if (token.Length == 0)
        {
            return false;
        }

        foreach (var candidate in Verbs)
        {
            if (string.Equals(token, candidate, StringComparison.OrdinalIgnoreCase))
            {
                verb = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The honest reply sent in Twitch/Kick/YouTube chat when a stream-effect
    /// verb is typed there: these commands run only in Discord mod channels
    /// (a channel configured for the bot and tagged Mod/Admin, or that bot's
    /// mod channel — see IConnectedChannelService.AcceptsStreamEffectCommandsAsync;
    /// with nothing configured they run nowhere). Nothing is published,
    /// audited or fired on that path.
    /// </summary>
    public static string BuildDiscordOnlyReply(string verb)
        => $"'!{(verb ?? "").Trim().ToLowerInvariant()}' runs only in Discord mod channels.";

    /// <summary>
    /// Builds the effect for <paramref name="verb"/>; tokens[0] is the verb and
    /// tokens[1..] are its arguments (the router's message tokenization shape).
    /// Assumes the arguments are valid — see <see cref="IsValid"/>.
    /// </summary>
    public static (string EffectType, string Payload) Build(string verb, string[] tokens)
    {
        switch (verb)
        {
            case "flashlights":
                return ("LightFlash", JsonSerializer.Serialize(new
                {
                    color = tokens.Length > 1 && tokens[1].StartsWith('#') ? tokens[1] : null,
                    times = tokens.Length > 2 && int.TryParse(tokens[2], out var times) && times is >= 1 and <= 20
                        ? times
                        : (int?)null
                }));
            case "lightson":
            case "lightsoff":
                return ("LightScene", JsonSerializer.Serialize(new { state = verb == "lightson" ? "on" : "off" }));
            default: // "streamdeck" (the only remaining verb in Verbs)
                return ("StreamDeckAction", JsonSerializer.Serialize(new { action = string.Join(' ', tokens.Skip(1)) }));
        }
    }

    /// <summary>
    /// Argument validation derived from what the subscriber actually consumes:
    /// streamdeck needs a non-empty action (an empty one is dropped
    /// downstream with only a log warning); a flashlights colour, when an
    /// argument is present, must be a #RRGGBB colour as Hue parses it
    /// (exactly six hex digits after '#'). lightson/lightsoff take no
    /// arguments and are always valid, as is a bare flashlights (the
    /// subscriber applies the configured defaults).
    /// </summary>
    public static bool IsValid(string verb, string[]? tokens)
    {
        switch (verb)
        {
            case "flashlights":
                return tokens is not { Length: > 1 } || IsValidHexColor(tokens[1]);
            case "lightson":
            case "lightsoff":
                return true;
            default: // "streamdeck" (the only remaining verb in Verbs)
                return tokens is { Length: > 1 }
                    && !string.IsNullOrWhiteSpace(string.Join(' ', tokens.Skip(1)));
        }
    }

    /// <summary>
    /// ⛔ blocked reply for a lights verb the guardrail gate refuses
    /// (issue #139): pinned format <c>⛔ '&lt;verb&gt;' blocked — &lt;reason&gt;</c>,
    /// where <paramref name="reason"/> is the gate's own user-facing block
    /// message (not configured / offline / cooldown / debounced / already
    /// running / no lights selected / gate check failed). A blocked effect
    /// publishes nothing and writes no audit row.
    /// </summary>
    public static string BuildBlockedReply(string verb, string reason)
        => $"⛔ '{verb}' blocked — {reason}";

    /// <summary>❌ usage reply for invalid arguments to <paramref name="verb"/>.</summary>
    /// <param name="commandPrefix">"!" for the router, "!mod " for the mod engine.</param>
    public static string UsageReply(string verb, string commandPrefix)
        => verb switch
        {
            "flashlights" => $"❌ Usage: {commandPrefix}flashlights [#RRGGBB] [times]",
            "streamdeck" => $"❌ Usage: {commandPrefix}streamdeck <action name>",
            _ => $"❌ Usage: {commandPrefix}{verb}"
        };

    /// <summary>
    /// The one shared construct-event/audit/reply path: validates the
    /// arguments (invalid → ❌ usage reply, nothing published or audited),
    /// runs the lights guardrail preflight when one is supplied (blocked →
    /// ⛔ blocked reply naming the reason, nothing published or audited —
    /// issue #139: the gate used to reject only inside the subscriber,
    /// after this reply had already claimed "triggered" and the audit row
    /// was written), writes the canonical <c>streamfx:&lt;verb&gt;</c> audit
    /// row BEFORE publishing so an audit failure can never produce a fired
    /// effect with no audit row (the exception propagates like any other),
    /// publishes the <see cref="StreamEffectEvent"/> and returns the ✨
    /// triggered reply. Callers run their existing tier checks before
    /// calling this. The preflight is a peek: execution through the lights
    /// manager re-gates authoritatively (and covers workflow/deck paths
    /// that never preflight).
    /// </summary>
    /// <param name="commandPrefix">"!" for the router, "!mod " for the mod engine (usage replies only).</param>
    /// <param name="lightsGateCheck">Optional lights guardrail preflight: given the verb, returns the block reason when the effect must not fire, or null to proceed. Wired by the composition root to the lights manager's gate; lights verbs only (<c>streamdeck</c> is never gated). A throwing check fails closed with a blocked reply.</param>
    public static async Task<StreamEffectDispatchResult> DispatchAsync(
        IEventBus eventBus,
        IDataService data,
        string verb,
        string[] tokens,
        string source,
        string requestedBy,
        string requestedByUserId,
        string channelId,
        string commandPrefix = "!",
        Func<string, Task<string?>>? lightsGateCheck = null)
    {
        ArgumentNullException.ThrowIfNull(eventBus);
        ArgumentNullException.ThrowIfNull(data);

        if (!IsValid(verb, tokens))
        {
            return new StreamEffectDispatchResult(UsageReply(verb, commandPrefix), false);
        }

        if (lightsGateCheck is not null && verb != "streamdeck")
        {
            string? blocked;
            try
            {
                blocked = await lightsGateCheck(verb).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Fail closed: an unchecked effect must not be reported as
                // triggered, and publishes/audits nothing. The exception
                // text is not echoed (issue #191) — it may embed secrets,
                // paths or URLs; chat gets the generic reason only.
                blocked = GateCheckFailedMessage;
            }

            if (!string.IsNullOrWhiteSpace(blocked))
            {
                return new StreamEffectDispatchResult(BuildBlockedReply(verb, blocked), false);
            }
        }

        var (effectType, payload) = Build(verb, tokens);
        var reply = $"✨ '{verb}' triggered by {requestedBy}.";

        // Audit BEFORE publishing so an audit failure can never produce a
        // fired effect with no audit row. Same insert shape on both entry
        // points: caller as the mod, the channel as the target argument,
        // Details = the chat reply.
        await data.SaveModActionAsync(new ModAction
        {
            ModUsername = requestedBy ?? "",
            ModUserId = requestedByUserId ?? "",
            TargetUsername = channelId ?? "",
            TargetUserId = "",
            Action = AuditPrefix + verb,
            Details = reply
        }).ConfigureAwait(false);

        await eventBus.PublishAsync(new StreamEffectEvent
        {
            Source = source,
            EffectType = effectType,
            Payload = payload,
            RequestedBy = requestedBy,
            ChannelId = channelId ?? ""
        }).ConfigureAwait(false);

        return new StreamEffectDispatchResult(reply, true);
    }

    private static bool IsValidHexColor(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 7 || value[0] != '#')
        {
            return false;
        }

        for (var i = 1; i < value.Length; i++)
        {
            if (!Uri.IsHexDigit(value[i]))
            {
                return false;
            }
        }

        return true;
    }
}
