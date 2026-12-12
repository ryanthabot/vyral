# Discord Bot Runtime (gateway, multi-bot manager)

Files: `VyralBot.Integrations/Discord/DiscordService.cs` (one gateway session),
`VyralBot.Integrations/Discord/DiscordBotManager.cs` (N sessions + persistence),
`Events/DiscordChatMessageEvent.cs`, `Events/DiscordMemberJoinedEvent.cs`,
`Events/DiscordBoostEvent.cs`. UI: `DiscordBotsViewModel` (list),
`DiscordBotDetailViewModel` (per-bot dashboard).

## Gateway session (DiscordService)

- Client: `DiscordSocketClient` with intents `Guilds | GuildMessages |
  MessageContent | DirectMessages` (MessageContent is required for text
  commands). Heartbeat, session resume, auto-reconnect with backoff and REST
  rate-limit buckets are handled by Discord.Net.
- `ConnectAsync(token)` is guarded by a per-service connection lock and a
  process-wide `LiveTokenSessions` registry: at most ONE gateway per token
  across every service instance (a second IDENTIFY kills the older session
  with close 4003).
- `DisconnectAsync` unhooks all handlers before stop/logout; the stopped client
  is parked and disposed lazily on the next connect or `Dispose`.
- `ConnectionStateChanged` (raised from `SetConnectionState`, defensively)
  fires on initial connect, every auto-reconnect and every drop. The bot
  manager subscribes while the service is running and fans out `BotsChanged`
  so open UI re-reads the live `IsConnected` flag — the bots list stays
  truthful after network blips and permanent session loss. The persisted row
  Status is NOT rewritten on flaps (it is the next launch's auto-restore hint).
- Identity: `BotIdentityDetected` (username/application id/avatar from READY)
  is persisted by the manager onto the bot's `DiscordBots` row.
- Token validation: `ValidateTokenAsync` checks the bot token with a direct
  REST `GET /users/@me` (not Discord.Net login state). On rejection it logs
  the HTTP status code plus the **scrubbed** reason phrase
  (`ReasonPhraseScrubber.Scrub(response.ReasonPhrase)`, issue #189) — the raw
  server-supplied phrase is never logged. See
  [reason-phrase-scrubber.md](reason-phrase-scrubber.md).

## Multi-bot manager (DiscordBotManager)

- One `DiscordService` per `DiscordBots` row; `_running` dictionary guarded by
  a lock, all start/stop serialized by an operation gate. One bot's failure
  never touches the others (`StopAllAsync` wraps each stop in try/catch).
- `StartBotAsync`: refuses duplicate tokens across bots; evicts a stale entry
  for the SAME bot and — when that entry may still be auto-reconnecting —
  fully shuts it down first (Disconnect + Dispose) so no orphaned gateway
  keeps the token's live-session slot; adoption path claims the legacy
  wizard singleton's session instead of opening a second one.
- `RemoveBotAsync` (removing a bot from the Discord Bots page) also deletes
  the bot's SCOPED data so no orphans linger: Command rows pinned to the bot
  (`Commands.BotId`), command timers pinned to it, its Discord role→mod-tier
  mappings, its monitored connected channels and its per-bot Configs rows
  (`DiscordBot.{botId}.Integrations` / `.DisabledBuiltIns` /
  `.WelcomeSettings`, removed via
  `IDataService.DeleteConfigValueAsync`). Each group is best-effort
  (a failing group is logged and never blocks the removal).
- Tokens live in the per-profile SQLite DB (`DiscordBots.Token`, legacy
  `Platform` row `Name="Discord"`), stored DPAPI-wrapped at rest by
  `DapperDataService`/`SecretProtector` (`"v1:"` envelope; plaintext rows are
  unwrapped on read as-is and re-wrapped on next save), masked in UI
  (PasswordBox) and never logged; error paths surface `ex.Message` only (no
  token material).
- Home/"primary" connection is funneled through `AdoptPlatformTokenAsync`
  (single gateway per token across legacy and manager worlds).

## Message pipeline

`MessageReceived` → self/system filtered → `DiscordChatMessageEvent` (carries
`BotId` for reply routing) + generic `ChatMessageReceivedEvent` → EventBus →
`ChatViewModel.OnDiscordChatMessageReceivedAsync` (unified chat, DM routing,
`DiscordFilterEnabled` filter). Listening is NOT restricted to the selected
channel: the selected channel is the SEND target only (`SendMessageAsync`,
used by announcements); `AssignedChannelIds` gates currency earning only.

- **Chat persistence (since #90):** `OnMessageReceivedAsync` enqueues via
  `SafeStoreAsync` — a non-blocking TryWrite onto a bounded (1024) DropOldest
  channel drained serially, in arrival order, by one background consumer
  (`StoreWritesLoopAsync`, started only when an `IChatMessageStore` is
  present; `DiscordBotManager` passes the DI store to every managed bot and
  the DI singleton `DiscordService` receives it directly). Mirrors
  Twitch/Kick (#54/#61) and YouTube (#63). Store faults are caught and logged
  at Warning by the consumer (`Failed to persist Discord chat message from
  {Username}` — the template the old inline ChatViewModel write used) and
  never fault the gateway handler or the loop; under sustained overload the
  oldest pending write is dropped. `ChatViewModel` no longer awaits the
  store before the UI add. `Dispose()` completes the queue and cancels the
  consumer without waiting for it, then disposes the shutdown CTS exactly
  once — immediately when no consumer is running, otherwise on the
  consumer's completion (success/fault/cancel) so disposal cannot surface
  `ObjectDisposedException` in the loop; a gated in-flight write still
  cannot hang shutdown (#185, mirroring YouTube #115). Storage is
  unconditional for published
  user messages (self/system/bot-authored messages are already filtered in
  the service); the view model's `DiscordFilterEnabled`/auto-mod/stream-effect
  handling controls display and consumption, not storage — mirroring Twitch.

## Direct messages (DM subsystem)

DM plumbing spans `DiscordService` (send APIs + channel cache),
`ChatViewModel` (inbox/thread UI state), `DmConversation` (UI model) and the
per-profile SQLite table `DiscordDmMessages` (`DapperDataService`).

- **REAL DISCORD CONSTRAINT (why a DM send can 403):** bots have no friend
  relationships. A bot can only DM a user who shares a MUTUAL GUILD with it,
  AND whose per-guild privacy toggle "Allow direct messages from server
  members" is enabled. Either failing produces HTTP 403 / Discord code 50007
  "Cannot send messages to this user" — surfaced in Vyral as a red in-thread
  "Couldn't deliver" system note, never a silent drop. Users DM-ing the bot
  first is the reliable path: the reply reuses the channel the message
  arrived on.
- **Receive:** `MessageReceived` detects `IDMChannel` (channel name forced to
  `DirectMessage`), registers the LIVE channel object in
  `_knownDmChannels[channelId] = (channel, authorUserId)` (Discord.Net's
  `GetChannel` lookup misses DM channels — they are not guild-cached), then
  publishes `DiscordChatMessageEvent` with `Channel="DirectMessage"` and no
  `GuildName`. `ChatViewModel.RouteDiscordDmToConversation` dedupes by
  `MessageId`, moves the conversation to the top of the inbox, persists an
  `Incoming` row, bumps `UnreadCount` (unless the thread is open) and caps
  the in-memory thread at 500 lines.
- **Send (UI reply):** `SendDmReplyCoreAsync` walks a fallback chain —
  (1) `SendDmToChannelAsync(conversation.ChannelId)`, (2)
  `SendDmToUserAsync(conversation.UserId)`, (3) `SendDmAsync(username)` —
  so a cleared cache, closed DM channel or restart cannot strand a reply.
  On success an outgoing echo is appended (same 500 cap) and an `Outgoing`
  row is persisted; on failure `InsertDmDeliveryFailureAsync` shows the
  Discord error in the thread.
- **`_knownDmChannels` lifecycle:** entries are created on receive,
  `OpenDmByUserIdAsync` and `SendDmToUserAsync`; cleared on manual
  `DisconnectAsync` (channel objects are session-scoped — stale ones would
  throw on a stopped client). Discord.Net auto-reconnects keep the same
  client, so entries survive resumes. `SendDmToChannelAsync` validates the
  payload BEFORE using the cache and EVICTS a cached channel whose send
  failed (capturing its recipient id first) so the next attempt recreates
  the DM channel from the recipient instead of retrying a dead object.
- **Persistence:** `DiscordDmMessages` (Id, BotId, BotUsername, ChannelId,
  Username, UserId, Direction, Content, Timestamp; indexed Username+Time).
  Inbox rows come from `GetDiscordDmConversationsAsync` (`GROUP BY Username
  COLLATE NOCASE ORDER BY MAX(Timestamp) DESC` — latest-first); thread loads
  (`GetDiscordDmHistoryAsync`) are capped at the 500 newest rows to match the
  UI cap; `SearchDiscordDmMessagesAsync` caps at 100; `ClearDiscordDmHistoryAsync`
  clears one conversation (null = all).
- **Hygiene / spam safety:** there is no local block list — Discord-side
  blocks or closed DMs surface as the in-thread delivery failure above.
  Automated DM hint replies are throttled to one per user per 5 minutes
  (`DmHintThrottle`); the DM-origin map is capped at 200 entries; routing
  dedupe is keyed by Discord message id.

## Workflow interactions (slash commands & vyralwf components)

`SlashCommandExecuted` / component handlers (`HandleWorkflowSlashInvocationAsync`,
`HandleWorkflowComponentInteractionAsync`) own the interaction respond path:

- **Defer at entry:** `DeferInteractionAsync(interaction, label)` acknowledges
  EVERY workflow interaction with an ephemeral defer ("thinking…") BEFORE the
  engine runs, so flows slower than Discord's 3-second window (HTTP, wait,
  loop nodes) never show "interaction failed". A lost ack is logged at debug
  and swallowed.
- **Ephemeral replies:** `RespondEphemeralAsync(interaction, message)`
  (exposed to the engine as the `Respond` delegate on
  `DiscordSlashInvocation`/`DiscordComponentInteraction`, mapped to `Reply` on
  the engine records) sends `RespondAsync` when unacknowledged, else an
  ephemeral `FollowupAsync` — both with `MessageFlags.Ephemeral` (invoker-only
  visibility). Denials, cooldown notices and the end-of-run completion followup
  all go through it.
- **send_message "Ephemeral" param:** `SendMessageNode` honors the block's
  optional `Ephemeral` bool on slash/component-triggered runs by replying
  through that ephemeral interaction path instead of a channel send; the flag
  is silently ignored for normal channel sends, Buttons/Menu messages,
  platform overrides and non-Discord platforms (see BlockCatalog).
- **Invoker identity seeding (issue #87):** both handlers populate `UserId`,
  `ChannelId` and `RoleNames` on the invocation records (`ExtractWorkflowRoleNames`:
  guild role names by RoleId lookup, excluding @everyone, plus synthesized
  `moderator`/`broadcaster` badges from ManageMessages / owner+Administrator —
  the same synthesis the text path uses; DMs seed an empty list). The bridge
  copies all three to the engine records (null `RoleNames` stays null =
  unseeded), and `WorkflowTriggerService` seeds `{userId}`/`{userRoles}` +
  `userRolesSeeded` from them. `{userRoles}` uses the delimiter-safe
  `UserRolesCodec` encoding (issue #127: commas/backslashes inside role
  names are backslash-escaped), and every permission consumer — permission
  option, role conditions, moderator derivations, the AllowedChannels
  bypass — matches on exactly decoded names, never fragments. The generic
  Comparison `collection_contains` also splits via codec decode (issue
  #146), while `contains` remains a documented raw substring test on the
  encoded string. Pipeline-seeded identity variables (`userRoles`,
  `userRolesSeeded`, `isModerator`, `isBot`) cannot be overridden by
  extra-supplied variables (slash option values), and the Moderator
  permission check evaluates seeded/fail-closed state before consulting
  any `isModerator` variable (#146). The seeded base variables
  (`username`, `platform`, `channel`, `message`) and a seeded `userId`
  get the same protection (#174) — slash option values colliding with
  them are ignored, while an unseeded `userId` may still be supplied by
  the trusted platform-event dispatch. `BuiltinCommandNode` derives its
  moderator flag with the same ordering (#174): seeded roles only,
  unseeded Discord fail-closed, `isModerator` variable honored only on
  the legacy unseeded non-Discord path. The generic
  `ChatMessageReceivedEvent.RoleNames` carries the same list for Discord text
  commands, merged with the badge names in `ChatViewModel` (which also now
  passes `evt.UserId` and `evt.ChannelId` into `TryHandleCommand`).

## Guild member events (joins & boosts)

`UserJoined` (GUILD_MEMBER_ADD) publishes `DiscordMemberJoinedEvent`;
`GuildMemberUpdated` publishes `DiscordBoostEvent` ONLY on an observed
`PremiumSince` null → value transition (a boost started).

- **Dedup:** joins are deduped per (guild, user) inside a 10-minute window
  (`_recentMemberJoins`, pruned past 512 entries), so reconnect-handshake
  replays never double-fire. Boosts use `_premiumSinceByMember` (last seen
  PremiumSince per member): a KNOWN null → value transition publishes, an
  unknown prior (first sight of a member — e.g. a reconnect snapshot of an
  existing booster) is recorded silently and never published. Both maps are
  cleared on manual disconnect but survive Discord.Net auto-reconnects.
- **Publishing** mirrors the chat pipeline via the private
  `SafePublishAsync(evt, eventName)` helper (#60): the async gateway handlers
  await it, so typed-before-generic arrival order is preserved with no
  `Task.Run` wrapper (#33 — the DropOldest channel write inside it is
  non-blocking and synchronous in the normal path); the helper awaits
  `IEventBus.PublishAsync` in a try/catch that logs and swallows failures, so
  a publish fault can never break the gateway handler. Events carry `BotId`
  tagging as before.
- **INTENT GATE:** GUILD_MEMBER_ADD / GUILD_MEMBER_UPDATE are only delivered
  with the privileged `GatewayIntents.GuildMembers`, which is deliberately
  NOT requested in `CreateClient` — requesting it without the "Server Members
  Intent" toggle in the Discord Developer Portal gets the IDENTIFY rejected
  (close 4014) and kills ALL connectivity. Handlers are wired regardless:
  enable the portal toggle, then add the intent flag; no other code change.
- **Consumers:** `WorkflowTriggerService` dispatches workflow event triggers
  `discordmemberjoined` / `discordboost` (aliases "join", "memberjoined",
  "boost", "serverboost", ...). Alerts/stats are NOT wired yet — they live in
  `ChatViewModel` (see `OnTwitchFollowAsync` for the pattern to mirror).

## Welcome + auto-role on member join (per bot)

`DiscordBotManager` subscribes ONCE to `DiscordMemberJoinedEvent` (registered
fire-and-forget in its constructor, unsubscribed in `Dispose`) and dispatches
per bot — the owning `DiscordService` tags every join with its `BotId`.

- **Settings** (`DiscordBotWelcomeSettings`, Configs key
  `DiscordBot.{botId}.WelcomeSettings`, JSON PascalCase like the sibling
  per-bot keys): `Enabled`, `GuildId`, `ChannelId`, `Message`, `AutoRoleId`.
  `GuildId` is the guild the channel/role were picked from — joins of any
  OTHER guild are ignored (snowflake ids are guild-scoped). Manager API:
  `GetWelcomeSettingsAsync` (never null; malformed rows fall back to defaults)
  / `SaveWelcomeSettingsAsync`; removed with the bot by `RemoveBotAsync`.
- **Handler** (`OnDiscordMemberJoinedAsync`): loads the settings FRESH on
  every join (no cache — detail-page saves apply to the very next join), then,
  when enabled and the guild matches, (1) sends
  `DiscordBotWelcomeSettings.FormatMessage(message, ...)` to the channel via
  the bot's own `SendToChannelAsync` and (2) grants the role via
  `GrantRoleAsync(guildId, userId, roleId)` (the same API the mod command
  engine uses). Template variables: `{user}` (mention, plain-name fallback),
  `{username}`, `{server}`. The two halves are independent try/catch — one
  failing logs at info and never blocks the other, and the whole handler is
  wrapped so the bus pipeline can never crash.
- **UI:** the Welcome & Auto-Role card on the bot detail page
  (`DiscordBotDetailViewModel.LoadWelcomeAsync`/`SaveWelcomeSettingsAsync`)
  builds channel + role pickers from the bot's FIRST guild (same first-guild
  convention as the mod role tiers; @everyone and managed roles skipped) and
  offers "(none)" entries to clear a pick.
- **Intent gate applies:** joins (and therefore this feature) only arrive with
  the privileged GuildMembers intent (see above).

## Per-bot ALLOWED CHANNELS (command permissions)

`DiscordBot.{botId}.AllowedChannels` (Configs key, plain JSON string array —
the same shape as `DiscordBot.{botId}.DisabledBuiltIns`) holds the snowflake
ids of the channels a bot answers commands in.

- **UI:** the Command channels card on the bot detail page
  (`DiscordBotDetailViewModel.LoadChannelFeaturesAsync`/`SaveAllowedChannelsAsync`)
  — a checkbox list of the bot's first guild's text channels, persisted through
  `IDiscordBotManager.SaveAllowedChannelsAsync`. Empty list = every channel
  allowed (legacy behavior until channels are picked).
- **Enforcement:** `CommandService.ExecuteAsync` (Core) — where every unified
  command is matched. After the per-bot `BotId` scope check it reads the key
  live through a 30-second TTL cache (`IsDiscordChannelAllowedAsync`) and
  returns null when the triggering channel is not on the list. The channel id
  flows in on `CommandContext.DiscordChannelId` (set from
  `ChatMessageReceivedEvent.ChannelId`). Moderators/broadcasters bypass the
  check, and the built-in `!mod` family routes through `IDiscordCommandHandler`
  (`ChatViewModel.TryHandleDiscordModCommandAsync`) — a separate path the
  allowlist never gates, so mod commands always work for mods.
  **Workflow commands are gated too (issue #87):** `WorkflowTriggerService`
  applies the same list (its own 30-second TTL cache over the same Configs
  key, parsed via `DiscordBotAllowedChannels`) to Discord text commands
  (silent skip, like the other option blocks), slash commands and component
  interactions (ephemeral denial). The mod bypass uses the seeded
  moderator/broadcaster role names; a null/unknown channel id does not pass
  a restricted list, and a Configs read failure denies Discord bot-scoped
  workflow commands (fail-closed) rather than letting them through.
- **Model:** `DiscordBotAllowedChannels` (Integrations) owns the key/JSON
  helpers; Core cannot reference Integrations, so `CommandService` parses the
  same JSON inline (the `DisabledBuiltIns` precedent).
- **Cleanup:** removed with the bot by `RemoveBotAsync` →
  `CleanupBotScopedDataAsync` (per-bot Configs keys).

## Scheduled messages (per-bot recurring announcements)

`DiscordBot.{botId}.ScheduledMessages` (Configs key, JSON list of
`DiscordBotScheduledMessage`: `Id`, `Enabled`, `ChannelId`, `IntervalMinutes`
5..1440, `Message`, `NextRunUtc`). Bounded at 25 entries per bot
(`MaxPerBot`).

- **Timer:** ONE manager-wide `System.Threading.Timer` in
  `DiscordBotManager` (created in the constructor, disposed in `Dispose`)
  ticks every 30 seconds as a self-rearming one-shot —
  `RunScheduledMessagesTickAsync` overlap-guards with an
  `Interlocked` flag and re-arms in its `finally`, so ticks never stack.
- **Evaluation:** each tick snapshots the running bot ids, loads each bot's
  schedules fresh (detail-page saves apply to the very next tick) and, per due
  entry, sends `FormatMessage` text (`{time}`/`{date}`, local culture) through
  the bot's own `SendToChannelAsync`, then persists the moved next-run clocks
  once per bot per tick. A due entry fires ONCE and resets a full interval out
  — ticks missed while the bot/app was offline are never caught up. A freshly
  saved entry (`NextRunUtc` null) schedules its first run one interval out.
  Entries fire only while their bot is connected; every failure is logged at
  info and never blocks the other bots or entries.
- **UI:** the Scheduled messages card on the bot detail page (add/edit/remove
  rows + SAVE through `IDiscordBotManager.SaveScheduledMessagesAsync`, which
  bounds the list and nulls every `NextRunUtc` so saving restarts the cycle).
- **Cleanup:** key removed with the bot by `CleanupBotScopedDataAsync`; timer
  disposed first in `DiscordBotManager.Dispose`.

## Lifecycle at app level

- Launch auto-start: `MainViewModel.AutoStartDiscordBotsAsync` (Platform row
  flag + per-bot `AutoStart`), one-shot guarded, master toggle
  `Startup.DiscordBots.AutoConnect`.
- Shutdown: `App.OnExit` calls `StopAllAsync` (6s budget, shutdown watchdog
  force-kills); DI disposal then runs `DiscordBotManager.Dispose` which
  disposes every remaining non-legacy service — zero orphan sessions.
