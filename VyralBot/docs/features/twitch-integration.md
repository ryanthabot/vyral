# Twitch Integration

## Overview
Custom Twitch integration using LightweightTwitchIrc (custom WebSocket IRC client) for chat and TwitchLib.EventSub.Websockets for EventSub event subscriptions. OAuth uses PKCE flow via TwitchOAuthService.

## Source Files

### ITwitchService Interface
- **File:** `src/VyralBot.Integrations/Twitch/ITwitchService.cs`
- **Namespace:** `VyralBot.Integrations.Twitch`
- **Properties:** `bool IsConnected`, `string? Channel`, `string? BotUsername`
- **Methods:**
  - `ConnectAsync(string username, string accessToken, string channel)`
  - `ConnectAsync(string username, string accessToken, string? refreshToken, string channel)`
  - `DisconnectAsync()`
  - `SendMessageAsync(string message)`
- **Helix moderation (Wave 3, used by auto-mod — see `services/moderation.md`):**
  `TimeoutUserAsync(username, duration, reason)` and
  `BanUserAsync(username, reason)` (POST `/helix/moderation/bans`, username
  resolved via `/helix/users`), `DeleteMessageAsync(messageId)`
  (DELETE `/helix/moderation/chat`), plus `ClearChatAsync` /
  `SetChatModeAsync` / `SetShieldModeAsync` / raid start-stop. All
  best-effort: return false, never throw.

### TwitchService (Implementation)
- **File:** `src/VyralBot.Integrations/Twitch/TwitchService.cs` (~418 lines)
- **Namespace:** `VyralBot.Integrations.Twitch`
- **Class:** `TwitchService : ITwitchService, IDisposable`
- **Constructor params:** `ILogger<TwitchService>`, `ILoggerFactory`, `IEventBus`, `TwitchOAuthService`, `IChatMessageStore?` (optional), `IDataService?` (optional), `ITwitchEventSubService?` (optional)
- **Private fields:** `LightweightTwitchIrc? _client`, `string? _channel/_botUsername/_accessToken/_refreshToken`, `bool _disposed/_intentionalDisconnect`, `CancellationTokenSource? _reconnectCts`, `int _reconnectLoopRunning` (single-flight guard, #107), `Platform? _platform`
- **ConnectAsync (4-param overload):**
  - Creates `LightweightTwitchIrc` instance
  - Wires up event handlers (Connected, Disconnected, AuthenticationFailed, MessageReceived)
  - Calls `_client.ConnectAsync()` then connects `ITwitchEventSubService` if available
- **Event handling:**
  - `OnConnected` — logging
  - `OnAuthenticationFailed` → `RefreshAndReconnectAsync()` (uses TwitchOAuthService to refresh); early-outs on intentional disconnect/disposed (#208)
  - `OnDisconnected` → `ReconnectAsync()` with exponential backoff (max 5 retries, up to 30 seconds); early-outs on intentional disconnect/disposed
  - Both paths are single-flight (#107) and run on a token captured before dispatch (#208) — see `services/twitch-service.md`; both loops also recheck cancellation/intentional-disconnect/disposed immediately before and after the token-less connect, so a disconnect landing during teardown or during the connect cannot resurrect the client (#303); a cancelled final reconnect attempt logs a cancelled outcome, not a failure (#323)
  - `OnMessageReceived` → publishes `TwitchChatMessageEvent` to EventBus, stores in `IChatMessageStore` (respects `TwitchChatEnabled` flag from Platform entity)

### LightweightTwitchIrc (Custom WebSocket IRC Client)
- **File:** `src/VyralBot.Integrations/Twitch/LightweightTwitchIrc.cs` (~377 lines)
- **Namespace:** `VyralBot.Integrations.Twitch`
- **Class:** `sealed class LightweightTwitchIrc : IDisposable`
- **Constructor:** `ILogger<LightweightTwitchIrc>`
- **WebSocket:** `System.Net.WebSockets.ClientWebSocket` to `wss://irc-ws.chat.twitch.tv:443`
- **Public properties:** `string Username`, `string Channel`, `bool IsConnected`
- **Public events:**
  - `MessageReceived` (`TwitchMessageEventArgs` — Username, Message, Channel, IsModerator, IsSubscriber, IsVip, IsBroadcaster, Badges dictionary)
  - `Connected`
  - `Disconnected`
  - `AuthenticationFailed`
- **Public methods:**
  - `ConnectAsync(string username, string oauthToken, string channel)` — sends PASS/NICK/CAP REQ (tags,commands)/JOIN, starts read + keepalive tasks
  - `SendMessageAsync(string message)` — sends PRIVMSG; throws `InvalidOperationException` on any send failure (#458) so callers never report a dropped message as sent. Keep-alive PING / PONG replies stay best-effort (logged, swallowed). All sends are serialized on a per-socket gate (`_sendGate`, #492) with a post-acquire openness recheck, so concurrent chat + protocol sends queue instead of racing the socket's single outstanding send. Both phases are bounded (#526): a 2s gate-wait bound drops the queued frame honestly without condemning the socket, and the holder's own send is bounded at 5s from gate acquisition — a fault/timeout there condemns/aborts the socket and queued senders behind it drop their frames at the recheck.
  - `Disconnect()` — cancels tasks, disposes
  - `Dispose()` — closes WebSocket gracefully
- **Internal:** `ReadMessagesAsync()` loop using `ArrayPool<byte>`, `ProcessIrcMessage()` parses IRC tags/badges/PRIVMSG, `KeepAliveAsync()` sends PING every 60 seconds

### ITwitchEventSubService Interface
- **File:** `src/VyralBot.Integrations/Twitch/ITwitchEventSubService.cs`
- **Namespace:** `VyralBot.Integrations.Twitch`
- **Methods:** `ConnectAsync(string clientId, string accessToken, string userId)`, `DisconnectAsync()`
- **Implements:** `IDisposable`

### TwitchEventSubService (Implementation)
- **File:** `src/VyralBot.Integrations/Twitch/TwitchEventSubService.cs` (~338 lines)
- **Namespace:** `VyralBot.Integrations.Twitch`
- **Class:** `TwitchEventSubService : ITwitchEventSubService`
- **Constructor params:** `ILogger<TwitchEventSubService>`, `IEventBus`, `IDataService`, `EventSubWebsocketClient` (from TwitchLib.EventSub.Websockets)
- **Private fields:** `TwitchAPI _twitchApi`, `bool _isConnected`, `string? _userId`, `string? _accessToken`
- **EventSub channel subscriptions (via `SubscribeToEventsAsync()`):**
  - `channel.follow` (v2)
  - `channel.subscribe` (v1)
  - `channel.subscription.message` (v1)
  - `channel.subscription.gift` (v1)
  - `channel.raid` (v1)
  - `channel.cheer` (v1)
  - `channel.channel_points_custom_reward_redemption.add` (v1, own try/catch — requires `channel:read:redemptions` scope)
- **Event handlers → EventBus:**
  - `OnChannelFollow` → `TwitchFollowEvent` (also updates `twitch-followercount` variable)
  - `OnChannelSubscribe` → `TwitchSubscribeEvent` (also updates `twitch-subscribercount` variable)
  - `OnChannelSubscriptionMessage` → `TwitchResubEvent`
  - `OnChannelSubscriptionGift` → `TwitchGiftSubEvent`
  - `OnChannelRaid` → `TwitchRaidEvent`
  - `OnChannelCheer` → `TwitchCheerEvent`
  - `OnChannelPointsCustomRewardRedemptionAdd` → `TwitchChannelPointsRedeemEvent` (dedicated redeem event only — never published as `ChatMessageReceivedEvent`; ChatViewModel handles alerts/auto-replies/stats under `Twitch`/`RewardRedeemed`)
- **Reconnection:** `OnWebsocketDisconnected` → `ReconnectAsync()` after 2-second delay
- **Fault containment (#44):** TwitchLib events are void delegates, so subscriptions are plain (non-async) lambdas routing every handler through the private `SafeHandleAsync` wrapper, which logs and swallows faults. An `async` lambda here would be async-void — a fault after an await (e.g. in `PublishAsync`) would escape to the SynchronizationContext unlogged.
- **Counter increments (#55, #112):** the `twitch-followercount` / `twitch-subscribercount` read-modify-write in `OnChannelFollow` / `OnChannelSubscribe` runs through `IncrementCounterAsync`, serialised on a single `SemaphoreSlim` gate held across the Get/Update awaits — handlers run concurrently as fire-and-forget, so without it simultaneous events read the same count and lose increments. Publishing stays outside the gate (each event still published exactly once); counter faults are caught/logged inside the helper as before. The gate is never disposed: `Dispose()` only flips a disposed flag (increments arriving afterwards log-and-skip; in-flight/queued increments complete), because disposing the semaphore while handlers are queued/holding would throw `ObjectDisposedException` from `WaitAsync`/`Release()` and strand queued waiters forever. The gate never accesses `AvailableWaitHandle`, so it owns no unmanaged handle.

### TwitchOAuthService
- **File:** `src/VyralBot.Integrations/Twitch/TwitchOAuthService.cs`
- **Namespace:** `VyralBot.Integrations.Twitch`
- **Class:** `TwitchOAuthService`
- **Constructor params:** `ILogger<TwitchOAuthService>`, `IDataService`, `IProfileService`
- **Uses PKCE OAuth flow**
- **Key methods:**
  - `AuthenticateAsync()` — full OAuth PKCE flow
  - `RefreshTokenAsync(string refreshToken)` — refreshes expired tokens
  - Token validation and storage

### Twitch Events (defined in Integrations project)
- **File:** `src/VyralBot.Integrations/Twitch/Events/` (one file per event)
- All extend `EventBase` (which implements `IEvent`)
- Events:
  - `TwitchChatMessageEvent` — Username, Message, Channel, IsModerator, IsSubscriber, IsVip, IsBroadcaster, Badges
  - `TwitchFollowEvent` — Username, UserId
  - `TwitchSubscribeEvent` — Username, Tier, IsGift
  - `TwitchResubEvent` — Username, Tier, Months, Message
  - `TwitchGiftSubEvent` — GifterUsername, RecipientUsername, Tier, Total
  - `TwitchRaidEvent` — FromUsername, ViewerCount
  - `TwitchCheerEvent` — Username, Bits, Message
  - `TwitchChannelPointsRedeemEvent` — Username, RewardTitle, RewardId, UserInput, Status

### Connection UI
- **PlatformsViewModel** handles Twitch connection in `src/VyralBot.UI/ViewModels/PlatformsViewModel.cs`
  - Injects `ITwitchService`, `TwitchOAuthService`, `TwitchWebSetupViewModel`
  - `TwitchWebSetupViewModel` manages the OAuth browser flow

## Architecture
```
LightweightTwitchIrc (Custom WebSocket)  ──→  wss://irc-ws.chat.twitch.tv
  └── PRIVMSG parsing, badges, IRC tags
        ↓
TwitchService (ITwitchService impl)
  ├── Creates/manages LightweightTwitchIrc instance
  ├── Auto-reconnect with exponential backoff
  ├── Auth refresh via TwitchOAuthService
  ├── Publishes TwitchChatMessageEvent to EventBus
  └── Stores messages in IChatMessageStore

TwitchLib.EventSub.Websockets (NuGet)
        ↓
TwitchEventSubService (ITwitchEventSubService impl)
  ├── Subscribes to 6 EventSub event types
  ├── Publishes typed events to EventBus
  └── Auto-reconnect on disconnect

TwitchOAuthService
  └── PKCE OAuth flow, token refresh
```
