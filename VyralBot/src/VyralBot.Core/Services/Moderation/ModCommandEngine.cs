using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Currency;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.StreamEffects;
using VyralBot.Data;
using VyralBot.Data.Entities;

namespace VyralBot.Core.Services.Moderation;

/// <summary>
/// Default <see cref="IModCommandEngine"/>. Gates messages to the configured
/// mod channel, resolves the caller's effective tier via
/// <see cref="IModTierResolver"/> (explicit assignment or the highest
/// Discord-role→tier mapping), enforces the <see cref="ModTiers"/> ladder,
/// executes the action and audits every executed action through
/// <see cref="IDataService.SaveModActionAsync"/>.
/// Every reply goes back into the mod channel through the bot resolved by
/// <see cref="BotResolver"/>.
///
/// Because VyralBot.Core cannot reference VyralBot.Integrations (the reference
/// direction is Integrations → Core), all Discord-specific access flows through
/// the Core-side seams (<see cref="ModChannelMessage"/>, <see cref="IModDiscordBot"/>,
/// <see cref="DiscordChatSubscriber"/>, <see cref="ModerationInvoker"/>) that the
/// App.xaml.cs composition wires to the real Discord types.
/// </summary>
public class ModCommandEngine : IModCommandEngine
{
    private const string CommandPrefix = "!mod";
    private const string DiscordPlatform = "Discord";

    /// <summary>Actions delegated to the underlying Discord command handler.</summary>
    private static readonly HashSet<string> DelegatedActions = new(StringComparer.Ordinal)
    {
        "kick", "ban", "mute", "unban", "timeout", "unmute", "purge", "slowmode"
    };

    private readonly IModRoleService _modRoles;
    private readonly IModTierResolver _tierResolver;
    private readonly IDataService _dataService;
    private readonly ICurrencyService _currency;
    private readonly GiveawayService _giveaways;
    private readonly PollService _polls;
    private readonly IEventBus _eventBus;
    private readonly ILogger<ModCommandEngine> _logger;
    // Optional: workflow system fallback for verbs the built-in engine does not
    // know (custom "!mod <verb>" workflows). Null keeps the classic behavior.
    private readonly IModWorkflowInvoker? _workflowInvoker;

    private Guid _subscriptionId;
    private bool _subscribed;

    public ModCommandEngine(
        IModRoleService modRoles,
        IModTierResolver tierResolver,
        IDataService dataService,
        ICurrencyService currency,
        GiveawayService giveaways,
        PollService polls,
        IEventBus eventBus,
        ILogger<ModCommandEngine>? logger = null,
        IModWorkflowInvoker? workflowInvoker = null)
    {
        _modRoles = modRoles ?? throw new ArgumentNullException(nameof(modRoles));
        _tierResolver = tierResolver ?? throw new ArgumentNullException(nameof(tierResolver));
        _dataService = dataService ?? throw new ArgumentNullException(nameof(dataService));
        _currency = currency ?? throw new ArgumentNullException(nameof(currency));
        _giveaways = giveaways ?? throw new ArgumentNullException(nameof(giveaways));
        _polls = polls ?? throw new ArgumentNullException(nameof(polls));
        _eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
        _logger = logger ?? NullLogger<ModCommandEngine>.Instance;
        _workflowInvoker = workflowInvoker;
    }

    /// <summary>
    /// Returns the configured mod-command channel snowflake id for the bot
    /// that received the message (the origin bot id is passed in). Null (or a
    /// null/empty result) makes the engine inert for that message. Set by the
    /// DI composition. Async because resolution reads SQLite (config + bot
    /// rows) — callers must await it rather than block a handler thread on
    /// the database. Production wiring resolves through this delegate exactly
    /// once per message in the App subscriber filter (with that message's
    /// origin bot id) and threads the result on
    /// <see cref="ModChannelMessage.ResolvedModChannelId"/> (issue #117);
    /// the engine only invokes this provider for messages that arrive
    /// without a threaded value.
    /// </summary>
    public Func<string?, Task<string?>>? ModChannelIdProvider { get; set; }

    /// <summary>
    /// Resolves the mod channel snowflake id from storage for one bot,
    /// preserving the established precedence: the explicit
    /// <c>Mod.ChannelId</c> config wins; otherwise the given (origin) bot's
    /// <c>DiscordBots.ModChannelId</c> row. A missing bot id fails closed —
    /// there is no bot whose channel this could be, so it never falls back
    /// to another (e.g. the primary/first configured) bot's channel
    /// (issue #126); null/empty means no mod channel (engine inert).
    /// Shared by the DI composition so the per-message resolution is awaited
    /// end-to-end with no sync-over-async.
    /// </summary>
    public static async Task<string?> ResolveModChannelIdAsync(IDataService dataService, string? botId)
    {
        ArgumentNullException.ThrowIfNull(dataService);

        var configured = await dataService.GetConfigValueAsync("Mod.ChannelId").ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        if (string.IsNullOrWhiteSpace(botId))
        {
            // Fail closed (issue #126): without an origin bot id there is no
            // bot whose mod channel this could be.
            return null;
        }

        var botRows = await dataService.GetDiscordBotsAsync().ConfigureAwait(false);
        return botRows.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal))?.ModChannelId;
    }

    /// <summary>
    /// Maps an event's BotId to that bot's Discord service (wrapped in
    /// <see cref="IModDiscordBot"/>). Returning null drops the command (nothing
    /// to reply with). Set by the DI composition.
    /// </summary>
    public Func<string, IModDiscordBot?>? BotResolver { get; set; }

    /// <summary>
    /// Subscribes a handler to DiscordChatMessageEvent (projected onto
    /// <see cref="ModChannelMessage"/>) and returns the subscription Guid that
    /// <see cref="StopAsync"/> unsubscribes. Set by the DI composition, e.g.:
    /// <code>
    /// engine.DiscordChatSubscriber = handler => eventBus.SubscribeAsync&lt;DiscordChatMessageEvent&gt;(
    ///     e => handler(new ModChannelMessage(e.ChannelId, e.SenderUserId, e.Username, e.Message, e.BotId)));
    /// </code>
    /// </summary>
    public Func<Func<ModChannelMessage, Task>, Task<Guid>>? DiscordChatSubscriber { get; set; }

    /// <summary>
    /// Forwards a raw moderation command line (e.g. "!kick @user") to the
    /// underlying Discord command handler for the bot with the given id, in the
    /// given channel, with callerIsModerator=true / callerIsOwner=false.
    /// Returns the handler's chat-ready response, or null when the command was
    /// not handled. Set by the DI composition.
    /// </summary>
    public Func<string, string, string?, Task<string?>>? ModerationInvoker { get; set; }

    /// <summary>
    /// Optional lights guardrail preflight for stream-effect verbs
    /// (issue #139): given the verb, returns the block reason when the
    /// effect must not fire, or null to proceed. Set by the DI composition
    /// from the lights manager's gate so a gated-off effect replies
    /// ⛔ blocked with the reason (and writes no audit row) instead of a
    /// false "triggered" claim. Null keeps the legacy behaviour (the
    /// subscriber's manager gate still applies at execution).
    /// </summary>
    public Func<string, Task<string?>>? LightsGateCheck { get; set; }

    /// <inheritdoc />
    public async Task StartAsync()
    {
        if (DiscordChatSubscriber == null)
        {
            _logger.LogWarning(
                "ModCommandEngine has no DiscordChatSubscriber wired — not listening for !mod commands");
            return;
        }

        if (_subscribed)
        {
            return;
        }

        _subscriptionId = await DiscordChatSubscriber(HandleMessageAsync).ConfigureAwait(false);
        _subscribed = true;
        _logger.LogInformation(
            "ModCommandEngine subscribed to Discord chat messages (subscription {SubscriptionId})", _subscriptionId);
    }

    /// <inheritdoc />
    public Task StopAsync()
    {
        if (_subscribed)
        {
            _eventBus.Unsubscribe(_subscriptionId);
            _subscribed = false;
            _logger.LogInformation(
                "ModCommandEngine unsubscribed from Discord chat messages (subscription {SubscriptionId})",
                _subscriptionId);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Handles one projected Discord chat message. Public because the DI
    /// composition (and the tests) feed it directly; the engine's own
    /// subscription path calls it too.
    /// </summary>
    public async Task HandleMessageAsync(ModChannelMessage? message)
    {
        if (message == null || string.IsNullOrWhiteSpace(message.Message))
        {
            return;
        }

        // Single-resolve per message (issue #117): the App subscriber filter
        // already resolved the mod channel for this message and threads the
        // result on the message, so the engine must not hit SQLite again.
        // Only direct callers that supply no threaded value fall back to the
        // provider — exactly once, for the message's origin bot (issue #126)
        // — and a provider fault there (or a fault flagged by the filter)
        // surfaces as a reply-path failure below, never as an unhandled
        // exception.
        if (message.ModChannelResolutionFaulted)
        {
            await ReplyModChannelResolutionFaultAsync(message, fault: null).ConfigureAwait(false);
            return;
        }

        string? modChannelId;
        if (message.HasResolvedModChannelId)
        {
            modChannelId = message.ResolvedModChannelId;
        }
        else if (ModChannelIdProvider != null)
        {
            try
            {
                modChannelId = await ModChannelIdProvider(message.BotId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await ReplyModChannelResolutionFaultAsync(message, ex).ConfigureAwait(false);
                return;
            }
        }
        else
        {
            modChannelId = null;
        }
        if (string.IsNullOrWhiteSpace(modChannelId))
        {
            // No mod channel configured — the engine is intentionally inert.
            return;
        }

        if (string.IsNullOrWhiteSpace(message.ChannelId) ||
            !string.Equals(message.ChannelId.Trim(), modChannelId!.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            // Only the mod channel carries !mod commands.
            return;
        }

        var text = message.Message.Trim();
        if (!TryParseCommand(text, out var action, out var args))
        {
            return;
        }

        var bot = BotResolver?.Invoke(message.BotId ?? "");
        if (bot == null)
        {
            _logger.LogWarning(
                "Ignoring !mod command from {Username}: no bot resolved for BotId {BotId}",
                message.Username, message.BotId);
            return;
        }

        try
        {
            await HandleCoreAsync(bot, modChannelId!.Trim(), message, action, args).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling !mod command '{Message}' from {Username}", text, message.Username);
            await ReplyAsync(bot, modChannelId!, "❌ Something went wrong while running that mod command.").ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------
    // parsing + dispatch
    // ------------------------------------------------------------------

    private static bool TryParseCommand(string text, out string? action, out string[] args)
    {
        action = null;
        args = Array.Empty<string>();

        if (!text.StartsWith(CommandPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // "!moderator ..." or "!modded ..." are NOT mod commands; "!mod" alone
        // or followed by whitespace is.
        if (text.Length > CommandPrefix.Length && !char.IsWhiteSpace(text[CommandPrefix.Length]))
        {
            return false;
        }

        var tokens = text.Split(Whitespace, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2)
        {
            return true; // bare "!mod" → usage reply
        }

        action = tokens[1].ToLowerInvariant();
        args = tokens.Skip(2).ToArray();
        return true;
    }

    private static readonly char[] Whitespace = { ' ', '\t', '\r', '\n' };

    private async Task HandleCoreAsync(
        IModDiscordBot bot, string modChannelId, ModChannelMessage message, string? action, string[] args)
    {
        if (action == null)
        {
            await ReplyAsync(bot, modChannelId, BuildUsage()).ConfigureAwait(false);
            return;
        }

        var tier = await _tierResolver.ResolveTierAsync(
            message.BotId ?? "",
            message.GuildId,
            message.SenderUserId ?? "",
            message.Username).ConfigureAwait(false);
        if (string.IsNullOrEmpty(tier))
        {
            await ReplyAsync(bot, modChannelId, "❌ You are not a moderator.").ConfigureAwait(false);
            return;
        }

        if (ModTiers.MinimumTier(action) == null)
        {
            // Unknown to the built-in engine — offer the verb to the workflow
            // system first (custom !mod verbs). A matched workflow's reply is
            // audited + delivered exactly like an executed built-in action;
            // no match falls through to the classic unknown-action reply.
            if (_workflowInvoker is not null)
            {
                var workflowReply = await _workflowInvoker.TryInvokeAsync(
                    action, string.Join(" ", args), message.BotId ?? "", message.GuildId,
                    message.ChannelId ?? "", message.Username ?? "", message.SenderUserId ?? "")
                    .ConfigureAwait(false);
                if (workflowReply is not null)
                {
                    await _dataService.SaveModActionAsync(new ModAction
                    {
                        ModUsername = message.Username ?? "",
                        ModUserId = message.SenderUserId ?? "",
                        TargetUsername = "",
                        TargetUserId = "",
                        Action = action,
                        Details = workflowReply
                    }).ConfigureAwait(false);

                    await ReplyAsync(bot, modChannelId, workflowReply).ConfigureAwait(false);
                    return;
                }
            }

            await ReplyAsync(bot, modChannelId, $"❌ Unknown mod action '{action}'. {BuildUsage()}").ConfigureAwait(false);
            return;
        }

        if (!ModTiers.CanRun(tier, action))
        {
            var minimum = ModTiers.MinimumTier(action)!;
            await ReplyAsync(bot, modChannelId, $"❌ '{action}' requires {minimum} or higher.").ConfigureAwait(false);
            return;
        }

        var (reply, target, executed) = await ExecuteAsync(action, args, message).ConfigureAwait(false);

        // Stream-effect actions are validated, audited (canonical
        // "streamfx:<verb>") and published inside
        // StreamEffectPayloads.DispatchAsync — audit BEFORE publish, exactly
        // like the router — so the generic audit below must not write a
        // second, divergent row for them.
        if (executed && !StreamEffectPayloads.Verbs.Contains(action))
        {
            await _dataService.SaveModActionAsync(new ModAction
            {
                ModUsername = message.Username ?? "",
                ModUserId = message.SenderUserId ?? "",
                TargetUsername = target ?? "",
                TargetUserId = "",
                Action = action,
                Details = reply
            }).ConfigureAwait(false);
        }

        if (reply != null)
        {
            await ReplyAsync(bot, modChannelId, reply).ConfigureAwait(false);
        }
    }

    private async Task<(string? Reply, string? TargetUsername, bool Executed)> ExecuteAsync(
        string action, string[] args, ModChannelMessage message)
    {
        switch (action)
        {
            case "addcurrency":
            case "removecurrency":
                return await HandleCurrencyChangeAsync(action, args, message).ConfigureAwait(false);
            case "setbalance":
                return await HandleSetBalanceAsync(args, message).ConfigureAwait(false);
            case "startgiveaway":
                return await HandleStartGiveawayAsync(args, message).ConfigureAwait(false);
            case "cancelgiveaway":
                return await HandleCancelGiveawayAsync().ConfigureAwait(false);
            case "draw":
            case "drawwinners":
                return await HandleDrawAsync().ConfigureAwait(false);
            case "startpoll":
                return await HandleStartPollAsync(args, message).ConfigureAwait(false);
            case "endpoll":
                return await HandleEndPollAsync().ConfigureAwait(false);
            case "assignmod":
                return await HandleAssignModAsync(args, message).ConfigureAwait(false);
            case "flashlights":
            case "lightson":
            case "lightsoff":
            case "streamdeck":
                return await HandleStreamEffectAsync(action, args, message).ConfigureAwait(false);
            default:
                return await HandleDelegatedModerationAsync(action, args, message).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------
    // currency actions
    // ------------------------------------------------------------------

    private async Task<(string? Reply, string? TargetUsername, bool Executed)> HandleCurrencyChangeAsync(
        string action, string[] args, ModChannelMessage message)
    {
        if (args.Length < 2 ||
            !int.TryParse(args[1], out var amount) || amount <= 0)
        {
            return ($"❌ Usage: !mod {action} <username> <amount>", null, false);
        }

        var target = NormalizeTarget(args[0]);
        if (target.Length == 0)
        {
            return ($"❌ Usage: !mod {action} <username> <amount>", null, false);
        }

        var currencyName = await GetCurrencyNameAsync().ConfigureAwait(false);
        var reason = $"Mod {action} by {message.Username}";
        var isAdd = action == "addcurrency";

        var ok = isAdd
            ? await _currency.AddCurrencyAsync(target, DiscordPlatform, amount, reason, "Admin").ConfigureAwait(false)
            : await _currency.RemoveCurrencyAsync(target, DiscordPlatform, amount, reason, "Admin").ConfigureAwait(false);

        if (!ok)
        {
            var failure = isAdd
                ? $"❌ Failed to add {currencyName} to @{target}."
                : $"❌ Failed to remove {currencyName} from @{target} (insufficient balance?).";
            return (failure, target, true);
        }

        var balance = await _currency.GetBalanceAsync(target, DiscordPlatform).ConfigureAwait(false);
        var reply = isAdd
            ? $"✅ Added {amount:N0} {currencyName} to @{target}. New balance: {balance:N0}."
            : $"✅ Removed {amount:N0} {currencyName} from @{target}. New balance: {balance:N0}.";
        return (reply, target, true);
    }

    private async Task<(string? Reply, string? TargetUsername, bool Executed)> HandleSetBalanceAsync(
        string[] args, ModChannelMessage message)
    {
        if (args.Length < 2 ||
            !int.TryParse(args[1], out var amount) || amount < 0)
        {
            return ("❌ Usage: !mod setbalance <username> <amount>", null, false);
        }

        var target = NormalizeTarget(args[0]);
        if (target.Length == 0)
        {
            return ("❌ Usage: !mod setbalance <username> <amount>", null, false);
        }

        var currencyName = await GetCurrencyNameAsync().ConfigureAwait(false);
        var current = await _currency.GetBalanceAsync(target, DiscordPlatform).ConfigureAwait(false);
        var delta = amount - current;
        var reason = $"Mod setbalance by {message.Username}";

        var ok = true;
        if (delta > 0)
        {
            ok = await _currency.AddCurrencyAsync(target, DiscordPlatform, delta, reason, "Admin").ConfigureAwait(false);
        }
        else if (delta < 0)
        {
            ok = await _currency.RemoveCurrencyAsync(target, DiscordPlatform, -delta, reason, "Admin").ConfigureAwait(false);
        }

        if (!ok)
        {
            return ($"❌ Failed to set balance for @{target}.", target, true);
        }

        return ($"✅ Set @{target}'s balance to {amount:N0} {currencyName}.", target, true);
    }

    private async Task<string> GetCurrencyNameAsync()
    {
        try
        {
            var settings = await _currency.GetSettingsAsync().ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(settings?.CurrencyName) ? "points" : settings!.CurrencyName!;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the currency name for mod replies — falling back to 'points'");
            return "points";
        }
    }

    // ------------------------------------------------------------------
    // giveaway actions
    // ------------------------------------------------------------------

    private async Task<(string? Reply, string? TargetUsername, bool Executed)> HandleStartGiveawayAsync(
        string[] args, ModChannelMessage message)
    {
        if (args.Length < 3 ||
            !int.TryParse(args[1], out var winnerCount) || winnerCount <= 0)
        {
            return ("❌ Usage: !mod startgiveaway <name> <winnerCount> <keyword>", null, false);
        }

        var name = args[0];
        var keyword = args[2];

        try
        {
            var giveaway = await _giveaways.CreateGiveawayAsync(
                name,
                $"Mod giveaway by {message.Username}",
                keyword,
                winnerCount).ConfigureAwait(false);

            var started = await _giveaways.StartGiveawayAsync(giveaway.Id).ConfigureAwait(false);
            if (!started)
            {
                return ("❌ Could not start the giveaway (another giveaway may already be active).", null, true);
            }

            return ($"✅ Giveaway '{name}' started — {winnerCount} winner(s). Enter with !{keyword}!", null, true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create the mod giveaway '{Name}'", name);
            return ("❌ Failed to create the giveaway.", null, false);
        }
    }

    private async Task<(string? Reply, string? TargetUsername, bool Executed)> HandleCancelGiveawayAsync()
    {
        var active = await _giveaways.GetActiveGiveawayAsync().ConfigureAwait(false);
        if (active == null)
        {
            return ("❌ No active giveaway to cancel.", null, false);
        }

        var ok = await _giveaways.CancelGiveawayAsync(active.Id).ConfigureAwait(false);
        return ok
            ? ($"✅ Cancelled giveaway '{active.Name}'.", null, true)
            : ("❌ Failed to cancel the giveaway.", null, true);
    }

    private async Task<(string? Reply, string? TargetUsername, bool Executed)> HandleDrawAsync()
    {
        var active = await _giveaways.GetActiveGiveawayAsync().ConfigureAwait(false);
        if (active == null)
        {
            return ("❌ No active giveaway to draw.", null, false);
        }

        var (ok, winners, drawMessage) = await _giveaways.DrawWinnersAsync(active.Id).ConfigureAwait(false);
        if (!ok)
        {
            return ($"❌ Draw failed: {drawMessage}", null, true);
        }

        return ($"✅ Draw complete for '{active.Name}' — winners: {string.Join(", ", winners)}", null, true);
    }

    // ------------------------------------------------------------------
    // poll actions
    // ------------------------------------------------------------------

    private async Task<(string? Reply, string? TargetUsername, bool Executed)> HandleStartPollAsync(
        string[] args, ModChannelMessage message)
    {
        // Format: !mod startpoll <question> | <option 1> | <option 2> [...]
        var joined = string.Join(" ", args);
        var parts = joined.Split('|');
        var question = parts[0].Trim();
        var options = parts.Skip(1).Select(p => p.Trim()).Where(p => p.Length > 0).ToArray();

        if (question.Length == 0 || options.Length < 2)
        {
            return ("❌ Usage: !mod startpoll <question> | <option 1> | <option 2> [...]", null, false);
        }

        try
        {
            var poll = await _polls.CreatePollAsync(question, options, message.Username ?? "mod").ConfigureAwait(false);
            var started = await _polls.StartPollAsync(poll.Id).ConfigureAwait(false);
            if (!started)
            {
                return ("❌ Could not start the poll.", null, true);
            }

            return ($"✅ Poll started: {question} ({options.Length} options)", null, true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create the mod poll '{Question}'", question);
            return ("❌ Failed to create the poll.", null, false);
        }
    }

    private async Task<(string? Reply, string? TargetUsername, bool Executed)> HandleEndPollAsync()
    {
        var active = await _polls.GetActivePollAsync().ConfigureAwait(false);
        if (active == null)
        {
            return ("❌ No active poll to end.", null, false);
        }

        var (ok, _, endMessage) = await _polls.EndPollAsync(active.Id).ConfigureAwait(false);
        if (!ok)
        {
            return ($"❌ {endMessage}", null, true);
        }

        return ($"✅ Poll ended. {endMessage}", null, true);
    }

    // ------------------------------------------------------------------
    // role assignment
    // ------------------------------------------------------------------

    private async Task<(string? Reply, string? TargetUsername, bool Executed)> HandleAssignModAsync(
        string[] args, ModChannelMessage message)
    {
        if (args.Length < 2)
        {
            return ("❌ Usage: !mod assignmod <userIdOrName> <TrialMod|Mod|SeniorMod|Admin>", null, false);
        }

        var target = NormalizeTarget(args[0]);
        if (target.Length == 0)
        {
            return ("❌ Usage: !mod assignmod <userIdOrName> <TrialMod|Mod|SeniorMod|Admin>", null, false);
        }

        var canonicalTier = ModTiers.NormalizeTier(args[1]);
        if (canonicalTier == null)
        {
            return ($"❌ Unknown tier '{args[1]}'. Valid tiers: {string.Join(", ", ModTiers.TierNames)}.", null, false);
        }

        try
        {
            await _modRoles.AssignAsync(target, target, canonicalTier, message.Username ?? "").ConfigureAwait(false);
            return ($"✅ {target} now holds the {canonicalTier} mod tier.", target, true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to assign mod tier '{Tier}' to {Target}", canonicalTier, target);
            return ("❌ Failed to assign the mod tier.", target, false);
        }
    }

    // ------------------------------------------------------------------
    // stream effects (flashlights/lightson/lightsoff/streamdeck)
    // ------------------------------------------------------------------

    private async Task<(string? Reply, string? TargetUsername, bool Executed)> HandleStreamEffectAsync(
        string verb, string[] args, ModChannelMessage message)
    {
        // DispatchAsync expects tokens[0] to be the verb — the same
        // tokenization shape the !/.-prefixed router messages have. It
        // validates the arguments (❌ usage reply, nothing published or
        // audited), audits BEFORE publishing and constructs the event —
        // the exact shared path the router uses. Tier checks already ran
        // in HandleCoreAsync before this point.
        var tokens = new[] { verb }.Concat(args).ToArray();
        var result = await StreamEffectPayloads.DispatchAsync(
            _eventBus, _dataService, verb, tokens,
            source: DiscordPlatform,
            requestedBy: message.Username,
            requestedByUserId: message.SenderUserId ?? "",
            channelId: message.ChannelId ?? "",
            commandPrefix: "!mod ",
            lightsGateCheck: LightsGateCheck).ConfigureAwait(false);

        return (result.Reply, null, result.Executed);
    }

    // ------------------------------------------------------------------
    // delegated Discord moderation (kick/ban/mute/unban/timeout/unmute/purge/slowmode)
    // ------------------------------------------------------------------

    private async Task<(string? Reply, string? TargetUsername, bool Executed)> HandleDelegatedModerationAsync(
        string action, string[] args, ModChannelMessage message)
    {
        if (ModerationInvoker == null)
        {
            return ("❌ Moderation commands are not wired up.", null, false);
        }

        if (!DelegatedActions.Contains(action))
        {
            return ($"❌ Unknown mod action '{action}'.", null, false);
        }

        if (args.Length == 0)
        {
            return ($"❌ Usage: !mod {action} <args...>", null, false);
        }

        // The underlying Discord handler implements timeouts as its "mute"
        // command (timeout in minutes); "timeout" is this engine's alias.
        var underlying = action == "timeout" ? "mute" : action;
        var commandLine = "!" + underlying + " " + string.Join(" ", args);

        var response = await ModerationInvoker(message.BotId ?? "", commandLine, message.ChannelId).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(response))
        {
            return ($"❌ '{action}' failed (is the bot connected and allowed to do that?).",
                TargetFromArgs(args), true);
        }

        return (response, TargetFromArgs(args), true);
    }

    // ------------------------------------------------------------------
    // small helpers
    // ------------------------------------------------------------------

    private static string NormalizeTarget(string raw)
        => (raw ?? "").Trim().TrimStart('@');

    private static string TargetFromArgs(string[] args)
    {
        var first = args.Length > 0 ? NormalizeTarget(args[0]) : "";
        return first;
    }

    private static string BuildUsage()
    {
        // Admin is the cumulative full command list.
        return $"Usage: !mod <action> [args...] — actions: {string.Join(", ", ModTiers.Admin)}.";
    }

    /// <summary>
    /// Reply-path failure for a mod-channel resolution fault (issue #117):
    /// logs the fault and, for an actual <c>!mod</c> attempt (issue #144),
    /// replies with the generic error text in the origin channel through the
    /// resolved bot — the same surface as a failure inside
    /// <see cref="HandleCoreAsync"/>. Ordinary chatter never gets a reply (an
    /// SQLite outage must not spam every channel), and nothing here may throw:
    /// a missing/throwing bot resolver degrades to a log line, and
    /// <see cref="ReplyAsync"/> already swallows send failures.
    ///
    /// Plain stream-effect verbs (<c>!flashlights</c> …) deliberately get NO
    /// reply from this path (issue #168): they are owned by the separate
    /// router subscriber (ChatViewModel → StreamEffectCommandRouter), whose
    /// independent channel gate may succeed during a partial outage while
    /// this path faults. Replying here as well produced both the router's
    /// “triggered” success reply and this generic fault reply for one
    /// message. The fault path still executes nothing for plain verbs
    /// (fail-closed, issue #144); only the reply belongs to the router.
    /// </summary>
    private async Task ReplyModChannelResolutionFaultAsync(ModChannelMessage message, Exception? fault)
    {
        // Only actual !mod attempts surface (and log) the fault: ordinary
        // chatter would have been dropped by the parse/channel gates anyway,
        // and logging every message during a storage outage would spam.
        // Plain stream-effect verbs are excluded (issue #168, see above):
        // TryParseCommand matches !mod (bare or followed by whitespace) only.
        if (!TryParseCommand(message.Message.Trim(), out _, out _) ||
            string.IsNullOrWhiteSpace(message.ChannelId))
        {
            return;
        }

        if (fault != null)
        {
            _logger.LogError(fault,
                "Failed to resolve the Discord mod channel for a command from {Username} — replying with a failure",
                message.Username);
        }
        else
        {
            _logger.LogError(
                "The Discord mod channel resolution faulted upstream for a command from {Username} — replying with a failure",
                message.Username);
        }

        IModDiscordBot? bot;
        try
        {
            bot = BotResolver?.Invoke(message.BotId ?? "");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Could not resolve a bot to report the mod channel resolution failure for {Username}",
                message.Username);
            return;
        }

        if (bot == null)
        {
            _logger.LogWarning(
                "Ignoring mod channel resolution failure for {Username}: no bot resolved for BotId {BotId}",
                message.Username, message.BotId);
            return;
        }

        await ReplyAsync(bot, message.ChannelId!, "❌ Something went wrong while running that mod command.").ConfigureAwait(false);
    }

    private async Task ReplyAsync(IModDiscordBot bot, string channelId, string text)
    {
        try
        {
            await bot.SendToChannelAsync(channelId, text, null).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send a mod reply into channel {ChannelId}", channelId);
        }
    }
}
