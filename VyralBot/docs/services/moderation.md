# Moderation System

## Overview
Two cooperating layers under `src/VyralBot.Core/Services/Moderation/`:

1. **Auto-moderation** (chat content filter) — `ChatModerationEngine` evaluates
   every incoming chat message against six detection rules (banned words, links,
   caps, emojis, repeated messages, ASCII art) with per-rule thresholds,
   exemptions and an escalation ladder; `ModerationActionService` executes the
   verdicts per platform with graceful degradation and persists every action.
2. **Mod commands** — `ModCommandEngine` runs the `!mod <action>` Discord mod
   channel command set gated by the `ModTiers` ladder (TrialMod → Admin), and
   `ModRoleService`/`IModTierResolver` resolve who holds which tier.

The Moderator dashboard (`ModeratorViewModel` + `ModeratorView`) edits both:
mod channel, mod roles, role→tier mapping, the action log, the Auto-Moderation
card and the mod_command workflows (visual Flow editor).

## Auto-moderation

### ChatModerationEngine (`ChatModerationEngine.cs`)
- **Hot path:** synchronous, no I/O; the only regex is a static compiled link
  detector; banned words / allowlists are precomputed `HashSet`/`List` caches
  rebuilt only when `ApplyRules` swaps the (frozen) rule snapshot; caps / emoji
  / ASCII-art checks are single linear char scans. Per-viewer state (repeat
  streaks + strikes) is a bounded dictionary (`MaxTrackedViewers = 5000`) with
  stale-sweep + wholesale-clear overflow handling, guarded by one lock held for
  O(1) work.
- **Process-wide instance:** `ChatModerationEngine.Shared` — the chat pipelines
  (ChatViewModel message handlers — wired in Wave 2: each platform handler calls
  `TryAutoModerateAsync` → `Evaluate` before display/processing and drops the
  message on a verdict; the generic handler drops already-moderated messages and
  evaluates only platforms without a dedicated handler, e.g. TikTok; own-account
  senders and Discord DMs are exempt), the
  Moderator dashboard and tests all see one rule set / escalation state. DI may
  construct separate instances for tests.
- **Rules** (priority order): BannedWords → Links → Caps → Emojis →
  RepeatedMessage → AsciiArt. Broadcaster is always exempt; per-rule exemptions
  for moderators / VIPs / subscribers; per-user exemption list.
- **Escalation:** per viewer per platform strike count with decay window
  (default 15 min); Delete/Warn upgrade to Timeout at `StrikesToTimeout`
  (doubling duration per extra strike), to Ban at `StrikesToBan`. One shared
  resolver (`ResolveLadderAction`, returning a `LadderAction`) answers for
  both rule violations and manual warns.
- **Manual-warning surface (Wave 16):** `RegisterManualWarning(username,
  platform, reason)` advances the SAME strike store/ladder as a rule strike
  (works with the master switch off — a mod decision, not a detection) and
  returns the ladder's answer for the new count; `GetStrikeCount(platform,
  username)` is the read-only decay-aware count.
- **Verdict:** `ModerationVerdict(Rule, Action, TimeoutSeconds, Reason, Strikes)`;
  `null` = clean.

### ModerationActionService (`ModerationActionService.cs`)
- `IModerationPlatformAdapter` — the per-platform seam (delete/timeout/ban/
  notice + capability flags). The composition root (`App.OnStartup`) registers
  four adapters: `TwitchModerationAdapter` (full), `DiscordModerationAdapter`
  (full), `KickModerationAdapter` (full) + `YouTubeModerationAdapter`
  (delete-only).
- `ExecuteAsync(message, verdict)` — degrades Ban → Timeout → Delete → Warn,
  Timeout → Delete → Warn; a platform with no adapter is logged-only. Never
  throws (per-call try/catch). Every action — executed, degraded or logged-only
  — is written via `IDataService.SaveModActionAsync` (actor `AutoMod`), so the
  log survives restarts and renders in the dashboard Action Log.
- `ModerationPlatformParity.Table` — the audit-truth for per-platform
  enforcement: **Twitch full** (Helix ban/timeout/delete via
  `ITwitchService.TimeoutUserAsync`/`BanUserAsync`/`DeleteMessageAsync`; the
  chat pipeline does not parse IRC message ids, so a Delete without one
  degrades to a 1s purge-timeout — timeouts purge the sender's messages);
  **Discord full** (ban/timeout by username, minute-granular; no delete-by-id
  API, so Delete verdicts degrade to warn); **Kick full** (Wave 9: Kick public
  API v1 via KickLib — `POST /v1/moderation/bans` for ban/timeout with the
  `moderation:ban` scope the wizard has always requested, and
  `DELETE /v1/channels/chat/messages/{id}` with `moderation:chat_message:manage`
  — that scope was added to the wizard in Wave 9, so tokens granted earlier
  403 on delete until the owner re-runs Kick setup once; all actions are
  id-based and the Pusher pipeline supplies numeric user ids + message ids);
  **YouTube delete-only** (Wave 9: `liveChatMessages.delete`, covered by the
  `youtube.force-ssl` scope the wizard already requests — the public Data API
  has NO chat ban/timeout endpoint, so Ban/Timeout verdicts degrade to a
  delete, then to a warning notice); **TikTok none** (no chat integration —
  verdicts logged only). The Moderator dashboard's parity card renders
  `ModerationPlatformParity.Snapshot` rows (the Table merged with live adapter
  registration), so it can never drift from the Table.

### ModerationRulesRepository (`ModerationRulesRepository.cs`)
Persists the `ModerationRuleSet` as JSON under config key
`Moderation.AutoModRules` (category `Moderation`, per-profile via
`IDataService`) and applies every load/save to the engine. Corrupt JSON falls
back to `ModerationRuleSet.CreateDefault()` (master switch OFF — opt-in).

### ModeratorViewModel Auto-Moderation card
The action service is configured with the profile `IDataService` + logging
ONCE at app startup (`App.OnStartup`) — never on page init (that would drop
its logger). `LoadAutoModConfigCommand` (page init) loads + applies the rules;
`SaveAutoModConfigCommand` normalizes + persists + applies; exemption toggles
are uniform across rules in the UI (config stores them per rule);
`TestAutoModMessageCommand` evaluates a sample message without executing
anything; `ResetAutoModEscalationCommand` clears all viewer state. The card's
text areas cover every engine list surface (Wave 7 audit): link allowlist,
banned words, **word allowlist** (words that never count as banned — editor
added in Wave 7, previously engine-configurable but not exposed) and exempt
users, one entry per line. The parity
card renders `ModerationPlatformParity.Snapshot` rows — platform name,
enforcement-level badge (Full / Notice-only / None) and a detail line — so the
display always mirrors the audit Table.

## Manual warnings (!warn family, Wave 16)

`WarningCommandService` (`IWarningCommandService`, see
[warning-command-service.md](warning-command-service.md)) runs the mod-only
`!warn <user> [reason]` / `!warnings <user>` / `!clearwarn <user>` chat
commands on every platform from the ChatViewModel command chain. Manual warns
feed the SAME escalation state as rule violations: the viewer's next violation
escalates through the normal pipeline, and a manual warn that itself tips onto
a Timeout/Ban rung fires that action immediately via
`ModerationActionService.ExecuteAsync` (never double-punished). Warning counts
are the engine's in-memory state — restarting the app clears them; the audit
rows (warn/clearwarn by the issuing mod, escalated actions by AutoMod) persist
in the ModActions log.

## Mod commands (!mod)

- `ModCommandEngine` — gates the configured Discord mod channel, resolves the
  caller tier, enforces `ModTiers`, executes built-ins (currency, giveaways,
  polls, assignmod, stream effects) and delegates kick/ban/mute/unban/timeout/
  unmute/purge/slowmode to the Discord command handler; unknown verbs fall
  through to `IModWorkflowInvoker` (custom `!mod` workflows). Every executed
  action is audited via `SaveModActionAsync`.
- **Mod-channel resolution — precedence** (`ModCommandEngine.ResolveModChannelIdAsync(dataService, botId)`,
  `ModCommandEngine.cs:101-120`, verified line-by-line; the provider is the async
  per-origin-bot `Func<string?, Task<string?>>`):
  1. **Configured `Mod.ChannelId` wins.** `GetConfigValueAsync("Mod.ChannelId")`
     is read first and a non-whitespace value is returned immediately — before
     the bot-id check — so the global config overrides every bot row and
     resolves even when no origin bot id is supplied.
  2. **Otherwise a missing origin bot id fails closed.** With the config
     null/empty/whitespace and `botId` null/empty/whitespace, resolution
     returns `null` (#126): there is no Primary fallback and no
     first-bot-with-a-`ModChannelId` fallback. That older
     config → primary bot → first non-empty bot chain was superseded by
     #126 — another bot's channel never authorizes this bot.
  3. **Otherwise the origin bot's own row only.** The `DiscordBots` row whose
     `Id` equals `botId` (ordinal) supplies its `ModChannelId` as stored
     (`null` when there is no such row or the column is unset); no other
     bot's row is consulted.

  A null/empty/whitespace result means "no mod channel": the engine is inert
  and returns silently (`HandleMessageAsync`, `ModCommandEngine.cs:243-247`),
  and a channel only counts as the mod channel when the trimmed ids match
  case-insensitively (`ModCommandEngine.cs:249-254`;
  `ModChannelFilter.cs:130-131`). Resolution happens exactly once per Discord
  message (issue #117): the App subscriber filter resolves it (for the
  message's origin bot), gates on it, and threads the result onto the forwarded
  `ModChannelMessage` (`ResolvedModChannelId` + `HasResolvedModChannelId`,
  where a supplied null/empty is authoritative "no mod channel");
  `HandleMessageAsync` consumes the threaded value verbatim and only calls
  the provider itself — exactly once, for the message's origin bot — for
  direct callers that supply none (`ModCommandEngine.cs:216-242`). There is
  no cache, so a config/bot change is picked up by the next message.
- **Per-origin-bot consumers** (same resolver, same precedence):
  - `!mod` — `App.xaml.cs` wires the provider as
    `botId => ModCommandEngine.ResolveModChannelIdAsync(data, botId)` and the
    subscriber filter (`ModChannelFilter.DecideAsync`) resolves for the
    message's origin bot, so a non-primary bot's mod channel carries its own
    `!mod` commands and Primary's (or any other bot's) channel never
    authorizes another bot's.
  - Plain stream-effect verbs (`!flashlights`, `.lightsoff`, …) — the router
    gate `ChatViewModel.IsStreamEffectChannelAsync` denies an empty channel
    and a missing origin bot id up front (fail closed, #126), then passes when
    `IConnectedChannelService.AcceptsStreamEffectCommandsAsync` accepts the
    channel **or** it is the origin bot's resolved mod channel via the same
    `ResolveModChannelIdAsync(data, botId)` (the `ChatViewModel` wrapper
    delegates to it and turns a fault into `null`, i.e. no pass).
- **Fail-closed outage behaviour** (never throws out of the subscriber path):
  a resolution fault (filter or provider) executes nothing. The App filter
  (`ModChannelFilter.DecideAsync`, issue #144 — command attempt = a
  token-boundary `!mod` or an anchored stream-effect verb,
  `ModChannelFilter.cs:68-83`) fails closed during an outage: ordinary
  chatter is dropped at the filter, and only `!mod`/streamfx attempts are
  forwarded fault-flagged down the engine fault reply path
  (`ModCommandEngine.cs:216-220`, provider leg `:227-237`), which logs it and
  answers `!mod` attempts with the generic "Something went wrong" reply in
  the origin channel through the origin bot (ordinary chatter gets no
  reply; a missing/throwing bot resolver degrades to a warning log).
  Plain stream-effect verbs get no engine fault reply (issue #168): they are
  owned by the router subscriber (`StreamEffectCommandRouter` via
  `ChatViewModel`), whose independent gate can succeed during a partial
  outage — an engine fault reply there would pair a ❌ failure with the
  router's ✨ "triggered" reply for the same message. The engine still
  executes nothing for plain verbs on the fault path. The same wrap covers
  `IConnectedChannelService.AcceptsCommandsAsync`: a throwing (or missing)
  service fails closed for command attempts (fault-flagged forward, no
  execution) and passes ordinary messages through instead of faulting the
  subscriber (`ModChannelFilter.cs:138-162`).
- `ModTiers` — cumulative ladder TrialMod ⊂ Mod ⊂ SeniorMod ⊂ Admin.
- `ModRoleService` — persisted `ModRoleAssignment` upsert + best-effort
  Discord role grant.
- `IModTierResolver` — explicit assignment vs highest Discord role→tier
  mapping, whichever ranks higher.

## Wiring status (Wave 16, 2026-11-07)
- Done: engine, action router + degradation, rule persistence, dashboard card
  (Wave 1); auto-mod evaluated on every platform in the ChatViewModel message
  handlers — Twitch/Kick/YouTube/Discord dedicated paths plus the generic
  handler for platforms without one (Wave 2); all four platform adapters
  registered at startup with Twitch upgraded to full Helix enforcement
  (timeout/ban/delete, delete-without-id → 1s purge-timeout) (Wave 3); Kick
  upgraded to full native enforcement via Kick API v1 (ban/timeout scope
  granted since launch, delete scope added to the wizard) and YouTube upgraded
  to delete-only via `liveChatMessages.delete` (Wave 9 — no public YouTube
  ban/timeout API exists, those verdicts degrade to delete); manual `!warn`
  family (WarningCommandService) wired into the ChatViewModel command chain,
  feeding manual warns into the same escalation ladder (Wave 16).
- Remaining seams: parse IRC message ids in the Twitch pipeline so Delete
  verdicts call `DELETE /helix/moderation/chat` directly; Kick delete needs a
  one-time re-auth for tokens granted before the
  `moderation:chat_message:manage` scope was requested; YouTube ban/timeout
  has no public API to enforce through; TikTok has no chat integration to
  enforce through.
