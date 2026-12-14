using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Globalization;
using System.Threading;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.EventBus.Events;
using VyralBot.Core.Services.Moderation;
using VyralBot.Data;
using VyralBot.Integrations.Discord;
using VyralBot.Integrations.Discord.Events;
using VyralBot.Integrations.Kick;
using VyralBot.Integrations.Kick.Events;
using VyralBot.Integrations.Twitch;
using VyralBot.Integrations.Twitch.Events;
using VyralBot.Integrations.YouTube.Events;
using VyralBot.Workflows.Abstractions;
using VyralBot.Workflows.Expressions;
using VyralBot.Workflows.Models;
using VyralBot.Workflows.Persistence;
using VyralBot.Workflows.Runtime;
using ExecutionContext = VyralBot.Workflows.Runtime.ExecutionContext;

namespace VyralBot.UI.Services;

/// <summary>
/// Wires WORKFLOW TRIGGERS into the running app (Context/BotGhostLikeIntegration.md
/// phases 3, 11, 13, 14, 15, 16, 25) by feeding the VyralBot.Workflows engine
/// (<see cref="WorkflowRuntime"/>) from six trigger sources:
///
///  • COMMAND triggers — matched from ChatViewModel's generic chat pipeline via
///    <see cref="TryHandleCommand"/> (one hook, cheaper and simpler than every
///    platform republishing chat through a second subscription). Command names
///    match the Core CommandService convention: "!name", "?name" or ".name",
///    case-insensitive; a match consumes the message (CommandService, currency,
///    giveaways, polls and watchtime never see it), everything else flows on
///    exactly as before. Echo filtering and dedup happen upstream in
///    ChatViewModel, so the bot never triggers itself.
///
///  • DISCORD SLASH COMMAND triggers ("slash_command") — native Discord
///    interaction events arrive through the <see cref="WorkflowDiscordBridge"/>
///    (which translates DiscordService's gateway events into the engine's
///    <see cref="WorkflowSlashInvocation"/> records). <see cref="TryHandleSlashCommand"/>
///    normalizes the invoked command name (same normalization the bot's
///    registration uses), matches ENABLED slash workflows and executes them
///    with Platform="Discord" and per-origin bot routing. A 5-second dedup
///    window per bot|command|user|channel guards against double delivery when
///    more than one path could surface the same user action.
///
///  • DISCORD COMPONENT triggers ("button_click" / "select_menu") — component
///    custom ids use the "vyralwf:{workflowId}(:{extra})?" namespace; the
///    bridge raises <see cref="WorkflowComponentInteraction"/> and
///    <see cref="TryHandleComponent"/> resolves the workflow by EXACT
///    ComponentKey first (component CHILD workflows — button/menu sub-flows
///    the editor materializes as real rows — carry the full custom id in
///    <c>Workflow.ComponentKey</c>), falling back to the classic BY-ID path.
///    Foreign or unknown custom ids are silently ignored (debug log).
///
///  • EVENT triggers — typed EventBus subscriptions (IEventBus.SubscribeAsync)
///    for Twitch follow/subscribe/resub/gift-sub/raid/cheer, Kick
///    follow/subscribe/gift-sub/host/reward-redeemed/kicks-gifted records,
///    Discord member-joined/boost records, and YouTube Super Chat/Sticker
///    records. Workflow EventType values are normalized case-insensitively
///    with a few aliases ("sub"→subscribe, "bits"→cheer, "gift"/"gifted"
///    →giftsub, "hosted"→host, "raided"→raid, "join"/"memberjoined"
///    →discordmemberjoined, "boost"→discordboost,
///    "streamstart"/"online"/"golive"→streamlive,
///    "streamend"/"offline"→streamoffline). YouTube Super Chats
///    dispatch their OWN "superchat" key — NOT "cheer", which already carries
///    Twitch bits via the "bits" alias — so workflows can target Twitch bits
///    or YouTube Super Chats precisely (the Platform filter separates them
///    too). YouTube memberships likewise dispatch their OWN "membership"
///    key — NOT "subscribe" (Twitch/Kick subs) — so both are separately
///    targetable. Platform filtering: workflow Trigger.Platform null/empty
///    /"Any"/"All" matches every platform, otherwise an exact
///    case-insensitive match is required.
///
///  • TIMER triggers — a 60s internal System.Threading.Timer evaluates each
///    enabled timer workflow's IntervalMinutes. LIMITATION (V1): last-run times
///    live in an in-memory dictionary, so they do not survive restarts or
///    profile switches — a timer whose interval elapsed while the app was down
///    (or that never ran) fires on the first tick after StartAsync, the same
///    first-tick behavior as CommandTimerService.
///
///  • MANUAL triggers — <see cref="RunManual"/> for the editor's Run button,
///    with a synthetic context (username "Manual"). Runs regardless of
///    Enabled so disabled drafts stay debuggable.
///
///  • MOD-COMMAND triggers ("mod_command") — custom "!mod &lt;verb&gt;" verbs.
///    ModCommandEngine's unknown-verb fallback (Core's IModWorkflowInvoker,
///    implemented by ModWorkflowInvoker over this service) resolves the
///    caller's effective tier via IModTierResolver, gates it against the
///    trigger's MinimumTier (<see cref="TryHandleModCommandAsync"/>) and
///    executes the flow AWAITED, returning a confirmation the engine audits.
///    Built-in engine verbs keep precedence — they never reach this path.
///
/// COMMAND OPTIONS (Workflow.Options, authored in the flow editor): channel
/// restrictions and DM/guild scoping are enforced BEFORE an execution is
/// built (see <see cref="EvaluateOptions"/>); "Moderator"/role-name
/// permissions are enforced AFTER the context is built, against the seeded
/// "userRoles"/"isModerator" variables (see <see cref="TryAllowPermission"/>),
/// and the per-user cooldown is only CHECKED up front — its key is STAMPED by
/// <see cref="TryStampOptionCooldown"/> after the permission checks succeed,
/// so a permission-denied user never burns the cooldown. Command triggers
/// additionally honor the trigger-options "platforms" filter
/// (Trigger.Platforms): a non-empty list restricts the command to the named
/// publishing platforms (case-insensitive; null/empty = all platforms).
/// Every command/slash/component trigger seeds its context with identity
/// variables (userRoles/userId/isBot) supplied by the caller when available.
/// Seeding is explicit (issue #87): a caller that KNOWS the invoking user's
/// roles passes a non-null userRoles — "" meaning "seeded, holds no roles" —
/// and BuildContext records that as "userRolesSeeded"="true", distinct from an
/// unseeded null. Role conditions treat a seeded list as authoritative (an
/// unseeded IfUserHasRoleNode may still consult the Discord bridge), and
/// permission options FAIL CLOSED on user-invoked Discord triggers whenever
/// the required role/moderator standing is not positively seeded — the old
/// fail-open on empty roles let every Discord user through slash/component
/// and non-badged Discord text users through role-gated commands. The
/// fail-open path now applies only to unseeded NON-Discord / non-user-invoked
/// contexts (timer/event/manual, legacy callers). Discord workflow commands
/// (text, slash, component) additionally honor the per-bot AllowedChannels
/// list for non-moderators, mirroring CommandService.
///
/// SLASH AUTO-REGISTRATION: after every workflow cache load (start + editor
/// reloads) every enabled slash workflow's command name is registered
/// best-effort on every CONNECTED Discord bot — with the workflow's typed
/// parameters as Discord slash options when authored — and re-registered when
/// a bot starts later (manager ServiceStarted). Component child workflows
/// (button_click/select_menu rows with a ComponentKey) are never registered
/// as slash commands. Failures are logged, never thrown.
///
/// Lifecycle mirrors CommandTimerService: MainViewModel.StartAsync starts it
/// once a profile loads and stops it when platforms disconnect for a profile
/// switch, so triggers never fire against the wrong profile.
///
/// The engine runtime is resolved lazily from the service provider so a
/// missing/unconstructable WorkflowRuntime registration disables workflow
/// execution with a logged error instead of breaking app startup.
/// </summary>
public class WorkflowTriggerService
{
    // Default prefix set mirrors Core's CommandService ("!", "?", "."); the
    // active set is loaded from the "Commands.Prefixes" setting so both stay
    // in sync when the user changes it in Settings → Commands.
    private char[] _commandPrefixes = { '!', '?', '.' };
    private static readonly char[] Whitespace = { ' ', '\t' };
    // Default tick; the live interval comes from "Automation.TimerIntervalSeconds".
    private TimeSpan _tickInterval = TimeSpan.FromSeconds(60);
    // Settings → Automation master toggles (loaded in ReloadSettingsAsync).
    private bool _workflowsEnabled = true;
    private bool _commandTriggersEnabled = true;
    private bool _eventTriggersEnabled = true;
    private bool _timerTriggersEnabled = true;
    // Duplicate-delivery window for slash invocations (see TryHandleSlashCommand).
    private static readonly TimeSpan SlashDedupWindow = TimeSpan.FromSeconds(5);
    // Cooldown-map pruning: entries older than the window are dropped once the
    // map exceeds the threshold (see EvaluateOptions).
    private const int CooldownPruneThreshold = 512;
    private const double CooldownPruneWindowDays = 7;
    // Custom-id namespace of workflow components ("vyralwf:{workflowId}(:{extra})?").
    private const string ComponentCustomIdPrefix = "vyralwf:";

    private readonly ILogger<WorkflowTriggerService> _logger;
    private readonly IDataService _dataService;
    private readonly IEventBus _eventBus;
    private readonly IServiceProvider _serviceProvider;
    private readonly WorkflowMessageSender _messageSender;
    private readonly ITwitchService _twitchService;
    private readonly IKickService _kickService;
    // Optional: Discord interaction bridge (raises WorkflowSlashInvocation /
    // WorkflowComponentInteraction) plus the bot manager used to enumerate
    // connected bots for slash auto-registration. Null-tolerant — the older
    // construction sites (and tests) keep working without them.
    private readonly WorkflowDiscordBridge? _discordBridge;
    private readonly IDiscordBotManager? _botManager;
    // Optional: live metrics sink for the Settings → Performance tab.
    private readonly VyralBot.Core.Services.Performance.IMetricsRegistry? _metrics;
    // Optional: effective mod-tier source for mod_command gating. Null-tolerant
    // (keeps older construction sites compiling); without it no tier can be
    // resolved, so mod_command workflows are denied rather than run ungated.
    private readonly IModTierResolver? _tierResolver;

    private readonly object _sync = new();
    private readonly List<Guid> _subscriptionIds = new();
    // command name (prefix-stripped, case-insensitive) → enabled command workflows
    private readonly Dictionary<string, List<Workflow>> _commandIndex = new(StringComparer.OrdinalIgnoreCase);
    // normalized event type → enabled event workflows
    private readonly Dictionary<string, List<Workflow>> _eventIndex = new(StringComparer.OrdinalIgnoreCase);
    // normalized slash command name → enabled slash_command workflows
    private readonly Dictionary<string, List<Workflow>> _slashIndex = new(StringComparer.Ordinal);
    // workflow id → enabled workflow (button/select interactions resolve BY ID)
    private readonly Dictionary<string, Workflow> _workflowById = new(StringComparer.Ordinal);
    // component custom id → enabled component workflow (button/select CHILD
    // workflows materialized by the editor resolve by their exact ComponentKey)
    private readonly Dictionary<string, Workflow> _workflowByComponentKey = new(StringComparer.Ordinal);
    // mod verb (case-insensitive) → enabled mod_command workflow (last one wins
    // when two flows claim the same verb — the newest cache entry serves it)
    private readonly Dictionary<string, Workflow> _modCommandIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Workflow> _timerWorkflows = new();
    // In-memory V1 timer bookkeeping: workflow id → last fire (UTC). See class doc.
    private readonly Dictionary<string, DateTime> _lastTimerRun = new(StringComparer.Ordinal);
    // Command-option cooldowns: "workflowId|username" (lowercased) → last run (UTC).
    private readonly Dictionary<string, DateTime> _lastOptionRun = new(StringComparer.Ordinal);
    // Slash dedup guard: "botId|command|username|channel" → first delivery (UTC).
    private readonly ConcurrentDictionary<string, DateTime> _recentSlashInvocations = new(StringComparer.Ordinal);
    // Per-bot AllowedChannels cache (Discord workflow commands; mirrors
    // CommandService's 30s TTL so bot-detail edits apply promptly without a
    // Configs read on every chat message).
    private static readonly TimeSpan AllowedChannelsCacheTtl = TimeSpan.FromSeconds(30);
    private readonly Dictionary<string, (DiscordBotAllowedChannels Allowed, DateTime ExpiresAt)> _allowedChannelsCache = new(StringComparer.Ordinal);
    private readonly object _allowedChannelsCacheLock = new();

    private WorkflowRuntime? _runtime;
    private bool _runtimeResolved;
    private Timer? _tickTimer;
    private int _tickRunning; // 1 while a tick is executing (reentrancy guard)
    private bool _started;
    // Cancels every in-flight workflow run on StopAsync (profile switch / app
    // shutdown): each run's ExecutionContext carries this token, so waits,
    // HTTP requests and response-waiters abort and the runtime records
    // "Cancelled" instead of finishing against the wrong profile's services.
    // Replaced (not disposed) on stop so late contexts never touch a dead CTS.
    private CancellationTokenSource _runCancellation = new();

    /// <summary>True while the service is started (a profile is active).</summary>
    public bool IsRunning => _started;

    public WorkflowTriggerService(
        ILogger<WorkflowTriggerService> logger,
        IDataService dataService,
        IEventBus eventBus,
        IServiceProvider serviceProvider,
        WorkflowMessageSender messageSender,
        ITwitchService twitchService,
        IKickService kickService,
        // Optional (null-tolerant, keeps old construction sites compiling):
        // Discord interaction bridge + bot manager for slash/component triggers.
        WorkflowDiscordBridge? discordBridge = null,
        IDiscordBotManager? botManager = null,
        VyralBot.Core.Services.Performance.IMetricsRegistry? metrics = null,
        IModTierResolver? modTierResolver = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _dataService = dataService ?? throw new ArgumentNullException(nameof(dataService));
        _eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _messageSender = messageSender ?? throw new ArgumentNullException(nameof(messageSender));
        _twitchService = twitchService ?? throw new ArgumentNullException(nameof(twitchService));
        _kickService = kickService ?? throw new ArgumentNullException(nameof(kickService));
        _discordBridge = discordBridge;
        _botManager = botManager;
        _metrics = metrics;
        _tierResolver = modTierResolver;

        // Slash auto-registration for bots that start AFTER the last cache
        // load: the lifecycle events live on the concrete manager (not the
        // interface), so subscribe defensively only when available. Subscribed
        // once for the app lifetime — StartAsync/StopAsync never re-subscribe.
        if (_botManager is DiscordBotManager concreteManager)
        {
            concreteManager.ServiceStarted += OnBotServiceStarted;
        }
    }

    /// <summary>
    /// Loads the workflow cache and activates event/timer triggers. Idempotent —
    /// a second call while running is a no-op. Failures are logged, never thrown:
    /// an unusable engine or data layer leaves the (empty) caches in place and
    /// TryHandleCommand simply matches nothing.
    /// </summary>
    public async Task StartAsync()
    {
        lock (_sync)
        {
            if (_started)
            {
                return;
            }
            _started = true;
        }

        // Resolve the engine runtime and install its outgoing MessageSender.
        // A failure here only disables execution (logged), it never throws.
        _ = ResolveRuntime();

        // Settings → Automation toggles/interval + execution-history retention
        await ReloadSettingsAsync();

        try
        {
            await LoadWorkflowsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WorkflowTriggerService failed to load workflows — triggers stay offline until the next start/reload");
        }

        await SubscribeToEventsAsync();

        // Discord interaction triggers: hook the bridge's slash/component
        // events (no-op when no bridge was injected).
        AttachDiscordBridge();

        _tickTimer = new Timer(_ => TickTimers(), null, _tickInterval, _tickInterval);

        _logger.LogInformation(
            "WorkflowTriggerService started (command names: {Commands}, event types: {EventTypes}, timer workflows: {Timers}, tick: {Seconds}s, enabled: {Enabled})",
            CommandCount, _eventIndex.Count, _timerWorkflows.Count, _tickInterval.TotalSeconds, _workflowsEnabled);
    }

    /// <summary>
    /// Stops timers, cancels every in-flight workflow run (they end recorded as
    /// "Cancelled" rather than finishing against the next profile's services),
    /// unsubscribes every EventBus subscription and clears the cache. Safe to call twice.
    /// </summary>
    public Task StopAsync()
    {
        // Unhook the Discord interaction bridge first so no invocation can
        // start a run while the caches are being torn down.
        DetachDiscordBridge();

        lock (_sync)
        {
            _started = false;

            // Cancel in-flight runs first (cooperative: the runtime observes the
            // token between nodes and the wait/http nodes mid-flight), then arm a
            // fresh source for runs started after this stop (e.g. editor test runs).
            _runCancellation.Cancel();
            _runCancellation = new CancellationTokenSource();

            var timer = _tickTimer;
            _tickTimer = null;
            timer?.Dispose();

            foreach (var subscriptionId in _subscriptionIds)
            {
                try
                {
                    _eventBus.Unsubscribe(subscriptionId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to unsubscribe workflow trigger {SubscriptionId}", subscriptionId);
                }
            }

            _subscriptionIds.Clear();
            _commandIndex.Clear();
            _eventIndex.Clear();
            _slashIndex.Clear();
            _workflowById.Clear();
            _workflowByComponentKey.Clear();
            _modCommandIndex.Clear();
            _timerWorkflows.Clear();
            _lastTimerRun.Clear();
            _lastOptionRun.Clear();
        }

        _recentSlashInvocations.Clear();

        _logger.LogInformation("WorkflowTriggerService stopped");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Rebuilds the workflow cache from the database (for the editor UI after
    /// saving a workflow). Does not touch subscriptions — event dispatch does a
    /// cheap index lookup per event.
    /// </summary>
    public async Task ReloadAsync()
    {
        await LoadWorkflowsAsync();
        _logger.LogInformation("Workflow trigger cache reloaded (command names: {Commands}, event types: {EventTypes}, timer workflows: {Timers})",
            CommandCount, _eventIndex.Count, _timerWorkflows.Count);
    }

    /// <summary>
    /// Re-reads the Settings → Automation values (master toggle, per-trigger-type
    /// toggles, timer interval, execution-history retention). Called on StartAsync
    /// and again whenever those settings change, so toggles apply immediately.
    /// </summary>
    public async Task ReloadSettingsAsync()
    {
        try
        {
            _workflowsEnabled = await GetBoolSettingAsync("Automation.WorkflowsEnabled", true);
            _commandTriggersEnabled = await GetBoolSettingAsync("Automation.CommandTriggersEnabled", true);
            _eventTriggersEnabled = await GetBoolSettingAsync("Automation.EventTriggersEnabled", true);
            _timerTriggersEnabled = await GetBoolSettingAsync("Automation.TimerTriggersEnabled", true);

            // Keep the workflow command prefixes in sync with Core's CommandService
            var prefixes = await _dataService.GetConfigValueAsync("Commands.Prefixes");
            if (!string.IsNullOrWhiteSpace(prefixes))
            {
                var chars = prefixes.Where(c => !char.IsWhiteSpace(c)).Distinct().ToArray();
                if (chars.Length > 0)
                {
                    _commandPrefixes = chars;
                }
            }

            var intervalSeconds = await GetIntSettingAsync("Automation.TimerIntervalSeconds", 60);
            _tickInterval = TimeSpan.FromSeconds(Math.Clamp(intervalSeconds, 30, 600));

            // Apply a changed tick interval to a running scheduler
            if (_tickTimer != null)
            {
                _tickTimer.Change(_tickInterval, _tickInterval);
            }

            // Prune execution history older than the retention window
            var retentionDays = await GetIntSettingAsync("Automation.ExecutionHistoryRetentionDays", 90);
            if (retentionDays > 0)
            {
                try
                {
                    await _dataService.DeleteWorkflowExecutionsAsync(olderThan: DateTime.UtcNow.AddDays(-retentionDays));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to prune workflow execution history older than {Days} days", retentionDays);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error loading automation settings — keeping current values");
        }
    }

    private async Task<bool> GetBoolSettingAsync(string key, bool defaultValue)
    {
        var value = await _dataService.GetConfigValueAsync(key);
        return bool.TryParse(value, out var parsed) ? parsed : defaultValue;
    }

    private async Task<int> GetIntSettingAsync(string key, int defaultValue)
    {
        var value = await _dataService.GetConfigValueAsync(key);
        return int.TryParse(value, out var parsed) ? parsed : defaultValue;
    }

    private int CommandCount
    {
        get { lock (_sync) return _commandIndex.Values.Sum(list => list.Count); }
    }

    // ======================================================================
    // COMMAND TRIGGERS (called from ChatViewModel's generic pipeline)
    // ======================================================================

    /// <summary>
    /// Command-trigger matching for an incoming chat message. Returns true when
    /// a workflow command trigger claimed the message — the caller must NOT run
    /// the regular command pipeline for it. Returns false for empty messages,
    /// non-command messages (must start with '!', '?' or '.') and names with no
    /// ENABLED command workflow, so the existing pipeline is never disturbed.
    /// Execution is fire-and-forget; matching itself never throws.
    /// </summary>
    /// <param name="platform">Origin platform ("Twitch", "Kick", "YouTube", "Discord", ...).</param>
    /// <param name="username">Sender login name.</param>
    /// <param name="message">Raw message text.</param>
    /// <param name="channel">Channel the message was received in.</param>
    /// <param name="discordBotId">Discord bot origin when applicable (routed back on sends).</param>
    /// <param name="reply">
    /// Optional direct-reply callback supplied by the caller; exposed to the
    /// workflow as the execution's Origin so nodes have a guaranteed-origin
    /// reply path in addition to the runtime's MessageSender. Also receives
    /// cooldown-blocked notices.
    /// </param>
    /// <param name="userRoles">
    /// Optional comma-separated role names of the sender ("moderator,broadcaster",
    /// Discord author role names, Twitch/Kick badge-derived roles), encoded
    /// with <see cref="UserRolesCodec"/> so names containing commas
    /// round-trip. Seeds the
    /// context's "userRoles"/"isModerator" variables for the permission option.
    /// NULL = roles not seeded by this caller (unseeded); an EMPTY string =
    /// "seeded, holds no roles" — the distinction BuildContext records as
    /// "userRolesSeeded" (issue #87). Permission options fail closed on
    /// user-invoked Discord triggers unless the required standing is seeded;
    /// unseeded non-Discord callers keep the legacy fail-open.
    /// </param>
    /// <param name="userId">Optional platform user id of the sender; seeds the "userId" variable.</param>
    /// <param name="isBot">
    /// Whether the sender is a known bot account; seeds the "isBot" variable.
    /// Callers already filter their own echoes upstream, so false is the safe default.
    /// </param>
    /// <param name="discordChannelId">
    /// Discord snowflake id of the channel the message arrived in (Discord
    /// text path only). Feeds the per-bot AllowedChannels gate for
    /// non-moderators, mirroring CommandService's DiscordChannelId check;
    /// null while a bot has channels picked does not pass the gate.
    /// </param>
    public bool TryHandleCommand(
        string platform,
        string username,
        string message,
        string channel,
        string? discordBotId,
        Func<string, Task>? reply = null,
        string? userRoles = null,
        string? userId = null,
        bool isBot = false,
        string? discordChannelId = null)
    {
        try
        {
            if (!_started || string.IsNullOrWhiteSpace(message) || !_workflowsEnabled || !_commandTriggersEnabled)
            {
                return false;
            }

            var trimmed = message.TrimStart();
            if (trimmed.Length < 2)
            {
                return false; // need a prefix + at least one command character
            }

            var prefix = trimmed[0];
            if (Array.IndexOf(_commandPrefixes, prefix) < 0)
            {
                return false; // not a command message — leave the pipeline alone
            }

            var separatorIndex = trimmed.IndexOfAny(Whitespace);
            var token = separatorIndex < 0 ? trimmed : trimmed.Substring(0, separatorIndex); // e.g. "!hello"
            var name = token.TrimStart(_commandPrefixes); // "hello"
            if (name.Length == 0)
            {
                return false;
            }

            List<Workflow> matches;
            lock (_sync)
            {
                if (!_commandIndex.TryGetValue(name, out var candidates))
                {
                    return false; // no workflow registered this command name
                }

                matches = candidates
                    .Where(w => w.Trigger != null
                        && PlatformMatches(w.Trigger.Platform, platform)
                        && CommandPlatformListed(w.Trigger.Platforms, platform)
                        && PrefixMatches(w.Trigger.CommandPrefix, prefix))
                    .ToList();
            }

            if (matches.Count == 0)
            {
                return false;
            }

            var args = separatorIndex < 0 ? string.Empty : trimmed.Substring(separatorIndex).Trim();
            var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["args"] = args,
                ["command"] = name
            };

            foreach (var workflow in matches)
            {
                // Per-workflow gating + execution runs fire-and-forget: the
                // per-bot AllowedChannels check reads the Configs table
                // (async, cached), which this synchronous hook cannot await.
                // The message is still claimed synchronously (return true
                // below) exactly as for the other silent option blocks; only
                // the execution itself defers by that one cached read.
                _ = ExecuteTextCommandWorkflowAsync(
                    workflow, platform, username, message, channel,
                    discordBotId, discordChannelId, reply, variables,
                    userRoles, userId, isBot);
            }

            _logger.LogInformation("Workflow command trigger {Token} matched {Count} workflow(s) on {Platform}",
                token, matches.Count, platform);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Workflow command trigger matching failed for message: {Message}", message);
            return false; // never break the existing command pipeline
        }
    }

    /// <summary>
    /// Gating + execution for one matched text-command workflow (fire-and-
    /// forget from <see cref="TryHandleCommand"/>; never throws). Order
    /// mirrors CommandService: per-bot AllowedChannels (Discord, non-mods)
    /// first, then the authored command options, then the permission option
    /// post-context, with the cooldown stamped only after permission passes.
    /// </summary>
    private async Task ExecuteTextCommandWorkflowAsync(
        Workflow workflow,
        string platform,
        string username,
        string message,
        string channel,
        string? discordBotId,
        string? discordChannelId,
        Func<string, Task>? reply,
        Dictionary<string, string> variables,
        string? userRoles,
        string? userId,
        bool isBot)
    {
        try
        {
            var isDirectMessage = IsDirectMessageChannel(channel);

            if (!await IsDiscordBotChannelAllowedAsync(
                    platform, discordBotId, discordChannelId,
                    RolesIndicateModerator(userRoles)).ConfigureAwait(false))
            {
                _logger.LogDebug(
                    "Workflow '{Name}' ({WorkflowId}) skipped: channel {ChannelId} is not in bot {BotId}'s allowed-channel list (user {Username})",
                    workflow.Name, workflow.Id, discordChannelId ?? "(unknown)", discordBotId, username);
                return; // silent, like CommandService's allowed-channel skip
            }

            // Command-level options (cooldowns / channel restrictions /
            // DM-guild scoping) gate BEFORE the run. A blocked cooldown
            // answers through the origin reply; every other block is silent.
            var (allowed, blockReply) = EvaluateOptions(workflow, username, channel, isDirectMessage);
            if (!allowed)
            {
                await SendOptionReplyAsync(reply, blockReply, workflow).ConfigureAwait(false);
                return;
            }

            var context = BuildContext(
                workflow, platform, channel, username, message, discordBotId, reply, variables,
                userRoles, userId, isBot);

            // Permission option ("Moderator" / role names) is enforced
            // post-context against the seeded identity variables.
            if (!TryAllowPermission(workflow, context))
            {
                return;
            }

            // Cooldown is stamped only now — after permission passed, so a
            // denied user never burns it (see TryStampOptionCooldown).
            var (stamped, cooldownReply) = TryStampOptionCooldown(workflow, username);
            if (!stamped)
            {
                await SendOptionReplyAsync(reply, cooldownReply, workflow).ConfigureAwait(false);
                return;
            }

            ExecuteInBackground(workflow, context);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Workflow text-command execution failed for '{Name}' ({WorkflowId})",
                workflow?.Name, workflow?.Id);
        }
    }

    // ======================================================================
    // MODERATOR COMMAND TRIGGERS ("!mod <verb>" workflows, reached through
    // ModCommandEngine's unknown-verb fallback: Core.Services.Moderation
    // .IModWorkflowInvoker → ModWorkflowInvoker → this service)
    // ======================================================================

    /// <summary>
    /// Runs a moderator-command workflow for the given verb. Returns the reply
    /// string to post (null when no workflow matches the verb — the caller then
    /// falls through to its own "unknown action" handling).
    ///
    /// Gating: the caller's effective tier (<see cref="IModTierResolver"/>,
    /// Discord snowflake id keyed) must rank at or above the workflow's
    /// normalized Trigger.MinimumTier (unknown authored values normalize to
    /// "Mod", the model default); an unresolvable tier denies. Execution is
    /// AWAITED (unlike the fire-and-forget command triggers) so the Core
    /// engine can audit the returned confirmation as one action; the
    /// workflow's own send_message nodes deliver the real content.
    /// </summary>
    /// <param name="botId">Id of the bot instance that received the command (routed back on sends).</param>
    /// <param name="guildId">Discord guild snowflake id, when known.</param>
    /// <param name="channel">Channel the command was posted in (the mod channel).</param>
    /// <param name="username">Display name of the calling moderator.</param>
    /// <param name="userId">Discord snowflake id of the calling moderator (tier lookup key).</param>
    /// <param name="verb">The "!mod" verb; matched case-insensitively.</param>
    /// <param name="args">Everything after the verb (seeded as the "args" variable).</param>
    /// <param name="ct">Reserved for the runtime (WorkflowRuntime.ExecuteAsync takes none yet).</param>
    public async Task<string?> TryHandleModCommandAsync(
        string botId, string? guildId, string channel, string username,
        string userId, string verb, string args, CancellationToken ct = default)
    {
        try
        {
            var normalizedVerb = (verb ?? string.Empty).Trim().ToLowerInvariant();
            if (!_started || !_workflowsEnabled || normalizedVerb.Length == 0)
            {
                return null;
            }

            Workflow? workflow;
            lock (_sync)
            {
                _modCommandIndex.TryGetValue(normalizedVerb, out workflow);
            }

            // No workflow (or one whose platform filter excludes the only
            // "!mod" origin) → the engine keeps its unknown-action reply.
            if (workflow == null || !PlatformMatches(workflow.Trigger?.Platform, "Discord"))
            {
                return null;
            }

            var requiredTier = ModTiers.NormalizeTier(workflow.Trigger?.MinimumTier) ?? "Mod";
            var tier = _tierResolver == null
                ? null
                : await _tierResolver.ResolveTierAsync(botId, guildId, userId, username).ConfigureAwait(false);
            if (tier == null || ModTiers.Rank(tier) < ModTiers.Rank(requiredTier))
            {
                _logger.LogInformation(
                    "Mod-command workflow '{Name}' (verb '{Verb}') denied for {Username}: {Required} tier required (caller: {Caller})",
                    workflow.Name, normalizedVerb, username, requiredTier, tier ?? "(none)");
                return $"⛔ {username}, '{normalizedVerb}' requires {requiredTier} tier or higher.";
            }

            const string platform = "Discord";
            var message = ("!mod " + normalizedVerb + " " + (args ?? string.Empty)).Trim();
            var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["verb"] = normalizedVerb,
                ["args"] = args ?? string.Empty,
                ["tier"] = tier
            };
            var context = BuildContext(
                workflow, platform, channel, username, message, botId, null, variables,
                userRoles: null, userId: userId, isBot: false);

            var runtime = ResolveRuntime();
            if (runtime == null)
            {
                _logger.LogWarning("Workflow '{Name}' ({WorkflowId}) skipped: WorkflowRuntime is not available",
                    workflow.Name, workflow.Id);
                return null;
            }

            try
            {
                var result = await runtime.ExecuteAsync(workflow, context).ConfigureAwait(false);
                _metrics?.Increment("Workflows", "runs");
                if (result is { IsCompleted: false })
                {
                    _metrics?.Increment("Workflows", "failed");
                    _logger.LogWarning("Workflow '{Name}' ({WorkflowId}) execution {ExecutionId} {Status}: {Error}",
                        workflow.Name, workflow.Id, context.ExecutionId, result.Status, result.Error ?? "(no details)");
                }
                else
                {
                    _logger.LogInformation("Mod-command workflow '{Name}' (verb '{Verb}') triggered by {Username} completed in {DurationMs}ms",
                        workflow.Name, normalizedVerb, username, result.DurationMs);
                }
            }
            catch (Exception ex)
            {
                _metrics?.Increment("Workflows", "runs");
                _metrics?.Increment("Workflows", "failed");
                _logger.LogError(ex, "Mod-command workflow '{Name}' (verb '{Verb}') execution failed for {Username}",
                    workflow.Name, normalizedVerb, username);
            }

            return $"✨ '{normalizedVerb}' triggered by {username}.";
        }
        catch (Exception ex)
        {
            // Never break the engine's own fallback handling with a workflow bug.
            _logger.LogError(ex, "Mod-command workflow handling failed for verb '{Verb}' from {Username}", verb, username);
            return null;
        }
    }

    // ======================================================================
    // DISCORD SLASH COMMAND + COMPONENT TRIGGERS (via WorkflowDiscordBridge)
    // ======================================================================

    /// <summary>
    /// Subscribes the bridge's interaction events. No-op when no bridge was
    /// injected. Called from <see cref="StartAsync"/>; undone in <see cref="StopAsync"/>.
    /// </summary>
    private void AttachDiscordBridge()
    {
        if (_discordBridge == null)
        {
            return;
        }

        _discordBridge.SlashInvocationReceived += OnBridgeSlashInvocation;
        _discordBridge.ComponentInteractionReceived += OnBridgeComponentInteraction;
    }

    /// <summary>Unsubscribes the bridge's interaction events (no-op without a bridge).</summary>
    private void DetachDiscordBridge()
    {
        if (_discordBridge == null)
        {
            return;
        }

        _discordBridge.SlashInvocationReceived -= OnBridgeSlashInvocation;
        _discordBridge.ComponentInteractionReceived -= OnBridgeComponentInteraction;
    }

    private void OnBridgeSlashInvocation(object? sender, WorkflowSlashInvocation invocation)
    {
        try
        {
            TryHandleSlashCommand(invocation);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Workflow slash invocation handling failed for '/{Command}'", invocation?.CommandName);
        }
    }

    private void OnBridgeComponentInteraction(object? sender, WorkflowComponentInteraction interaction)
    {
        try
        {
            TryHandleComponent(interaction);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Workflow component interaction handling failed for '{CustomId}'", interaction?.CustomId);
        }
    }

    /// <summary>
    /// Slash-command trigger matching for a Discord interaction routed through
    /// the bridge. Returns true when the invocation was CLAIMED — either a
    /// workflow ran (fire-and-forget) or the dedup guard recognized a duplicate
    /// delivery within the last few seconds. Returns false when the command
    /// name matches no ENABLED slash workflow, so foreign commands never
    /// swallow unrelated handling. Matching itself never throws.
    /// </summary>
    /// <remarks>
    /// DEDUP GUARD: the same user action can in principle surface through more
    /// than one path (the native interaction event and any legacy synthetic
    /// "/" delivery). First delivery within a 5-second window per
    /// bot|command|user|channel executes; later duplicates are consumed as
    /// claimed without re-running.
    /// </remarks>
    public bool TryHandleSlashCommand(WorkflowSlashInvocation? invocation)
    {
        if (invocation == null || !_started || !_workflowsEnabled)
        {
            return false;
        }

        // Same normalization the DiscordService registration uses, so the
        // authored CommandName and the invoked name always meet in the middle.
        var name = NormalizeSlashCommandName(invocation.CommandName);
        if (name.Length == 0)
        {
            return false;
        }

        var now = DateTime.UtcNow;
        var dedupKey = $"{invocation.BotId}|{name}|{invocation.Username}|{invocation.ChannelName}".ToLowerInvariant();
        if (IsDuplicateSlashInvocation(dedupKey, now))
        {
            _logger.LogDebug("Duplicate workflow slash invocation '/{Command}' from {Username} suppressed (dedup window)",
                name, invocation.Username);
            return true; // consumed — do not re-run
        }

        List<Workflow> matches;
        lock (_sync)
        {
            if (!_slashIndex.TryGetValue(name, out var candidates))
            {
                return false; // not one of ours — leave any other handling alone
            }

            matches = candidates
                .Where(w => w.Trigger != null && PlatformMatches(w.Trigger.Platform, "Discord"))
                .ToList();
        }

        if (matches.Count == 0)
        {
            return false;
        }

        foreach (var workflow in matches)
        {
            _ = ExecuteSlashWorkflowAsync(workflow, invocation, name);
        }

        _logger.LogInformation("Workflow slash command '/{Name}' matched {Count} workflow(s) (bot {BotId}, user {Username})",
            name, matches.Count, invocation.BotId, invocation.Username);
        return true;
    }

    /// <summary>
    /// Component (button/select-menu) trigger matching for a Discord
    /// interaction. COMPONENT CHILD WORKFLOWS (button/menu sub-flows the editor
    /// materializes as real workflow rows) resolve by EXACT ComponentKey ==
    /// custom id; everything else keeps the "vyralwf:{workflowId}(:{extra})?"
    /// id-based path. Foreign, unknown or non-component workflows are silently
    /// ignored (debug log) and false is returned. Returns true when a workflow
    /// execution was started.
    /// </summary>
    public bool TryHandleComponent(WorkflowComponentInteraction? interaction)
    {
        if (interaction == null || !_started || !_workflowsEnabled)
        {
            return false;
        }

        var customId = interaction.CustomId ?? string.Empty;
        if (!customId.StartsWith(ComponentCustomIdPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false; // not a workflow component
        }

        var payload = customId.Substring(ComponentCustomIdPrefix.Length);
        var separatorIndex = payload.IndexOf(':');
        var workflowId = (separatorIndex < 0 ? payload : payload.Substring(0, separatorIndex)).Trim();
        var extra = separatorIndex < 0 ? string.Empty : payload.Substring(separatorIndex + 1);
        if (workflowId.Length == 0)
        {
            _logger.LogDebug("Workflow component ignored: no workflow id in custom id '{CustomId}'", customId);
            return false;
        }

        Workflow? workflow;
        lock (_sync)
        {
            // 1) Component child workflows: ComponentKey equals the full custom
            //    id ("vyralwf:{parentId}:{nodeId}:btn{i}" / "...:menu").
            // 2) Otherwise the classic by-id path (parent workflows).
            if (!_workflowByComponentKey.TryGetValue(customId, out workflow))
            {
                _workflowById.TryGetValue(workflowId, out workflow);
            }
        }

        if (workflow == null || !workflow.Enabled)
        {
            _logger.LogDebug("Workflow component ignored: no enabled workflow for id {WorkflowId} ('{CustomId}')",
                workflowId, customId);
            return false;
        }

        var triggerType = (workflow.Trigger?.Type ?? string.Empty).Trim().ToLowerInvariant();
        if (triggerType != WorkflowTriggerTypes.ButtonClick && triggerType != WorkflowTriggerTypes.SelectMenu)
        {
            _logger.LogDebug("Workflow component ignored: workflow {WorkflowId} trigger type '{Type}' is not a component trigger",
                workflowId, triggerType);
            return false;
        }

        _ = ExecuteComponentWorkflowAsync(workflow, interaction, extra);
        return true;
    }

    /// <summary>
    /// Options enforcement + execution for one matched slash workflow
    /// (fire-and-forget; never throws). Options gate BEFORE the run, the
    /// permission option gates post-context, then the workflow runs with
    /// Platform="Discord" and per-origin bot routing.
    /// </summary>
    private async Task ExecuteSlashWorkflowAsync(Workflow workflow, WorkflowSlashInvocation invocation, string name)
    {
        try
        {
            var args = invocation.Arguments ?? string.Empty;
            var message = $"/{name} {args}".Trim();
            var channel = invocation.ChannelName ?? string.Empty;
            var username = invocation.Username ?? string.Empty;
            var isDirectMessage = IsDirectMessageChannel(channel);

            var (allowed, blockReply) = EvaluateOptions(workflow, username, channel, isDirectMessage);
            if (!allowed)
            {
                await SendOptionReplyAsync(invocation.Reply, blockReply, workflow).ConfigureAwait(false);
                return;
            }

            // Per-bot AllowedChannels (Discord, non-mods) — same gate
            // CommandService applies to built-in text commands.
            if (!await IsDiscordBotChannelAllowedAsync(
                    "Discord", invocation.BotId, invocation.ChannelId,
                    RolesIndicateModerator(invocation.RoleNames)).ConfigureAwait(false))
            {
                await SendOptionReplyAsync(invocation.Reply, $"⛔ You are not allowed to use /{name}.", workflow).ConfigureAwait(false);
                return;
            }

            var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["args"] = args,
                ["command"] = name
            };

            // Typed slash options: one variable per Discord option (plus the
            // mirrored authored parameter names) IN ADDITION to args/command.
            if (invocation.OptionValues != null)
            {
                foreach (var kvp in invocation.OptionValues)
                {
                    variables[kvp.Key] = kvp.Value ?? string.Empty;
                }
            }

            var context = BuildContext(
                workflow, "Discord", channel, username, message, invocation.BotId, invocation, variables,
                userRoles: JoinRoleNames(invocation.RoleNames), userId: invocation.UserId);
            if (!string.IsNullOrEmpty(invocation.GuildName))
            {
                context.GuildName = invocation.GuildName;
            }

            if (!TryAllowPermission(workflow, context))
            {
                // Close the deferred interaction with a generic denial notice —
                // the specifics stay in the logs (they can leak moderation
                // config) but the user must not hang in the "thinking" state.
                await SendOptionReplyAsync(invocation.Reply, $"⛔ You are not allowed to use /{name}.", workflow).ConfigureAwait(false);
                return;
            }

            // Cooldown is stamped only now — after permission passed, so a
            // denied user never burns it (see TryStampOptionCooldown).
            var (stamped, cooldownReply) = TryStampOptionCooldown(workflow, username);
            if (!stamped)
            {
                await SendOptionReplyAsync(invocation.Reply, cooldownReply, workflow).ConfigureAwait(false);
                return;
            }

            ExecuteInBackground(workflow, context, result =>
                SendInteractionCompletionFollowupAsync(invocation.Reply, $"/{name}", result));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Workflow slash execution failed for '/{Name}' (workflow '{WorkflowId}')", name, workflow?.Id);
        }
    }

    /// <summary>
    /// Options enforcement + execution for one matched component interaction
    /// (fire-and-forget; never throws). Seeds {customId}, {buttonId} (the
    /// optional extra segment) and {values} (comma-joined select values).
    /// </summary>
    private async Task ExecuteComponentWorkflowAsync(Workflow workflow, WorkflowComponentInteraction interaction, string extra)
    {
        try
        {
            var customId = interaction.CustomId ?? string.Empty;
            var channel = interaction.ChannelName ?? string.Empty;
            var username = interaction.Username ?? string.Empty;
            var isDirectMessage = IsDirectMessageChannel(channel);

            var (allowed, blockReply) = EvaluateOptions(workflow, username, channel, isDirectMessage);
            if (!allowed)
            {
                await SendOptionReplyAsync(interaction.Reply, blockReply, workflow).ConfigureAwait(false);
                return;
            }

            // Per-bot AllowedChannels (Discord, non-mods), as on the other paths.
            if (!await IsDiscordBotChannelAllowedAsync(
                    "Discord", interaction.BotId, interaction.ChannelId,
                    RolesIndicateModerator(interaction.RoleNames)).ConfigureAwait(false))
            {
                await SendOptionReplyAsync(interaction.Reply, "⛔ You are not allowed to use this.", workflow).ConfigureAwait(false);
                return;
            }

            var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["customId"] = customId,
                ["buttonId"] = extra ?? string.Empty,
                ["values"] = string.Join(",", interaction.Values ?? Array.Empty<string>())
            };

            var context = BuildContext(
                workflow, "Discord", channel, username, customId, interaction.BotId, interaction, variables,
                userRoles: JoinRoleNames(interaction.RoleNames), userId: interaction.UserId);
            if (!string.IsNullOrEmpty(interaction.GuildName))
            {
                context.GuildName = interaction.GuildName;
            }

            if (!TryAllowPermission(workflow, context))
            {
                await SendOptionReplyAsync(interaction.Reply, "⛔ You are not allowed to use this.", workflow).ConfigureAwait(false);
                return;
            }

            // Cooldown is stamped only now — after permission passed, so a
            // denied user never burns it (see TryStampOptionCooldown).
            var (stamped, cooldownReply) = TryStampOptionCooldown(workflow, username);
            if (!stamped)
            {
                await SendOptionReplyAsync(interaction.Reply, cooldownReply, workflow).ConfigureAwait(false);
                return;
            }

            ExecuteInBackground(workflow, context, result =>
                SendInteractionCompletionFollowupAsync(interaction.Reply, workflow.Name, result));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Workflow component execution failed for '{CustomId}' (workflow '{WorkflowId}')",
                interaction?.CustomId, workflow?.Id);
        }
    }

    /// <summary>
    /// True when this exact invocation was already delivered within the dedup
    /// window; otherwise records it as the first delivery. Bounded: expired
    /// entries are pruned on each check.
    /// </summary>
    private bool IsDuplicateSlashInvocation(string dedupKey, DateTime now)
    {
        foreach (var kvp in _recentSlashInvocations)
        {
            if (now - kvp.Value >= SlashDedupWindow)
            {
                _recentSlashInvocations.TryRemove(kvp.Key, out _);
            }
        }

        if (_recentSlashInvocations.TryGetValue(dedupKey, out var firstSeen)
            && now - firstSeen < SlashDedupWindow)
        {
            return true;
        }

        _recentSlashInvocations[dedupKey] = now;
        return false;
    }

    // ======================================================================
    // COMMAND OPTIONS (cooldowns / permissions / channel + DM scoping)
    // ======================================================================

    /// <summary>
    /// Pre-context enforcement of <see cref="WorkflowOption"/> constraints.
    /// Cooldowns are only CHECKED here (stamping is deferred to
    /// <see cref="TryStampOptionCooldown"/>, which runs after the permission
    /// checks pass — a denied user must not burn the cooldown) and apply ONLY
    /// to user-invoked triggers (command / slash / button / select — never
    /// timer/event/manual); a blocked cooldown yields a reply message
    /// ("{name} is on cooldown ({n}s)") sent through the origin when a reply
    /// path exists, while every other block is silent. The permission option
    /// is deliberately NOT checked here — it needs the seeded identity
    /// variables, so <see cref="TryAllowPermission"/> enforces it after the
    /// context is built. Never throws.
    /// </summary>
    private (bool Allowed, string? BlockReply) EvaluateOptions(
        Workflow workflow,
        string username,
        string channel,
        bool isDirectMessage)
    {
        try
        {
            var options = workflow.Options;
            if (options == null || options.Count == 0)
            {
                return (true, null);
            }

            var triggerType = (workflow.Trigger?.Type ?? string.Empty).Trim().ToLowerInvariant();
            var isUserInvoked = triggerType == WorkflowTriggerTypes.Command
                || triggerType == WorkflowTriggerTypes.SlashCommand
                || triggerType == WorkflowTriggerTypes.ButtonClick
                || triggerType == WorkflowTriggerTypes.SelectMenu;

            foreach (var option in options)
            {
                if (option == null)
                {
                    continue;
                }

                var type = (option.Type ?? string.Empty).Trim();
                var value = (option.Value ?? string.Empty).Trim();
                if (type.Length == 0)
                {
                    continue;
                }

                if (string.Equals(type, WorkflowOptionTypes.Cooldown, StringComparison.OrdinalIgnoreCase))
                {
                    if (!isUserInvoked)
                    {
                        continue; // timer/event/manual runs never cool down
                    }

                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
                        || seconds <= 0)
                    {
                        continue; // unparseable value — never block on authoring mistakes
                    }

                    var key = $"{workflow.Id}|{username}".ToLowerInvariant();
                    lock (_sync)
                    {
                        if (_lastOptionRun.TryGetValue(key, out var lastRun)
                            && DateTime.UtcNow - lastRun < TimeSpan.FromSeconds(seconds))
                        {
                            _logger.LogDebug("Workflow '{Name}' ({WorkflowId}) blocked for {Username}: cooldown ({Seconds}s)",
                                workflow.Name, workflow.Id, username, seconds);
                            return (false, $"{workflow.Name} is on cooldown ({seconds}s)");
                        }
                    }

                    // STAMPING IS DELIBERATELY DEFERRED to TryStampOptionCooldown:
                    // it runs only after the permission checks pass, so a
                    // permission-denied user never burns the cooldown.
                }
                else if (string.Equals(type, WorkflowOptionTypes.ChannelRestriction, StringComparison.OrdinalIgnoreCase))
                {
                    if (value.Length == 0)
                    {
                        continue; // empty value = allow all channels
                    }

                    var allowedChannels = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    var channelAllowed = allowedChannels.Any(entry => ChannelMatchesRestriction(entry, channel));
                    if (!channelAllowed)
                    {
                        _logger.LogDebug("Workflow '{Name}' ({WorkflowId}) blocked: channel '{Channel}' is not in [{Channels}]",
                            workflow.Name, workflow.Id, channel, value);
                        return (false, null); // silent — the channel simply is not served
                    }
                }
                else if (string.Equals(type, WorkflowOptionTypes.DmOnly, StringComparison.OrdinalIgnoreCase))
                {
                    // LIMITATION (V1): DM-ness is derived from the Discord
                    // "DirectMessage" channel convention; a default of false
                    // is treated as guild context, so dm_only workflows never
                    // fire from non-Discord origins.
                    if (IsTruthyOptionValue(value) && !isDirectMessage)
                    {
                        _logger.LogDebug("Workflow '{Name}' ({WorkflowId}) blocked: usable in DMs only", workflow.Name, workflow.Id);
                        return (false, null);
                    }
                }
                else if (string.Equals(type, WorkflowOptionTypes.GuildOnly, StringComparison.OrdinalIgnoreCase))
                {
                    if (IsTruthyOptionValue(value) && isDirectMessage)
                    {
                        _logger.LogDebug("Workflow '{Name}' ({WorkflowId}) blocked: usable in guilds only", workflow.Name, workflow.Id);
                        return (false, null);
                    }
                }

                // "permission" → post-context (TryAllowPermission);
                // "nsfw" → informational in V1 (no enforcement).
            }

            return (true, null);
        }
        catch (Exception ex)
        {
            // Never let an option-authoring mistake break a trigger.
            _logger.LogWarning(ex, "Workflow option evaluation failed for '{Name}' ({WorkflowId}) — allowing",
                workflow.Name, workflow.Id);
            return (true, null);
        }
    }

    /// <summary>
    /// Stamps the per-user cooldown AFTER every other gate passed —
    /// <see cref="TryAllowPermission"/> enforces permissions post-context, so
    /// <see cref="EvaluateOptions"/> deliberately only CHECKS the cooldown and
    /// this method runs once the permission checks succeed: a denied user
    /// never burns the cooldown or sees cooldown notices. Atomic
    /// check-and-stamp under the lock (two rapid messages from the same user
    /// cannot both run; the late loser gets the cooldown notice). Returns
    /// (true, null) when the run may proceed — including when the workflow has
    /// no parseable cooldown option (nothing to stamp). Never throws.
    /// </summary>
    private (bool Allowed, string? BlockReply) TryStampOptionCooldown(Workflow workflow, string username)
    {
        try
        {
            var seconds = GetCooldownSeconds(workflow);
            if (seconds <= 0)
            {
                return (true, null); // no cooldown option authored — nothing to stamp
            }

            var key = $"{workflow.Id}|{username}".ToLowerInvariant();
            var now = DateTime.UtcNow;
            lock (_sync)
            {
                // Bound the bookkeeping: one entry per workflow|user would
                // otherwise grow forever on busy channels. Entries older
                // than the prune window are dropped once the map grows
                // past the threshold (any authorable cooldown in seconds
                // is far shorter than the window).
                if (_lastOptionRun.Count > CooldownPruneThreshold)
                {
                    var pruneBefore = now.AddDays(-CooldownPruneWindowDays);
                    foreach (var stale in _lastOptionRun
                                 .Where(kvp => kvp.Value < pruneBefore)
                                 .Select(kvp => kvp.Key)
                                 .ToList())
                    {
                        _lastOptionRun.Remove(stale);
                    }
                }

                if (_lastOptionRun.TryGetValue(key, out var lastRun)
                    && now - lastRun < TimeSpan.FromSeconds(seconds))
                {
                    _logger.LogDebug("Workflow '{Name}' ({WorkflowId}) blocked for {Username}: cooldown ({Seconds}s)",
                        workflow.Name, workflow.Id, username, seconds);
                    return (false, $"{workflow.Name} is on cooldown ({seconds}s)");
                }

                _lastOptionRun[key] = now;
            }

            return (true, null);
        }
        catch (Exception ex)
        {
            // Never let an option-authoring mistake break a trigger.
            _logger.LogWarning(ex, "Workflow cooldown stamp failed for '{Name}' ({WorkflowId}) — allowing",
                workflow.Name, workflow.Id);
            return (true, null);
        }
    }

    /// <summary>
    /// The workflow's cooldown option in seconds; 0 when absent, unparseable
    /// or the trigger is not user-invoked (timer/event/manual never cool down).
    /// </summary>
    private static int GetCooldownSeconds(Workflow workflow)
    {
        var options = workflow.Options;
        if (options == null)
        {
            return 0;
        }

        var triggerType = (workflow.Trigger?.Type ?? string.Empty).Trim().ToLowerInvariant();
        var isUserInvoked = triggerType == WorkflowTriggerTypes.Command
            || triggerType == WorkflowTriggerTypes.SlashCommand
            || triggerType == WorkflowTriggerTypes.ButtonClick
            || triggerType == WorkflowTriggerTypes.SelectMenu;
        if (!isUserInvoked)
        {
            return 0;
        }

        foreach (var option in options)
        {
            if (option == null)
            {
                continue;
            }

            if (!string.Equals((option.Type ?? string.Empty).Trim(), WorkflowOptionTypes.Cooldown, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = (option.Value ?? string.Empty).Trim();
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
            {
                return seconds;
            }
        }

        return 0;
    }

    // ======================================================================
    // PER-BOT ALLOWED CHANNELS + SEEDED-ROLE HELPERS (issue #87)
    // ======================================================================

    /// <summary>
    /// Per-bot AllowedChannels gate for Discord workflow commands (text,
    /// slash, component), mirroring CommandService: with channels picked for
    /// the origin bot ("DiscordBot.{botId}.AllowedChannels"), only those
    /// channel ids pass — except moderators/broadcasters, who are never
    /// restricted. An empty/unrestricted list allows every channel (legacy
    /// behavior); a null/unknown channel id does NOT pass a restricted list.
    /// Non-Discord origins and bot-less legacy callers are ungated. A Configs
    /// read failure fails CLOSED for Discord bot-scoped calls (the early
    /// returns above never throw, so reaching the catch implies a Discord
    /// bot-scoped non-mod check).
    /// </summary>
    private async Task<bool> IsDiscordBotChannelAllowedAsync(
        string? platform, string? botId, string? channelId, bool isModeratorOrBroadcaster)
    {
        try
        {
            if (!string.Equals(platform, "Discord", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrEmpty(botId)
                || isModeratorOrBroadcaster)
            {
                return true;
            }

            DiscordBotAllowedChannels? allowed;
            lock (_allowedChannelsCacheLock)
            {
                allowed = _allowedChannelsCache.TryGetValue(botId, out var entry) && entry.ExpiresAt > DateTime.UtcNow
                    ? entry.Allowed
                    : null;
            }

            if (allowed == null)
            {
                var json = await _dataService
                    .GetConfigValueAsync(DiscordBotAllowedChannels.ConfigKey(botId))
                    .ConfigureAwait(false);
                allowed = DiscordBotAllowedChannels.FromJson(json);

                lock (_allowedChannelsCacheLock)
                {
                    _allowedChannelsCache[botId] = (allowed, DateTime.UtcNow.Add(AllowedChannelsCacheTtl));
                }
            }

            return allowed.Allows(channelId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Workflow AllowedChannels check failed for bot {BotId} — denying (fail-closed)", botId);
            return false;
        }
    }

    /// <summary>True when a seeded role list (array form) names moderator/broadcaster — the AllowedChannels bypass + moderator derivation.</summary>
    private static bool RolesIndicateModerator(IEnumerable<string>? roleNames)
        => roleNames != null && roleNames.Any(role =>
            string.Equals(role?.Trim(), "moderator", StringComparison.OrdinalIgnoreCase)
            || string.Equals(role?.Trim(), "broadcaster", StringComparison.OrdinalIgnoreCase));

    /// <summary>True when a seeded role list (comma-separated form) names moderator/broadcaster.</summary>
    private static bool RolesIndicateModerator(string? userRoles)
        => UserRolesCodec.ContainsRole(userRoles, "moderator")
            || UserRolesCodec.ContainsRole(userRoles, "broadcaster");

    /// <summary>
    /// Joins a seeded role-name array into the comma-separated {userRoles}
    /// form via the delimiter-safe <see cref="UserRolesCodec"/> (issue #127:
    /// role names containing commas/backslashes round-trip exactly).
    /// NULL (unseeded legacy invocation) stays NULL; a seeded empty
    /// array joins to "" — seeded-with-no-roles, distinct from unseeded.
    /// </summary>
    private static string? JoinRoleNames(IEnumerable<string>? roleNames)
        => roleNames == null
            ? null
            : UserRolesCodec.Encode(roleNames);

    /// <summary>True for a user-invoked trigger (command/slash/button/select) actually invoked on Discord.</summary>
    private static bool IsDiscordUserInvokedTrigger(Workflow workflow, ExecutionContext context)
    {
        if (!string.Equals(context.Platform, "Discord", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var triggerType = (workflow.Trigger?.Type ?? string.Empty).Trim().ToLowerInvariant();
        return triggerType == WorkflowTriggerTypes.Command
            || triggerType == WorkflowTriggerTypes.SlashCommand
            || triggerType == WorkflowTriggerTypes.ButtonClick
            || triggerType == WorkflowTriggerTypes.SelectMenu;
    }

    /// <summary>
    /// Post-context enforcement of the permission option. Value "Everyone"
    /// (or unset) allows; "Moderator" requires the seeded "userRoles" to name
    /// moderator/broadcaster (an "isModerator" variable is consulted only on
    /// the legacy unseeded non-Discord path — never before the seeded /
    /// fail-closed evaluation, so supplied variables cannot bypass it,
    /// issue #146); any other value is treated as a role name checked
    /// against "userRoles".
    ///
    /// Seeded vs unseeded (issue #87): BuildContext records "userRolesSeeded".
    /// A SEEDED context (including seeded-empty) is authoritative — the
    /// required standing is denied unless positively present. An UNSEEDED
    /// context on a user-invoked Discord trigger FAILS CLOSED (the Discord
    /// paths always seed now; reaching permission enforcement unseeded means
    /// seeding was lost, and allowing would be the old fail-open hole). Only
    /// unseeded non-Discord / non-user-invoked contexts (timer/event/manual,
    /// legacy callers) keep the documented fail-open.
    /// </summary>
    private bool TryAllowPermission(Workflow workflow, ExecutionContext context)
    {
        try
        {
            var options = workflow.Options;
            if (options == null)
            {
                return true;
            }

            var permission = options.FirstOrDefault(o =>
                    o != null && string.Equals(o.Type, WorkflowOptionTypes.Permission, StringComparison.OrdinalIgnoreCase))
                ?.Value;

            if (string.IsNullOrWhiteSpace(permission))
            {
                return true; // no permission option authored
            }

            var required = permission.Trim();
            if (string.Equals(required, "Everyone", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var rolesRaw = context.GetVariable("userRoles");
            // Seeded = the caller positively supplied the role list (possibly
            // empty). BuildContext always records the flag; contexts built
            // without it (legacy/manual) count a present "userRoles" variable
            // as seeded, preserving their previous authoritative behavior.
            var seededRaw = context.GetVariable("userRolesSeeded");
            var rolesSeeded = seededRaw != null
                ? string.Equals(seededRaw, "true", StringComparison.OrdinalIgnoreCase)
                : rolesRaw != null;
            var failClosedUnseeded = !rolesSeeded && IsDiscordUserInvokedTrigger(workflow, context);
            var roles = UserRolesCodec.Decode(rolesRaw)
                .Select(r => r.ToLowerInvariant())
                .ToArray();

            if (string.Equals(required, "Moderator", StringComparison.OrdinalIgnoreCase))
            {
                // Seeded / fail-closed evaluation comes FIRST (#146): an
                // "isModerator" variable — supplied, stale, or overwritten —
                // must never bypass it. On a seeded context the derived
                // variable agrees with the decoded roles anyway; on an
                // unseeded Discord user-invoked trigger the answer is deny.
                if (rolesSeeded)
                {
                    if (roles.Contains("moderator") || roles.Contains("broadcaster"))
                    {
                        return true;
                    }

                    _logger.LogInformation("Workflow '{Name}' ({WorkflowId}) denied for {Username}: moderator permission required",
                        workflow.Name, workflow.Id, context.Username);
                    return false;
                }

                if (failClosedUnseeded)
                {
                    _logger.LogInformation("Workflow '{Name}' ({WorkflowId}) denied for {Username}: moderator permission required but no roles were seeded on this Discord trigger (fail-closed)",
                        workflow.Name, workflow.Id, context.Username);
                    return false;
                }

                // Legacy path only: unseeded non-Discord / non-user-invoked
                // contexts may still positively assert moderator standing
                // via the variable (and otherwise fail open as before).
                if (string.Equals(context.GetVariable("isModerator"), "true", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                _logger.LogDebug("Workflow '{Name}' ({WorkflowId}) moderator check skipped: no roles seeded for {Username}",
                    workflow.Name, workflow.Id, context.Username);
                return true; // unseeded non-Discord/non-user-invoked — legacy fail-open
            }

            // Role-name membership (Discord/Twitch role authored verbatim).
            if (rolesSeeded)
            {
                var requiredRoleSeeded = required.ToLowerInvariant();
                if (roles.Contains(requiredRoleSeeded))
                {
                    return true;
                }

                _logger.LogInformation("Workflow '{Name}' ({WorkflowId}) denied for {Username}: role '{Role}' required",
                    workflow.Name, workflow.Id, context.Username, required);
                return false;
            }

            if (failClosedUnseeded)
            {
                _logger.LogInformation("Workflow '{Name}' ({WorkflowId}) denied for {Username}: role '{Role}' required but no roles were seeded on this Discord trigger (fail-closed)",
                    workflow.Name, workflow.Id, context.Username, required);
                return false;
            }

            _logger.LogDebug("Workflow '{Name}' ({WorkflowId}) role check skipped: no roles seeded for {Username}",
                workflow.Name, workflow.Id, context.Username);
            return true; // unseeded non-Discord/non-user-invoked — legacy fail-open
        }
        catch (Exception ex)
        {
            // A check bug must not become a fail-open on Discord user-invoked
            // triggers; elsewhere keep the never-break-a-trigger allowance.
            var failClosed = IsDiscordUserInvokedTrigger(workflow, context);
            _logger.LogWarning(ex, "Workflow permission check failed for '{Name}' ({WorkflowId}) — {Outcome}",
                workflow.Name, workflow.Id, failClosed ? "denying (fail-closed on a Discord user-invoked trigger)" : "allowing");
            return !failClosed;
        }
    }

    /// <summary>Sends an option-block notice through the origin reply path (best-effort, never throws).</summary>
    private async Task SendOptionReplyAsync(Func<string, Task>? reply, string? blockReply, Workflow workflow)
    {
        if (reply == null || string.IsNullOrEmpty(blockReply))
        {
            return;
        }

        try
        {
            await reply(blockReply).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to deliver workflow option notice for '{Name}'", workflow.Name);
        }
    }

    /// <summary>Channel-restriction entry match: trims, ignores a leading '#', case-insensitive; unknown origin channels never match.</summary>
    private static bool ChannelMatchesRestriction(string restrictedEntry, string? channel)
    {
        var entry = (restrictedEntry ?? string.Empty).Trim().TrimStart('#');
        var actual = (channel ?? string.Empty).Trim().TrimStart('#');
        if (entry.Length == 0 || actual.Length == 0)
        {
            return false; // unknown channel when a list is set → block
        }

        return string.Equals(entry, actual, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True for "true"/"yes"/"1" option values (dm_only/guild_only/nsfw flags).</summary>
    private static bool IsTruthyOptionValue(string? value)
    {
        var v = (value ?? string.Empty).Trim().ToLowerInvariant();
        return v is "true" or "yes" or "1";
    }

    /// <summary>Discord reports DM conversations with the channel name "DirectMessage" (see DiscordService).</summary>
    private static bool IsDirectMessageChannel(string? channel)
    {
        return string.Equals((channel ?? string.Empty).Trim(), "DirectMessage", StringComparison.OrdinalIgnoreCase);
    }

    // ======================================================================
    // MANUAL TRIGGERS (editor "Run" button)
    // ======================================================================

    /// <summary>
    /// Runs a workflow immediately with a synthetic context (username "Manual",
    /// platform from the workflow's trigger, falling back to a connected one).
    /// Intentionally ignores <see cref="Workflow.Enabled"/> so disabled drafts
    /// stay debuggable.
    /// </summary>
    public void RunManual(Workflow workflow)
    {
        if (workflow == null || workflow.Trigger == null)
        {
            _logger.LogWarning("Manual workflow run skipped: workflow or trigger missing");
            return;
        }

        var platform = ResolveTriggerPlatform(workflow.Trigger);
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["eventType"] = "manual",
            ["command"] = workflow.Trigger.CommandName ?? string.Empty
        };
        var context = BuildContext(workflow, platform, ChannelFor(platform), "Manual", string.Empty, null, workflow, variables);

        ExecuteInBackground(workflow, context);
        _logger.LogInformation("Manual run of workflow '{Name}' ({WorkflowId})", workflow.Name, workflow.Id);
    }

    // ======================================================================
    // TIMER TRIGGERS (60s tick)
    // ======================================================================

    private void TickTimers()
    {
        if (!_started || !_workflowsEnabled || !_timerTriggersEnabled
            || Interlocked.CompareExchange(ref _tickRunning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            List<Workflow> timers;
            lock (_sync)
            {
                timers = _timerWorkflows.ToList();
            }

            if (timers.Count == 0)
            {
                return;
            }

            var now = DateTime.UtcNow;
            foreach (var workflow in timers)
            {
                var trigger = workflow.Trigger;
                var intervalMinutes = trigger?.IntervalMinutes ?? 0;
                if (trigger == null || intervalMinutes <= 0)
                {
                    continue;
                }

                lock (_sync)
                {
                    // In-memory V1 last-run: never-run timers fire on the first tick.
                    if (_lastTimerRun.TryGetValue(workflow.Id ?? string.Empty, out var lastRun)
                        && now - lastRun < TimeSpan.FromMinutes(intervalMinutes))
                    {
                        continue;
                    }
                    _lastTimerRun[workflow.Id ?? string.Empty] = now;
                }

                var platform = ResolveTriggerPlatform(trigger);
                var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["eventType"] = "timer"
                };
                var context = BuildContext(workflow, platform, ChannelFor(platform), "Timer", string.Empty, null, null, variables);
                ExecuteInBackground(workflow, context);
                _logger.LogInformation("Timer workflow '{Name}' ({WorkflowId}) fired ({Interval}m interval)",
                    workflow.Name, workflow.Id, intervalMinutes);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WorkflowTriggerService timer tick failed");
        }
        finally
        {
            Volatile.Write(ref _tickRunning, 0);
        }
    }

    // ======================================================================
    // EVENT TRIGGERS (typed EventBus subscriptions)
    // ======================================================================

    private async Task SubscribeToEventsAsync()
    {
        lock (_sync)
        {
            if (_subscriptionIds.Count > 0 || !_started)
            {
                return;
            }
        }

        async Task Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : IEvent
        {
            try
            {
                var subscriptionId = await _eventBus.SubscribeAsync(handler);
                lock (_sync) _subscriptionIds.Add(subscriptionId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "WorkflowTriggerService failed to subscribe to {EventType}", typeof(TEvent).Name);
            }
        }

        // --- Twitch (phase 14) ---
        await Subscribe<TwitchFollowEvent>(e =>
        {
            DispatchEvent("follow", "Twitch", e.Username, null, e,
                Vars(("userId", e.UserId), ("displayName", e.DisplayName)));
            return Task.CompletedTask;
        });

        await Subscribe<TwitchSubscribeEvent>(e =>
        {
            DispatchEvent("subscribe", "Twitch", e.Username, e.Message, e,
                Vars(("tier", e.Tier), ("months", e.MonthsTotal), ("streak", e.StreakMonths), ("isGift", e.IsGift)));
            return Task.CompletedTask;
        });

        await Subscribe<TwitchResubEvent>(e =>
        {
            DispatchEvent("resub", "Twitch", e.Username, e.Message, e,
                Vars(("tier", e.Tier), ("months", e.CumulativeMonths), ("streak", e.StreakMonths), ("duration", e.DurationMonths)));
            return Task.CompletedTask;
        });

        await Subscribe<TwitchGiftSubEvent>(e =>
        {
            DispatchEvent("giftsub", "Twitch", e.GifterUsername, null, e,
                Vars(("tier", e.Tier), ("count", e.Total), ("total", e.CumulativeTotal), ("isAnonymous", e.IsAnonymous)));
            return Task.CompletedTask;
        });

        await Subscribe<TwitchRaidEvent>(e =>
        {
            DispatchEvent("raid", "Twitch", e.FromBroadcasterUsername, null, e,
                Vars(("viewers", e.Viewers)));
            return Task.CompletedTask;
        });

        await Subscribe<TwitchCheerEvent>(e =>
        {
            DispatchEvent("cheer", "Twitch", e.IsAnonymous ? "Anonymous" : e.Username, e.Message, e,
                Vars(("bits", e.Bits), ("isAnonymous", e.IsAnonymous)));
            return Task.CompletedTask;
        });

        // Twitch channel-points redemption (EventSub publishes it live since the
        // wave-3 wiring). Dispatches the SAME canonical "rewardredeemed" key as
        // KickRewardRedeemedEvent below with the same variable shape
        // (userId/reward/cost), so one workflow serves both platforms.
        await Subscribe<TwitchChannelPointsRedeemEvent>(e =>
        {
            DispatchEvent("rewardredeemed", "Twitch", e.Username, e.UserInput, e,
                Vars(("userId", e.UserId), ("reward", e.RewardTitle), ("cost", e.RewardCost)));
            return Task.CompletedTask;
        });

        // --- Kick (phase 15) ---
        await Subscribe<KickFollowEvent>(e =>
        {
            DispatchEvent("follow", "Kick", e.Username, null, e,
                Vars(("count", e.FollowerCount)));
            return Task.CompletedTask;
        });

        await Subscribe<KickSubscribeEvent>(e =>
        {
            DispatchEvent("subscribe", "Kick", e.Username, e.Message, e,
                Vars(("months", e.MonthsSubscribed)));
            return Task.CompletedTask;
        });

        await Subscribe<KickGiftSubEvent>(e =>
        {
            DispatchEvent("giftsub", "Kick", e.GifterUsername, null, e,
                Vars(("count", e.Count), ("recipients", string.Join(", ", e.RecipientUsernames))));
            return Task.CompletedTask;
        });

        await Subscribe<KickHostEvent>(e =>
        {
            DispatchEvent("host", "Kick", e.HostUsername, null, e,
                Vars(("viewers", e.ViewerCount)));
            return Task.CompletedTask;
        });

        // Kick rewards / Kicks gifting (KickLibChatService publishes both; the
        // Twitch twin above dispatches the same canonical "rewardredeemed"
        // key). Canonical keys are separator-free like every other dispatch
        // key, so authored "RewardRedeemed" / "reward_redeemed" /
        // "KicksGifted" all normalize onto them (see NormalizeEventType).
        await Subscribe<KickKicksGiftedEvent>(e =>
        {
            DispatchEvent("kicksgifted", "Kick", e.SenderUsername, e.Message, e,
                Vars(("userId", e.SenderUserId), ("amount", e.Amount)));
            return Task.CompletedTask;
        });

        await Subscribe<KickRewardRedeemedEvent>(e =>
        {
            DispatchEvent("rewardredeemed", "Kick", e.Username, e.UserInput, e,
                Vars(("userId", e.UserId), ("reward", e.RewardName), ("cost", e.Cost)));
            return Task.CompletedTask;
        });

        // Vyral currency redeem (!redeem): CurrencyRewardsService publishes
        // this only after the charge + redemption row are durably saved
        // (immediately for auto-approved rewards, on moderator approval for
        // approval-gated ones), so this twin of the Twitch/Kick subscriptions
        // above dispatches the SAME canonical "rewardredeemed" key with the
        // same variable shape — a chat redeem can now fire the same overlay /
        // workflow / device-effect flows as a native platform redeem. {args}
        // carries the viewer's redeem input; there is no platform userId on
        // this path (viewers are keyed by username + platform), so none is
        // seeded. Platform comes from the redeeming chat platform, keeping
        // Trigger.Platform filtering meaningful.
        await Subscribe<CurrencyRewardRedeemedEvent>(e =>
        {
            DispatchEvent("rewardredeemed", e.Platform, e.Username, e.UserInput, e,
                Vars(("reward", e.RewardName), ("cost", e.Cost), ("args", e.UserInput ?? string.Empty),
                     ("redemptionId", e.RedemptionId), ("rewardId", e.RewardId)));
            return Task.CompletedTask;
        });

        // --- Discord member events (joins + boosts) ---
        // Canonical dispatch keys are separator-free ("discordmemberjoined" /
        // "discordboost"); authored "Discord Member Joined" / "server boost"
        // normalize onto them (see NormalizeEventType). Delivered only while
        // the gateway runs the privileged GuildMembers intent (DiscordService).
        await Subscribe<DiscordMemberJoinedEvent>(e =>
        {
            DispatchEvent("discordmemberjoined", "Discord", e.Username, null, e,
                Vars(("userId", e.UserId), ("displayName", e.DisplayName), ("guildId", e.GuildId), ("guildName", e.GuildName)));
            return Task.CompletedTask;
        });

        await Subscribe<DiscordBoostEvent>(e =>
        {
            DispatchEvent("discordboost", "Discord", e.Username, null, e,
                Vars(("userId", e.UserId), ("displayName", e.DisplayName), ("guildId", e.GuildId), ("guildName", e.GuildName), ("premiumSince", e.PremiumSince)));
            return Task.CompletedTask;
        });

        // --- YouTube Super Chat / Super Sticker (YouTube's cheer equivalent) ---
        // KEY CHOICE: dispatches its OWN canonical "superchat" key, deliberately
        // NOT "cheer" — that key already carries Twitch bits (the "bits" alias
        // folds onto it), so folding Super Chats in would make platform-Any
        // cheer workflows fire for both. With separate keys a workflow targets
        // Twitch bits ("cheer") or YouTube Super Chats ("superchat") precisely,
        // and the Platform filter still separates them further. Authored
        // "Super Chat" / "super_chat" / "SuperChat" spellings normalize onto
        // the key via the default separator strip (see NormalizeEventType).
        // Variables: username, amount (display string, e.g. "$5.00"), message
        // (the attached comment; sticker display text for Super Stickers).
        await Subscribe<YouTubeSuperChatEvent>(e =>
        {
            DispatchEvent("superchat", "YouTube", e.Username, e.Message ?? e.StickerDisplayText, e,
                Vars(("amount", e.AmountDisplayString)));
            return Task.CompletedTask;
        });

        // --- YouTube membership (new member join + member milestones; the
        // YouTube equivalent of a Twitch subscribe) ---
        // KEY CHOICE: dispatches its OWN canonical "membership" key,
        // deliberately NOT "subscribe" — that key already carries Twitch/Kick
        // subs (the "sub" alias folds onto it), so folding memberships in
        // would make platform-Any subscribe workflows fire for YouTube
        // members. Separate keys keep Twitch subs and YouTube memberships
        // independently targetable (the Platform filter separates them too).
        // Variables: username (context) + level/tier (mirrored so conditions
        // authored against Twitch's "tier" still read naturally), userId and
        // isMilestone (milestone renewals can be filtered with a Conditions
        // guard like "{isMilestone} = false").
        await Subscribe<YouTubeMembershipEvent>(e =>
        {
            DispatchEvent("membership", "YouTube", e.Username, null, e,
                Vars(("level", e.Level), ("tier", e.Level), ("userId", e.UserId), ("isMilestone", e.IsMilestone)));
            return Task.CompletedTask;
        });

        // --- First-time chatter (Core FirstTimeChatterService welcomes newcomers) ---
        // Canonical dispatch key "firstmessage"; authored "firstchatter" /
        // "firsttimechatter" / "first message" fold onto it (see
        // NormalizeEventType). Works on every platform — the event carries the
        // origin platform, so a Trigger.Platform filter can scope a welcome to
        // e.g. Twitch only. Variables: username/platform/message (context) plus
        // displayName (empty when the source event had none).
        await Subscribe<FirstTimeChatterEvent>(e =>
        {
            DispatchEvent("firstmessage", e.Platform, e.Username, e.Message, e,
                Vars(("displayName", e.DisplayName)));
            return Task.CompletedTask;
        });

        // --- Stream live/offline transitions (auto-announce when the stream
        // starts, e.g. a Discord go-live post). StreamLiveRegistry publishes
        // StreamLiveChangedEvent on ACTUAL transitions only, so a "streamlive"
        // workflow fires exactly once per go-live and a "streamoffline"
        // workflow exactly once per stream end — repeat status pings never
        // re-fire either. Variables: platform (context) + username seeded as
        // the platform's CHANNEL name when known (falls back to the platform
        // name) and isLive ("True"/"False") for condition guards.
        await Subscribe<StreamLiveChangedEvent>(e =>
        {
            var channel = ChannelFor(e.Platform);
            DispatchEvent(e.IsLive ? "streamlive" : "streamoffline", e.Platform,
                channel.Length > 0 ? channel : e.Platform, null, e,
                Vars(("isLive", e.IsLive)));
            return Task.CompletedTask;
        });

        _logger.LogInformation("WorkflowTriggerService subscribed to {Count} event types", _subscriptionIds.Count);
    }

    /// <summary>
    /// Finds enabled event workflows for <paramref name="eventType"/> on
    /// <paramref name="platform"/> and executes each fire-and-forget with a
    /// context whose Variables carry the eventType plus best-effort event
    /// fields (viewers/bits/months/count/...). Workflows with an authored
    /// Trigger.Conditions guard expression only run when it evaluates true.
    /// Never throws.
    /// </summary>
    private void DispatchEvent(
        string eventType,
        string platform,
        string username,
        string? message,
        object? origin,
        Dictionary<string, string> variables)
    {
        try
        {
            List<Workflow> matches;
            lock (_sync)
            {
                if (!_started || !_workflowsEnabled || !_eventTriggersEnabled
                    || !_eventIndex.TryGetValue(eventType, out var candidates))
                {
                    return;
                }

                matches = candidates
                    .Where(w => w.Trigger != null && PlatformMatches(w.Trigger.Platform, platform))
                    .ToList();
            }

            if (matches.Count == 0)
            {
                return;
            }

            variables["eventType"] = eventType;
            var channel = ChannelFor(platform);

            foreach (var workflow in matches)
            {
                var context = BuildContext(workflow, platform, channel, username, message ?? string.Empty, null, origin, variables);

                // Optional per-trigger guard expression (e.g. "{viewers} > 50"),
                // evaluated against the context variables the trigger produced.
                // Only evaluated when authored — an unset Conditions never blocks.
                var conditions = workflow.Trigger!.Conditions;
                if (!string.IsNullOrWhiteSpace(conditions)
                    && !ExpressionEvaluator.Evaluate(conditions, context))
                {
                    _logger.LogDebug("Workflow '{Name}' ({WorkflowId}) skipped: event conditions not met ({Conditions})",
                        workflow.Name, workflow.Id, conditions);
                    continue;
                }

                ExecuteInBackground(workflow, context);
            }

            _logger.LogInformation("Workflow event trigger {EventType} on {Platform} fired {Count} workflow(s)",
                eventType, platform, matches.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Workflow event dispatch failed for {EventType} on {Platform}", eventType, platform);
        }
    }

    // ======================================================================
    // SLASH AUTO-REGISTRATION (best-effort sync to every connected bot)
    // ======================================================================

    /// <summary>
    /// Registers every enabled slash workflow's command name on every
    /// CONNECTED Discord bot (manager bots plus the setup wizard's singleton)
    /// and removes commands whose workflows vanished (deleted, disabled or
    /// renamed — the <paramref name="removedCommands"/> diff). Skips silently
    /// when no bot is running or no slash workflow exists; individual failures
    /// are logged and never thrown. Fired after every cache load (start +
    /// editor reloads); bots that start later are covered by the manager's
    /// ServiceStarted hook (<see cref="OnBotServiceStarted"/>).
    /// </summary>
    private async Task SyncWorkflowSlashCommandsAsync(IReadOnlyCollection<string>? removedCommands = null)
    {
        try
        {
            if (!_started)
            {
                return;
            }

            var services = CollectConnectedDiscordServices();
            if (services.Count == 0)
            {
                _logger.LogDebug("Workflow slash sync skipped: no Discord bot is connected");
                return;
            }

            var commands = SnapshotSlashCommands();
            foreach (var service in services)
            {
                await RegisterSlashCommandsOnServiceAsync(service, commands).ConfigureAwait(false);

                if (removedCommands is { Count: > 0 })
                {
                    await UnregisterSlashCommandsOnServiceAsync(service, removedCommands).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Workflow slash command sync failed (non-fatal)");
        }
    }

    /// <summary>Manager ServiceStarted hook: pushes the current slash commands to a newly started bot.</summary>
    private void OnBotServiceStarted(object? sender, DiscordService service)
    {
        try
        {
            if (service == null || !_started)
            {
                return;
            }

            _ = RegisterSlashCommandsOnServiceAsync(service, SnapshotSlashCommands());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Workflow slash re-registration on bot start failed for {BotId}", service?.BotId);
        }
    }

    /// <summary>
    /// Snapshot of the distinct normalized slash command names, their
    /// user-facing descriptions ("Description ?? '{name} command'") and each
    /// workflow's typed parameters (null when none are authored — the Discord
    /// side then registers the legacy "args" option). Component CHILD
    /// workflows (button_click/select_menu rows with a ComponentKey) dispatch
    /// by custom id and are never registered as slash commands.
    /// </summary>
    private List<(string Name, string Description, IReadOnlyList<WorkflowParameter>? Parameters)> SnapshotSlashCommands()
    {
        lock (_sync)
        {
            return _slashIndex.Values
                .SelectMany(list => list)
                .Where(w => !IsComponentChildWorkflow(w))
                .Select(w => new { Workflow = w, Name = NormalizeSlashCommandName(w.Trigger?.CommandName) })
                .Where(x => x.Name.Length > 0)
                .Select(x => (x.Name,
                    Description: string.IsNullOrWhiteSpace(x.Workflow.Description)
                        ? $"{x.Name} command"
                        : x.Workflow.Description!.Trim(),
                    Parameters: (IReadOnlyList<WorkflowParameter>?)x.Workflow.Parameters))
                .DistinctBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>
    /// True for component CHILD workflows (the editor materializes button/menu
    /// sub-flows as real workflow rows): a component trigger type combined with
    /// a ComponentKey. They are dispatched by their exact component custom id,
    /// never as slash commands.
    /// </summary>
    private static bool IsComponentChildWorkflow(Workflow workflow)
    {
        var triggerType = (workflow.Trigger?.Type ?? string.Empty).Trim().ToLowerInvariant();
        if (triggerType != WorkflowTriggerTypes.ButtonClick && triggerType != WorkflowTriggerTypes.SelectMenu)
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(workflow.ComponentKey);
    }

    /// <summary>
    /// Every connected DiscordService reachable right now: the manager's
    /// connected bots (deduplicated by BotId) plus the setup wizard's DI
    /// singleton when connected. Empty list when nothing runs.
    /// </summary>
    private List<DiscordService> CollectConnectedDiscordServices()
    {
        var services = new List<DiscordService>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var connected = _botManager?.Connected;
            if (connected != null)
            {
                foreach (var service in connected)
                {
                    if (service is DiscordService concrete && concrete.IsConnected
                        && seen.Add(concrete.BotId ?? string.Empty))
                    {
                        services.Add(concrete);
                    }
                }
            }

            if (_botManager?.Primary is DiscordService primaryConcrete && primaryConcrete.IsConnected
                && seen.Add(primaryConcrete.BotId ?? string.Empty))
            {
                services.Add(primaryConcrete);
            }

            // The setup wizard's singleton bot is outside the manager's
            // running set until adopted — include it when connected.
            if (_serviceProvider.GetService(typeof(IDiscordService)) is DiscordService wizard
                && wizard.IsConnected && seen.Add(wizard.BotId ?? string.Empty))
            {
                services.Add(wizard);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to enumerate connected Discord bots for slash registration");
        }

        return services;
    }

    /// <summary>Registers each snapshot command on one service (best-effort; failures logged, never thrown).</summary>
    private async Task RegisterSlashCommandsOnServiceAsync(
        DiscordService service,
        List<(string Name, string Description, IReadOnlyList<WorkflowParameter>? Parameters)> commands)
    {
        if (service == null || commands.Count == 0)
        {
            return;
        }

        foreach (var (name, description, parameters) in commands)
        {
            try
            {
                var error = await service.RegisterWorkflowSlashCommandAsync(name, description, parameters).ConfigureAwait(false);
                if (error != null)
                {
                    _logger.LogWarning("Workflow slash command '/{Name}' registration failed on bot {BotId}: {Error}",
                        name, service.BotId, error);
                }
                else
                {
                    _logger.LogInformation("Workflow slash command '/{Name}' registered on bot {BotId}",
                        name, service.BotId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Workflow slash command '/{Name}' registration threw on bot {BotId}",
                    name, service.BotId);
            }
        }
    }

    /// <summary>Removes each vanished command from one service (best-effort; failures logged, never thrown).</summary>
    private async Task UnregisterSlashCommandsOnServiceAsync(DiscordService service, IReadOnlyCollection<string> names)
    {
        if (service == null || names.Count == 0)
        {
            return;
        }

        foreach (var name in names)
        {
            try
            {
                var error = await service.UnregisterWorkflowSlashCommandAsync(name).ConfigureAwait(false);
                if (error != null)
                {
                    _logger.LogWarning("Workflow slash command '/{Name}' unregistration failed on bot {BotId}: {Error}",
                        name, service.BotId, error);
                }
                else
                {
                    _logger.LogInformation("Workflow slash command '/{Name}' unregistered on bot {BotId}",
                        name, service.BotId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Workflow slash command '/{Name}' unregistration threw on bot {BotId}",
                    name, service.BotId);
            }
        }
    }

    /// <summary>
    /// Normalizes a workflow slash command name for Discord — the SAME rules
    /// as DiscordService's registration (lowercase, ASCII letters/digits/'-'
    /// /'_', spaces → dashes, trimmed of leading/trailing dashes, 1-32 chars).
    /// Empty when nothing usable remains. Kept local so the UI layer never
    /// depends on the Integrations implementation for the contract.
    /// </summary>
    private static string NormalizeSlashCommandName(string? name)
    {
        var cleaned = (name ?? string.Empty).Trim().ToLowerInvariant().Replace(' ', '-');
        var builder = new System.Text.StringBuilder(cleaned.Length);
        foreach (var character in cleaned)
        {
            if (char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
            {
                builder.Append(character);
            }
        }

        var result = builder.ToString().Trim('-');
        if (result.Length > 32)
        {
            result = result[..32].Trim('-');
        }

        return result;
    }

    // ======================================================================
    // Cache loading / indexing
    // ======================================================================

    private async Task LoadWorkflowsAsync()
    {
        // Engine data layer: rows carry the trigger + node graph as JSON
        // (WorkflowJson.FromRow materializes them). Only ENABLED workflows are
        // cached; disabled ones can never match.
        List<string> previousSlashNames;
        List<string> previousWorkflowIds;
        lock (_sync)
        {
            previousSlashNames = _slashIndex.Keys.ToList();
            previousWorkflowIds = _workflowById.Keys.ToList();
        }

        var rows = await _dataService.GetWorkflowsAsync();

        var commandIndex = new Dictionary<string, List<Workflow>>(StringComparer.OrdinalIgnoreCase);
        var eventIndex = new Dictionary<string, List<Workflow>>(StringComparer.OrdinalIgnoreCase);
        var slashIndex = new Dictionary<string, List<Workflow>>(StringComparer.Ordinal);
        var workflowById = new Dictionary<string, Workflow>(StringComparer.Ordinal);
        var workflowByComponentKey = new Dictionary<string, Workflow>(StringComparer.Ordinal);
        var modCommandIndex = new Dictionary<string, Workflow>(StringComparer.OrdinalIgnoreCase);
        var timers = new List<Workflow>();

        if (rows != null)
        {
            foreach (var row in rows)
            {
                if (row?.Enabled != true)
                {
                    continue;
                }

                Workflow workflow;
                try
                {
                    workflow = WorkflowJson.FromRow(row);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Skipping workflow row {WorkflowId} ('{Name}'): could not parse its trigger/graph JSON",
                        row.Id, row.Name);
                    continue;
                }

                // Every enabled workflow is reachable BY ID (Discord component
                // interactions address "vyralwf:{workflowId}" custom ids).
                var workflowId = workflow.Id ?? string.Empty;
                if (workflowId.Length > 0)
                {
                    workflowById[workflowId] = workflow;
                }

                var trigger = workflow.Trigger;
                if (trigger == null)
                {
                    continue;
                }

                // Component CHILD workflows (button/menu sub-flows the editor
                // materializes as real rows) are reachable by their exact
                // component custom id ("vyralwf:{parentId}:{nodeId}:btn{i}" /
                // "...:menu" — ComponentKey equals it verbatim).
                var triggerTypeKey = (trigger.Type ?? string.Empty).Trim().ToLowerInvariant();
                if ((triggerTypeKey == WorkflowTriggerTypes.ButtonClick || triggerTypeKey == WorkflowTriggerTypes.SelectMenu)
                    && !string.IsNullOrWhiteSpace(workflow.ComponentKey))
                {
                    workflowByComponentKey[workflow.ComponentKey.Trim()] = workflow;
                }

                switch ((trigger.Type ?? string.Empty).Trim().ToLowerInvariant())
                {
                    case "command":
                        var name = (trigger.CommandName ?? string.Empty).Trim().TrimStart(_commandPrefixes);
                        if (name.Length > 0)
                        {
                            AddToIndex(commandIndex, name, workflow);
                        }
                        break;

                    case "slash_command":
                        var slashName = NormalizeSlashCommandName(trigger.CommandName);
                        if (slashName.Length > 0)
                        {
                            AddToIndex(slashIndex, slashName, workflow);
                        }
                        break;

                    // "mod_command" verbs are dispatched by the Core !mod
                    // engine's unknown-verb fallback (IModWorkflowInvoker →
                    // TryHandleModCommandAsync below); one workflow per verb.
                    case "mod_command":
                        var modVerb = (trigger.CommandName ?? string.Empty).Trim().ToLowerInvariant();
                        if (modVerb.Length > 0)
                        {
                            modCommandIndex[modVerb] = workflow;
                        }
                        break;

                    // "button_click" / "select_menu" are matched from the
                    // component custom id — BY WORKFLOW ID (workflowById) or,
                    // for child sub-flows, by exact ComponentKey
                    // (workflowByComponentKey above).

                    case "event":
                        var eventType = NormalizeEventType(trigger.EventType);
                        if (eventType.Length > 0)
                        {
                            AddToIndex(eventIndex, eventType, workflow);
                        }
                        break;

                    case "timer":
                        if ((trigger.IntervalMinutes ?? 0) > 0)
                        {
                            timers.Add(workflow);
                        }
                        break;

                    // "manual" runs only via RunManual; unknown types are
                    // ignored for forward compatibility.
                }
            }
        }

        lock (_sync)
        {
            _commandIndex.Clear();
            foreach (var kvp in commandIndex) _commandIndex[kvp.Key] = kvp.Value;

            _eventIndex.Clear();
            foreach (var kvp in eventIndex) _eventIndex[kvp.Key] = kvp.Value;

            _slashIndex.Clear();
            foreach (var kvp in slashIndex) _slashIndex[kvp.Key] = kvp.Value;

            _workflowById.Clear();
            foreach (var kvp in workflowById) _workflowById[kvp.Key] = kvp.Value;

            _workflowByComponentKey.Clear();
            foreach (var kvp in workflowByComponentKey) _workflowByComponentKey[kvp.Key] = kvp.Value;

            _modCommandIndex.Clear();
            foreach (var kvp in modCommandIndex) _modCommandIndex[kvp.Key] = kvp.Value;

            _timerWorkflows.Clear();
            _timerWorkflows.AddRange(timers);
            // Timer last-run bookkeeping survives a cache reload (same profile).
            // Option cooldowns survive too (a reload must not reset a running
            // cooldown for the same workflow id).
        }

        // DELETE-MID-RUN CANCELLATION: every workflow-delete path (automation
        // page, flow editor side panel, component orphan sweep, commands page)
        // and the disable toggle call ReloadAsync right after the row changes,
        // so ids that vanished across this reload are exactly the workflows
        // that must not keep running. Signal their active runs via
        // WorkflowRuntime.CancelWorkflowRuns — each run stops at the next
        // between-node check and its execution history row records Status
        // "Cancelled" (persisted by the runtime). No-op when nothing is in
        // flight. A disabled-then-re-enabled id is unaffected: cancellation
        // only touches runs that were in flight at this moment.
        var runtime = ResolveRuntime();
        if (runtime != null)
        {
            foreach (var vanishedId in previousWorkflowIds.Where(id => !workflowById.ContainsKey(id)))
            {
                runtime.CancelWorkflowRuns(vanishedId);
            }
        }

        // SLASH AUTO-REGISTRATION (best-effort, fire-and-forget): push every
        // enabled slash workflow's command name to every connected bot — runs
        // after StartAsync's initial load and after every editor ReloadAsync.
        // Commands that vanished from the cache (deleted, disabled or renamed
        // flows) are removed from Discord too.
        var removedSlashNames = previousSlashNames
            .Where(n => !slashIndex.ContainsKey(n))
            .ToList();
        _ = SyncWorkflowSlashCommandsAsync(removedSlashNames);
    }

    private static void AddToIndex(Dictionary<string, List<Workflow>> index, string key, Workflow workflow)
    {
        if (!index.TryGetValue(key, out var list))
        {
            list = new List<Workflow>();
            index[key] = list;
        }
        list.Add(workflow);
    }

    // ======================================================================
    // Context building / execution
    // ======================================================================

    /// <summary>True for pipeline-seeded identity variables that <c>extra</c> must never override (issue #146).</summary>
    private static bool IsPipelineIdentityVariable(string? key)
        => string.Equals(key, "userRoles", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "userRolesSeeded", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "isModerator", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "isBot", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True for the base variables <see cref="BuildContext"/> seeds from its
    /// authoritative parameters on every call (issue #174): a caller-supplied
    /// <c>extra</c> entry under these names (e.g. a slash option named
    /// "username") must never overwrite the seeded value. "userId" is handled
    /// separately in the loop: it is protected only when the caller seeded it
    /// (non-null parameter), because the trusted platform-event dispatch
    /// legitimately supplies it through <c>extra</c> when it did not.
    /// </summary>
    private static bool IsSeededBaseVariable(string? key)
        => string.Equals(key, "username", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "platform", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "channel", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "message", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Builds the engine ExecutionContext (ExecutionId/Variables/Services are
    /// assigned by its constructor; its CancellationToken comes from the
    /// service's run-cancellation source, cancelled on <see cref="StopAsync"/>).
    /// Base variables seeded for every trigger
    /// kind: username, platform, channel, message; <paramref name="extra"/>
    /// adds trigger-specific ones (args/command for commands, eventType plus
    /// event fields for events/timers/manual). The trailing identity params
    /// (userRoles/userId/isBot — supplied by Discord/Twitch/Kick payloads when
    /// available) seed "userRoles", "userId", "isBot" and a derived
    /// "isModerator" variable so the permission option can be enforced
    /// post-context; null/false defaults keep every other call site unchanged.
    /// A NON-NULL <paramref name="userRoles"/> records "userRolesSeeded"="true"
    /// (authoritative, even when empty); null records "false" (unseeded — role
    /// conditions may consult the Discord bridge and permission enforcement
    /// decides fail-closed vs legacy fail-open by trigger origin). The
    /// pipeline-seeded identity variables ("userRoles", "userRolesSeeded",
    /// "isModerator", "isBot") are authoritative: <paramref name="extra"/>
    /// entries under those names are ignored, so supplied variables (e.g.
    /// slash option values) can never manufacture seeding or override the
    /// fail-closed permission evaluation (issue #146). The same seeded-wins
    /// rule covers the base variables seeded above ("username", "platform",
    /// "channel", "message") and a SEEDED "userId" (non-null parameter,
    /// including "" — the slash/component paths always seed it, coalesced),
    /// so a slash option colliding with any of them cannot spoof the
    /// invoker's identity (issue #174). An UNSEEDED userId (null parameter)
    /// may still be supplied through <paramref name="extra"/> by the trusted
    /// platform-event dispatch (follow/redeem/member events), which is the
    /// only internal caller that fills it that way.
    /// </summary>
    private ExecutionContext BuildContext(
        Workflow workflow,
        string platform,
        string channel,
        string username,
        string message,
        string? botId,
        object? origin,
        Dictionary<string, string>? extra,
        string? userRoles = null,
        string? userId = null,
        bool isBot = false)
    {
        var context = new ExecutionContext(_serviceProvider, _logger, _runCancellation.Token)
        {
            WorkflowId = workflow.Id ?? string.Empty,
            Platform = platform ?? string.Empty,
            Channel = channel ?? string.Empty,
            Username = username ?? string.Empty,
            Message = message ?? string.Empty,
            BotId = botId,
            GuildName = null,
            Origin = origin
        };

        // Variables is get-only (case-insensitive) — populate it after construction.
        context.Variables["username"] = username ?? string.Empty;
        context.Variables["platform"] = platform ?? string.Empty;
        context.Variables["channel"] = channel ?? string.Empty;
        context.Variables["message"] = message ?? string.Empty;

        // Identity seeding (permission option + node conditions). The
        // "userRoles" variable itself is ALWAYS set ("" when unseeded) so
        // {userRoles} substitution renders empty rather than a literal token;
        // the seeded/unseeded distinction lives in "userRolesSeeded" instead.
        context.Variables["userRoles"] = userRoles ?? string.Empty;
        context.Variables["userId"] = userId ?? string.Empty;
        context.Variables["isBot"] = isBot ? "true" : "false";
        // Exact decoded membership (issue #127): a substring test would let
        // a role like "x,moderator" (encoded "x\,moderator") or
        // "notmoderator" count as the moderator badge.
        context.Variables["isModerator"] =
            UserRolesCodec.ContainsRole(userRoles, "moderator")
                || UserRolesCodec.ContainsRole(userRoles, "broadcaster") ? "true" : "false";

        if (extra != null)
        {
            foreach (var kvp in extra)
            {
                // Pipeline-seeded identity variables are authoritative and
                // cannot be overridden by extra-supplied variables (#146):
                // slash OptionValues flow in through this bag, and a hostile
                // "isModerator"="true" (or forged "userRoles" /
                // "userRolesSeeded") must never bypass the permission
                // option's seeded/fail-closed evaluation. The seeded base
                // variables ("username"/"platform"/"channel"/"message") and
                // a seeded "userId" get the same protection (#174): a slash
                // option named e.g. "userId" must not spoof the invoker.
                // userId is protected only when seeded above (non-null
                // parameter); when the caller did not seed it, the trusted
                // event dispatch may still supply it through extra.
                if (IsPipelineIdentityVariable(kvp.Key)
                    || IsSeededBaseVariable(kvp.Key)
                    || (userId != null && string.Equals(kvp.Key, "userId", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                context.Variables[kvp.Key] = kvp.Value ?? string.Empty;
            }
        }

        // Seeded-ness derives ONLY from the authoritative parameter — never
        // from extra (see above).
        var rolesSeeded = userRoles != null;
        context.Variables["userRolesSeeded"] = rolesSeeded ? "true" : "false";

        return context;
    }

    private void ExecuteInBackground(Workflow workflow, ExecutionContext context, Func<WorkflowExecutionResult, Task>? onCompleted = null)
    {
        var runtime = ResolveRuntime();
        if (runtime == null)
        {
            _logger.LogWarning("Workflow '{Name}' ({WorkflowId}) skipped: WorkflowRuntime is not available",
                workflow.Name, workflow.Id);
            return;
        }

        _ = Task.Run(async () =>
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var result = await runtime.ExecuteAsync(workflow, context);
                stopwatch.Stop();
                _metrics?.Increment("Workflows", "runs");
                _metrics?.RecordDuration("Workflows", stopwatch.Elapsed.TotalMilliseconds);
                if (result is { IsCompleted: false })
                {
                    _metrics?.Increment("Workflows", "failed");
                    _logger.LogWarning("Workflow '{Name}' ({WorkflowId}) execution {ExecutionId} {Status}: {Error}",
                        workflow.Name, workflow.Id, context.ExecutionId, result.Status, result.Error ?? "(no details)");
                }
                else
                {
                    _logger.LogDebug("Workflow '{Name}' ({WorkflowId}) execution {ExecutionId} completed in {DurationMs}ms",
                        workflow.Name, workflow.Id, context.ExecutionId, result.DurationMs);
                }

                if (onCompleted != null)
                {
                    await onCompleted(result).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                _metrics?.Increment("Workflows", "runs");
                _metrics?.Increment("Workflows", "failed");
                _metrics?.RecordDuration("Workflows", stopwatch.Elapsed.TotalMilliseconds);
                _logger.LogError(ex, "Workflow '{Name}' ({WorkflowId}) execution {ExecutionId} failed",
                    workflow.Name, workflow.Id, context.ExecutionId);
            }
        });
    }

    /// <summary>
    /// Closes a deferred Discord interaction after its workflow run with an
    /// ephemeral outcome followup — the interaction was acknowledged with the
    /// "thinking" state, which would otherwise hang for up to 15 minutes.
    /// Best-effort; never throws.
    /// </summary>
    /// <param name="reply">Origin interaction reply path (null = nothing to close).</param>
    /// <param name="label">Human-facing label ("/name" for slash, workflow name for components).</param>
    /// <param name="result">Engine run outcome.</param>
    private async Task SendInteractionCompletionFollowupAsync(Func<string, Task>? reply, string label, WorkflowExecutionResult? result)
    {
        if (reply == null)
        {
            return;
        }

        try
        {
            var notice = result is { IsCompleted: false }
                ? $"⚠️ {label} finished with status '{result.Status}'."
                : $"✅ {label} executed.";
            await reply(notice).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to deliver the workflow completion followup for '{Label}'", label);
        }
    }

    /// <summary>
    /// Resolves the engine runtime once (lazily, defensively): a missing or
    /// unconstructable registration disables workflow execution with a logged
    /// error instead of crashing anything.
    /// </summary>
    private WorkflowRuntime? ResolveRuntime()
    {
        if (_runtimeResolved)
        {
            return _runtime;
        }

        try
        {
            _runtime = _serviceProvider.GetService<WorkflowRuntime>();
            if (_runtime != null)
            {
                // Route the engine's sends per platform/bot (ChatViewModel routing).
                _messageSender.Install(_runtime);
            }
            else
            {
                _logger.LogWarning("WorkflowRuntime is not registered — workflow triggers cannot execute");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resolve WorkflowRuntime — workflow triggers cannot execute");
            _runtime = null;
        }
        finally
        {
            _runtimeResolved = true;
        }

        return _runtime;
    }

    // ======================================================================
    // Matching helpers
    // ======================================================================

    /// <summary>Workflow Platform filter: null/empty/"Any"/"All" matches everything, else exact (case-insensitive).</summary>
    private static bool PlatformMatches(string? triggerPlatform, string platform)
    {
        if (string.IsNullOrWhiteSpace(triggerPlatform))
        {
            return true;
        }

        var p = triggerPlatform.Trim();
        return string.Equals(p, "Any", StringComparison.OrdinalIgnoreCase)
            || string.Equals(p, "All", StringComparison.OrdinalIgnoreCase)
            || string.Equals(p, platform, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Command-trigger Platforms filter (trigger-options field "platforms"):
    /// null/empty matches every platform, else the publishing platform must be
    /// listed (case-insensitive, blank entries ignored). Filtered workflows are
    /// skipped SILENTLY — no per-message logging on the hot chat path.
    /// </summary>
    private static bool CommandPlatformListed(IReadOnlyList<string>? platforms, string platform)
    {
        if (platforms is null || platforms.Count == 0)
        {
            return true;
        }

        foreach (var entry in platforms)
        {
            if (!string.IsNullOrWhiteSpace(entry)
                && string.Equals(entry.Trim(), platform, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Optional per-trigger prefix restriction: when Trigger.CommandPrefix is
    /// set (e.g. "!"), only that prefix matches; unset accepts all three
    /// conventional prefixes.
    /// </summary>
    private static bool PrefixMatches(string? commandPrefix, char prefix)
    {
        if (string.IsNullOrWhiteSpace(commandPrefix))
        {
            return true;
        }

        return commandPrefix.Trim()[0] == prefix;
    }

    /// <summary>
    /// Canonical event-type keys (lowercase, separator-free) with aliases so
    /// triggers authored as "Sub", "bits", "gifted", "hosted" etc. still match.
    /// </summary>
    private static string NormalizeEventType(string? eventType)
    {
        // Strip separators up-front so authored spellings ("YouTube
        // Membership", "yt_membership", "super_chat") land on the alias
        // table instead of falling through as unstripped keys.
        var t = (eventType ?? string.Empty).Trim().ToLowerInvariant()
            .Replace("-", string.Empty).Replace("_", string.Empty).Replace(" ", string.Empty);
        if (t.Length == 0)
        {
            return t;
        }

        return t switch
        {
            "sub" or "subscription" => "subscribe",
            "resub" => "resub",
            "gift" or "giftsub" or "subgift" or "gifted" => "giftsub",
            "bits" or "cheer" => "cheer",
            "host" or "hosted" or "hosting" => "host",
            "raid" or "raided" => "raid",
            "follow" or "followed" => "follow",
            // "rewardredeemed" needs no case for the spelled-out forms — the
            // default branch's separator strip already maps "reward_redeemed" /
            // "Reward Redeemed" onto it. The compressed aliases cover the
            // SoundSettings-style "redemption" and bare "Redeemed" spellings so
            // Twitch + Kick redemptions fire the same workflows.
            "reward" or "redeem" or "rewardredeem" or "redemption" or "redeemed" => "rewardredeemed",
            "kicksgift" or "kicks" => "kicksgifted",
            // YouTube Super Chats keep their OWN key — they intentionally do
            // NOT fold into "cheer" (Twitch bits); authored "Super Chat" /
            // "super_chat" / "SuperChat" need no case — the default separator
            // strip maps them onto the separator-free canonical key.
            // Discord member events ("discord member joined" / "Discord
            // Boost" need no case — the default separator strip maps them).
            "join" or "joined" or "memberjoin" or "memberjoined" or "discordjoin" => "discordmemberjoined",
            "boost" or "boosted" or "serverboost" or "serverboosted" => "discordboost",
            // YouTube memberships keep their OWN key — they intentionally do
            // NOT fold into "subscribe" (Twitch/Kick subs). Authored
            // "Membership" needs no case (the default separator strip maps
            // it); "YouTube Membership" / "yt_membership", the YouTube-API
            // "sponsor" spellings (newSponsorEvent) and the milestone-chat
            // event name map explicitly.
            "youtubemembership" or "ytmembership" or "sponsor" or "newsponsor" or "newsponsorevent"
                or "membermilestone" or "membermilestonechatevent" => "membership",
            // First-time chatter: canonical key "firstmessage" (authored "First
            // Message" / "first_message" need no case — the default separator
            // strip maps them); the compressed "firstchatter" /
            // "firsttimechatter" spellings map explicitly.
            "firstmessage" or "firstchatter" or "firsttimechatter" => "firstmessage",
            // Stream live/offline transitions: canonical keys "streamlive" /
            // "streamoffline" (authored "Stream Live" / "stream offline" need
            // no case — the default separator strip maps them); the compressed
            // aliases map explicitly.
            "streamstart" or "online" or "golive" => "streamlive",
            "streamend" or "offline" => "streamoffline",
            _ => t.Replace("-", string.Empty).Replace("_", string.Empty).Replace(" ", string.Empty)
        };
    }

    /// <summary>Live channel name for a platform (best-effort, for context variables).</summary>
    private string ChannelFor(string platform)
    {
        if (string.Equals(platform, "Twitch", StringComparison.OrdinalIgnoreCase))
        {
            return _twitchService.Channel ?? string.Empty;
        }
        if (string.Equals(platform, "Kick", StringComparison.OrdinalIgnoreCase))
        {
            return _kickService.Channel ?? string.Empty;
        }
        return string.Empty;
    }

    /// <summary>
    /// Platform for timer/manual executions: the trigger's own platform when
    /// it names one, else the first connected chat platform ("Twitch" default
    /// when nothing is connected — documented V1 fallback).
    /// </summary>
    private string ResolveTriggerPlatform(WorkflowTrigger trigger)
    {
        if (!string.IsNullOrWhiteSpace(trigger.Platform)
            && !string.Equals(trigger.Platform.Trim(), "Any", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(trigger.Platform.Trim(), "All", StringComparison.OrdinalIgnoreCase))
        {
            return trigger.Platform.Trim();
        }

        if (_twitchService.IsConnected)
        {
            return "Twitch";
        }
        if (_kickService.IsConnected)
        {
            return "Kick";
        }
        return "Twitch";
    }

    /// <summary>Builds an ignore-case variable dictionary from key/value pairs (values ToString'd).</summary>
    private static Dictionary<string, string> Vars(params (string Key, object? Value)[] fields)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in fields)
        {
            dict[key] = value?.ToString() ?? string.Empty;
        }
        return dict;
    }
}
