# Kick Chat Service

## Overview
KickLib-based chat service implementing `IKickService`. Manages WebSocket chat connection and REST API access to Kick via the KickLib NuGet package.

## Source Files

### IKickService Interface
- **File:** `src/VyralBot.Integrations/Kick/IKickService.cs`
- **Namespace:** `VyralBot.Integrations.Kick`
- **Properties:** `bool IsConnected`, `string? Channel`, `string? BotUsername`
- **Methods:**
  - `ConnectAsync(string username, string accessToken, string channelName, int broadcasterUserId)`
  - `DisconnectAsync()`
  - `SendMessageAsync(string message)`
  - `TimeoutUserAsync(string userId, TimeSpan duration, string reason)` → `Task<bool>` — Kick API v1 `POST /v1/moderation/bans` (temporary), scope `moderation:ban`; durations round up to whole minutes (Kick is minute-granular, 1 min to 7 days)
  - `BanUserAsync(string userId, string reason)` → `Task<bool>` — Kick API v1 `POST /v1/moderation/bans` (permanent), scope `moderation:ban`
  - `DeleteMessageAsync(string messageId)` → `Task<bool>` — Kick API v1 `DELETE /v1/channels/chat/messages/{id}`, scope `moderation:chat_message:manage` (tokens granted before Wave 9 need one re-auth)

### KickLibChatService Implementation
- **File:** `src/VyralBot.Integrations/Kick/KickLibChatService.cs` (~574 lines)
- **Namespace:** `VyralBot.Integrations.Kick`
- **Class:** `KickLibChatService : IKickService, IDisposable`
- **Constructor:** `ILogger<KickLibChatService>`, `IDataService`, `IEventBus`, `IChatMessageStore?` (optional)
- **KickLib dependencies:** `IKickClient` (WebSocket), `IKickApi` (REST)
- **Private fields:**
  - `IKickClient _kickClient`, `IKickApi _kickApi`
  - `Platform? _platform`, `int _chatroomId`, `int _channelId`, `int _subscribedChatroomId` (currently-listened chatroom, 0 = none)
  - `string? _currentChannel`, `string? _botUsername`, `bool _disposed`, `volatile bool _disconnectRequested` (set by `DisconnectAsync`/`Dispose`, cleared by `ConnectAsync` — while set, transport callbacks are dropped and no `Connected=true` is published, #527)
- **Public methods:**
  - `ConnectAsync(string username, string accessToken, string channelName, int broadcasterUserId)` — creates KickClient/KickApi, subscribes events, joins chatroom
  - `ConnectAsync(string username, string accessToken, string? refreshToken, string channelName, int broadcasterUserId)` — overload with refresh token
  - `DisconnectAsync()` — disconnects the Pusher transport **unconditionally** (#527): never gate on `_kickClient.IsConnected`, which is `State==Connected` only and is therefore false during a Pusher auto-reconnect wait (`WaitingToReconnect`/`Connecting`) while the reconnect loop is still armed — gating there let the socket resurrect and chat keep processing after a user disconnect. Pusher's own `DisconnectAsync` no-ops only with no connection/`State==Disconnected` and otherwise tears the connection down so the pending reconnect stays dead. `Dispose()` disconnects the same way.
  - `SendMessageAsync(string message)` — sends via KickApi
  - `TimeoutUserAsync/BanUserAsync/DeleteMessageAsync` (Wave 9) — best-effort moderation via `KickApi.Moderation` / `KickApi.Chat` (never throw, return false + log on failure); shared `EnsureFreshAccessTokenAsync` refreshes expiring tokens first, reasons truncate to 100 chars
  - `Dispose()` — unsubscribes events, disconnects
- **Chat-store writes (since #54):** `SafeStoreAsync` is a non-blocking TryWrite enqueue onto a bounded (1024) DropOldest channel drained serially, in arrival order, by one background consumer task (`StoreWritesLoopAsync`, started only when an `IChatMessageStore` is present); store faults are caught and logged by the consumer. `Dispose()` completes the queue and cancels the consumer without waiting for it, and disposes the shutdown CTS (`_storeShutdownCts`) — immediately with no consumer, otherwise on consumer completion without waiting — exactly once on every dispose path, including faulted exits (#156, mirroring the #115 YouTube fix).
- **Connection-state publishing (since #529):** all four sites — manual `ConnectInternalAsync`/`DisconnectAsync` and the Pusher `OnConnected`/`OnDisconnected` auto-reconnect callbacks — route through `SetConnectionState(bool)` (mirroring `DiscordService`), which publishes `PlatformConnectionChangedEvent` (Platform "Kick", Channel/BotUsername from the manual-connect fields) only on a real transition (tri-state `_publishedConnectionState`: -1 never published, so a first manual disconnect still publishes false as before). `DisconnectAsync` sets `_intentionalDisconnect`, suppressing a racing Pusher reconnect until the next manual connect clears it, so an intentional disconnect cannot flap back to Connected.
- **Chatroom switching (since #530):** KickLib's Pusher client re-subscribes every channel still in its dictionary on every Connected transition, and only `StopListeningToChatRoomAsync` removes one. The service therefore tracks the currently subscribed chatroom (`_subscribedChatroomId`): connecting with a different chatroom id unsubscribes the previous room before listening to the new one, and `DisconnectAsync()` unsubscribes the current room while still connected (a same-room reconnect does neither — no churn). Unsubscribe failures are logged by `StopListeningToChatRoomSafeAsync` and never block leaving/joining a room.
- **Follower-count writes (since #64):** `OnFollowersUpdated` is a non-blocking TryWrite enqueue onto a capacity-1 DropOldest channel drained serially by one background consumer (`FollowerCountWritesLoopAsync`); the count is a gauge, so a still-pending older count is coalesced away when a newer one arrives and the persisted `kick-followercount` always converges to the latest value (never a per-event `Task.Run` racing the row). Write faults are caught and logged by the consumer; `Dispose()` completes the queue and cancels the consumer without waiting for it, and disposes the shutdown CTS (`_followerCountShutdownCts`) the same way (exactly once, on every dispose path) (#156).

### Event Handler Mappings
| KickLib Event | Handler | EventBus Event Published |
|---|---|---|
| `OnChatMessage` | Parses message (includes raw Pusher `MessageId` since Wave 9 — the auto-mod delete path needs it) | `KickChatMessageEvent` + IChatMessageStore |
| `OnSubscription` | Sub notification (cross-transport dedup via `KickEventRouting.TryBeginEvent("sub:{user}")` since Wave 10 — skips if the webhook processor already published it) | `KickSubscribeEvent` + chat message |
| `OnGiftedSubscription` | Gift sub notif (dedup key `giftsub:{gifter}` since Wave 10) | `KickGiftSubEvent` + chat message |
| `OnFollowersUpdated` | Follower count | `KickFollowEvent` + updates variable (suppressed while `KickEventRouting.WebhookFollowsActive` — webhooks carry the real username) |
| `OnRewardRedeemed` | Reward redemption | `KickRewardRedeemedEvent` |
| `OnKicksGifted` | Kicks gifted | `KickKicksGiftedEvent` |
| `OnStreamStatusChanged` | Stream go-live | Chat message only |
| `OnStreamHost` | Host event | Chat message only |
| `OnUserBanned/Unbanned` | Moderation | Logging only |
| `OnMessageDeleted` | Message deleted | Logging only |
| `OnConnected/Disconnected` | Connection | `PlatformConnectionChangedEvent` (Connected=true/false) since #529 — see connection-state bullet below |

## All Files
| File | Description |
|------|-------------|
| `src/VyralBot.Integrations/Kick/IKickService.cs` | Interface |
| `src/VyralBot.Integrations/Kick/KickLibChatService.cs` | Implementation (574 lines) |
| `src/VyralBot.Integrations/Kick/Events/` | 8 event record files |
