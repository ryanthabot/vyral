# YouTube Integration

## Overview
YouTube Live Chat integration via YouTube Data API v3 (HTTP polling, no WebSocket).
Handles OAuth token refresh, live broadcast discovery, chat send/receive, broadcast
info updates, and structured Super Chat / membership events.

## Source Files

### Interface
- **File:** `src/VyralBot.Integrations/YouTube/IYouTubeService.cs`
- **Namespace:** `VyralBot.Integrations.YouTube`
- **Properties:** `bool IsConnected`, `bool RequiresReauth`, `string? ReauthReason`, `string LiveChatState`, `string? Channel`, `string? BotUsername`
- **Methods:** `ConnectAsync(username, accessToken, channel)`, `ConnectAsync(username, accessToken, refreshToken, channel)`, `DisconnectAsync()`, `SendMessageAsync(message)`, `UpdateStreamInfoAsync(title, description)`
- **Registered:** singleton in `src/VyralBot.UI/App.xaml.cs` (`AddSingleton<IYouTubeService, YouTubeChatService>()`)

### Implementation: YouTubeChatService
- **File:** `src/VyralBot.Integrations/YouTube/YouTubeChatService.cs`
- **Class:** `YouTubeChatService : IYouTubeService, IDisposable`
- **Constructor params:** `ILogger<YouTubeChatService>`, `IDataService`, `IEventBus`, `IChatMessageStore?` (optional)
- Polls `liveChat/messages` on YouTube's recommended interval; discovers the active
  broadcast via `liveBroadcasts` (re-checking every 30s while off-air). Token is
  refreshed on 401 and proactively when close to expiry. Broadcast discovery
  retries exactly once after a refresh on 401/403, then fails cleanly (#95) —
  no unbounded refresh-retry recursion; discovery honours cancellation from
  the poll loop. One discovery round (the `active` query plus the
  all-broadcasts fallback) shares a single refresh budget (#170, #243): the
  budget is claimed only by a refresh that actually succeeds, so a
  persistently rejected token costs at most one successful refresh per round
  (the fallback query still runs with the possibly-refreshed token but does
  not refresh again after a success). A failed proactive refresh does not
  claim the budget — the reactive refresh+retry on 401/403 remains available
  — and a failed reactive refresh does not claim it either, leaving the
  fallback query its own reactive attempt; calls per round stay bounded (one
  broadcast attempt per query, plus a retry only after a successful refresh).
- Chat-message persistence is enqueue-only (#63, mirroring #61 for Twitch/Kick):
  `ProcessChatMessageAsync` `TryWrite`s to a bounded DropOldest channel (capacity
  1024) drained by one consumer task (started only when a store is supplied,
  cancelled on `Dispose` without waiting, with the shutdown CTS disposed
  once the consumer ends — immediately when there is no consumer — #115),
  so SQLite I/O never stalls the poll
  loop. `YoutubeChatEnabled` gating and the `LogWarning` fault template are
  preserved. The shared `HttpClient` is constructed with an explicit 15s
  `Timeout` (not the 100s default), bounding poll/send/refresh/discovery calls.
- **Poll interval adoption (#460):** `pollingIntervalMillis` is adopted via
  `ResolvePollingIntervalMs` only *after* the poll's items are processed, using
  `TryGetInt32` (missing/malformed values keep the previous interval, never throw
  and never drop the batch) and clamped to 1000–60000 ms (0 cannot hot-loop quota;
  negative cannot fault `Task.Delay`).

### Live chat message types → EventBus
| snippet.type | EventBus events | Notes |
|---|---|---|
| `textMessageEvent` | `YouTubeChatMessageEvent`, `ChatMessageReceivedEvent` | Stored in `IChatMessageStore` |
| `superChatEvent` | **`YouTubeSuperChatEvent`** + the two chat events | Synthetic chat text `💎 {user} super chatted {amount}! - {comment}` (mirrors Twitch cheer rendering) |
| `superStickerEvent` | **`YouTubeSuperChatEvent`** (`IsSuperSticker` = true) + the two chat events | Synthetic text `💎 {user} sent a Super Sticker {amount}!` |
| `newSponsorEvent` | `YouTubeMembershipEvent` + the two chat events | `💎 {user} became a member!` |
| `memberMilestoneChatEvent` | `YouTubeMembershipEvent` (`IsMilestone`) + the two chat events | Milestone level + comment |

Structured events are published inline (awaited, in arrival order — typed event
before the generic chat event) before the empty-message gate, the same pattern
for all special types (#33: no `Task.Run` wrapper around `PublishAsync`).

### YouTubeSuperChatEvent (YouTube's cheer equivalent)
- **File:** `src/VyralBot.Integrations/YouTube/Events/YouTubeSuperChatEvent.cs`
- **Properties:** `Username`, `UserId`, `AmountMicros` (long, millionths of `Currency`;
  1 cent = 10_000 micros), `AmountDisplayString` (e.g. "$5.00"), `Currency` (ISO code),
  `Message` (viewer comment, null for stickers), `IsSuperSticker`, `StickerDisplayText`,
  `CheeredAt`
- Consumers should mirror the Twitch cheer pipeline (`TwitchCheerEvent` handler in
  ChatViewModel): "Bits!"-style alert, `SaveEventStatisticAsync(platform, "Cheer", …)`
  for unified statistics charts, and `CurrencyService.AwardEventBonusAsync(username,
  platform, "cheer", bitsEquivalent)` with `bitsEquivalent = AmountMicros / 10_000`
  (1 bit ≈ 1 cent).
- **Workflow trigger:** `WorkflowTriggerService` subscribes this event and dispatches
  the canonical event key `superchat` (its OWN key, deliberately NOT `cheer` — that
  key already carries Twitch bits via the "bits" alias, so workflows can target
  Twitch bits or YouTube Super Chats precisely; authored "Super Chat"/"super_chat"
  spellings normalize onto it). Variables: `username`, `amount` (display string,
  e.g. "$5.00"), `message` (comment, sticker text for stickers). Event-sound row:
  `EventSound_YouTube_cheer` (ChatViewModel plays `PlayEventSoundAsync("cheer",
  "YouTube")`); `EventSound_YouTube_membership` is seeded for the membership handler.

### YouTubeMembershipEvent (Wave 7 workflow trigger)
- **Workflow trigger:** `WorkflowTriggerService` subscribes this event and
  dispatches the canonical event key `membership` — its OWN key, deliberately
  NOT `subscribe` (that key carries Twitch/Kick subs via the "sub" alias), so
  Twitch subs and YouTube memberships are separately targetable. Authored
  "Membership" normalizes via the separator strip; "YouTube Membership" /
  "yt_membership" and the API-style "sponsor"/"newSponsor" spellings alias
  onto it. Variables: `username`, `level` (mirrored as `tier` for parity with
  Twitch-sub conditions), `userId`, `isMilestone` (milestone renewals can be
  filtered with a Conditions guard like `{isMilestone} = false`). The flow
  editor's event-type combo offers `membership`.

## Command timer fan-out
`src/VyralBot.UI/Services/CommandTimerService.cs` injects `IYouTubeService` (the same
singleton Platforms connects) and sends scheduled timer messages to the connected
YouTube channel (`case "YouTube"` mirrors the Kick branch: skipped with a warning when
not connected; a not-live send throws, leaving `LastRunAt` unstamped so the timer
retries next tick). `TargetPlatform` "YouTube" also resolves `{channel}` for variable
replacement via `IYouTubeService.Channel`.

## Related docs
- `docs/features/chat-system.md` — unified chat pipeline
- `docs/features/event-system.md` — event vocabulary
