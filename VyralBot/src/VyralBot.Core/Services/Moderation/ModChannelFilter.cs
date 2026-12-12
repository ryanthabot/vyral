using VyralBot.Core.Services.Channels;
using VyralBot.Core.Services.StreamEffects;

namespace VyralBot.Core.Services.Moderation;

/// <summary>Outcome of the App subscriber filter's per-message gating.</summary>
public enum ModChannelFilterDecisionKind
{
    /// <summary>Do not invoke the engine handler at all.</summary>
    Drop,

    /// <summary>Forward with the threaded resolution (no fault).</summary>
    Forward,

    /// <summary>
    /// Forward fault-flagged (<see cref="ModChannelMessage.ModChannelResolutionFaulted"/>):
    /// the engine executes nothing and answers an actual <c>!mod</c> attempt
    /// with the generic failure reply (plain stream-effect verbs get no
    /// engine reply — issue #168).
    /// </summary>
    ForwardFaulted
}

/// <summary>
/// Threaded filter outcome for one Discord message: the decision plus the
/// values to stamp onto the forwarded <see cref="ModChannelMessage"/>.
/// </summary>
public sealed record ModChannelFilterDecision(
    ModChannelFilterDecisionKind Kind,
    string? ResolvedModChannelId,
    bool HasResolvedModChannelId,
    bool ModChannelResolutionFaulted);

/// <summary>
/// The App subscriber filter's gating decision (issue #144, extracted from
/// App.xaml.cs so the fault paths are unit-testable): resolve the mod channel
/// exactly once per message (issue #117 threading; resolution precedence
/// itself lives in the supplied provider delegate — issue #79 — and is
/// unchanged here), then decide forwarding.
///
/// Fault semantics (fail closed, never throw):
/// - Resolution fault: ordinary chatter is dropped at the filter (unchanged
///   externally — the engine dropped it anyway — but it no longer reaches the
///   engine during an outage); a <c>!mod</c>/streamfx attempt is forwarded
///   fault-flagged so the engine executes nothing. The engine's fault reply
///   itself is <c>!mod</c>-only (issue #168): plain stream-effect verbs are
///   owned by the router subscriber, so the engine stays silent for them
///   here and a partial-outage success reply from the router can never be
///   paired with an engine fault reply for the same message.
/// - <see cref="IConnectedChannelService.AcceptsCommandsAsync"/> fault (or a
///   missing service) on a non-mod channel: a command attempt fails closed
///   the same way (fault-flagged forward, no execution; generic reply for
///   <c>!mod</c> attempts only — issue #168); ordinary messages pass through
///   normally (the engine drops them because the channel is not the mod
///   channel).
/// </summary>
public static class ModChannelFilter
{
    private const string CommandPrefix = "!mod";

    /// <summary>
    /// True for an actual command attempt: a token-boundary <c>!mod</c>
    /// (bare or followed by whitespace — <c>!moderator</c> is not) or an
    /// anchored stream-effect verb (<c>!flashlights</c>, <c>.lightsoff</c>, …)
    /// via <see cref="StreamEffectPayloads.TryMatchVerb"/>. Mid-sentence verb
    /// mentions and prefix-less text are ordinary chatter.
    /// </summary>
    public static bool IsCommandAttempt(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        var text = message.Trim();
        if (text.StartsWith(CommandPrefix, StringComparison.OrdinalIgnoreCase) &&
            (text.Length == CommandPrefix.Length || char.IsWhiteSpace(text[CommandPrefix.Length])))
        {
            return true;
        }

        return StreamEffectPayloads.TryMatchVerb(text, out _);
    }

    /// <summary>
    /// Decides forwarding for one message. Calls
    /// <paramref name="resolveModChannelId"/> exactly once (when supplied),
    /// for the message's origin bot (issue #126), so the #117 single-resolve
    /// threading is preserved, and never throws: both the resolution and the
    /// connected-channel check are wrapped, with faults reported through
    /// <paramref name="onFault"/> for logging.
    /// </summary>
    public static async Task<ModChannelFilterDecision> DecideAsync(
        string? message,
        string? channelId,
        string botId,
        Func<string?, Task<string?>>? resolveModChannelId,
        IConnectedChannelService? connectedChannels,
        Action<Exception, string>? onFault = null)
    {
        string? modChannelId = null;
        var resolutionFaulted = false;
        try
        {
            modChannelId = resolveModChannelId != null
                ? await resolveModChannelId(botId).ConfigureAwait(false)
                : null;
        }
        catch (Exception ex)
        {
            onFault?.Invoke(ex, "Failed to resolve the Discord mod channel in the mod-command filter");
            resolutionFaulted = true;
        }

        var isCommandAttempt = IsCommandAttempt(message);

        if (resolutionFaulted)
        {
            // Fail closed at the filter during an outage: ordinary chatter
            // stops here; command attempts go down the engine's fault path
            // (nothing executed; generic fault reply for !mod attempts
            // only — issue #168, plain verbs are router-owned).
            return isCommandAttempt
                ? new ModChannelFilterDecision(
                    ModChannelFilterDecisionKind.ForwardFaulted, null, false, true)
                : new ModChannelFilterDecision(
                    ModChannelFilterDecisionKind.Drop, null, false, true);
        }

        var isModChannel = !string.IsNullOrWhiteSpace(channelId) &&
            string.Equals(channelId.Trim(), modChannelId?.Trim(), StringComparison.OrdinalIgnoreCase);
        if (isModChannel)
        {
            return new ModChannelFilterDecision(
                ModChannelFilterDecisionKind.Forward, modChannelId, true, false);
        }

        bool accepts;
        try
        {
            if (connectedChannels == null)
            {
                throw new InvalidOperationException("Connected channel service is not available");
            }

            accepts = await connectedChannels
                .AcceptsCommandsAsync(botId ?? "", channelId ?? "")
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            onFault?.Invoke(ex, "Failed to check connected channels in the mod-command filter");
            // Fail closed for command attempts (fault-flagged forward: the
            // engine executes nothing and replies generically only for
            // !mod attempts — issue #168); ordinary messages pass through
            // (the engine drops non-mod channels).
            return isCommandAttempt
                ? new ModChannelFilterDecision(
                    ModChannelFilterDecisionKind.ForwardFaulted, modChannelId, true, true)
                : new ModChannelFilterDecision(
                    ModChannelFilterDecisionKind.Forward, modChannelId, true, false);
        }

        return accepts
            ? new ModChannelFilterDecision(
                ModChannelFilterDecisionKind.Forward, modChannelId, true, false)
            : new ModChannelFilterDecision(
                ModChannelFilterDecisionKind.Drop, modChannelId, true, false);
    }
}
