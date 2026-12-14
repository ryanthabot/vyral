# Twitch Chat Service

## Overview
Twitch chat integration using a custom WebSocket IRC client (`LightweightTwitchIrc`). Includes auto-reconnect with exponential backoff and token refresh via `TwitchOAuthService`.

## Source Files

### ITwitchService Interface
- **File:** `src/VyralBot.Integrations/Twitch/ITwitchService.cs`
- **Namespace:** `VyralBot.Integrations.Twitch`
- **Properties:** `bool IsConnected`, `string? Channel`, `string? BotUsername`
- **Methods:**
  - `ConnectAsync(string username, string accessToken, string channel)`
  - `ConnectAsync(string username, string accessToken, string? refreshToken, string channel)` — also connects EventSub
  - `DisconnectAsync()`
  - `SendMessageAsync(string message)` — throws `InvalidOperationException` when
    not connected or when the IRC send fails (#458); failures propagate to
    callers (deck chat-send reports ❌, mod notices report not-sent) instead of
    being swallowed by the IRC client.
- **Helix moderation APIs (Wave 3 — drive auto-mod via
  `TwitchModerationAdapter`, see `services/moderation.md`):**
  - `TimeoutUserAsync(string username, TimeSpan duration, string reason)` —
    POST `/helix/moderation/bans` with a duration (username resolved to a user
    id via GET `/helix/users`; duration clamped to Twitch's 1s–14d window;
    scope `moderator:manage:banned_users`). Returns false, never throws.
  - `BanUserAsync(string username, string reason)` — same endpoint, no
    duration. Returns false, never throws.
  - `DeleteMessageAsync(string messageId)` — DELETE `/helix/moderation/chat`
    (scope `moderator:manage:chat_messages`). The IRC pipeline does not parse
    message ids yet, so the auto-mod adapter's delete-without-id falls back to
    a 1-second timeout (a timeout purges the sender's messages).
  - Chat-surface helpers on the same interface: `ClearChatAsync`,
    `SetChatModeAsync` (emote/follower-only), `SetShieldModeAsync`,
    raid start/stop.
  - `ApplyChatModeAsync(TwitchChatMode mode, bool enabled, int? duration)` —
    Core-seam implementation of
    `VyralBot.Core.Services.Commands.ITwitchChatModeApplier` (Wave 16, drives
    the `!emoteonly/!subonly/!followers/!slow` command family — see
    `services/chat-mode-command-service.md`). One mode per PUT
    `/helix/chat/settings`, which adds the subscriber-only, slow
    (3–120 s wait) and follower-age (0–129600 min) coverage the two-flag
    `SetChatModeAsync` quick action cannot express; clamps the durations to
    the Helix bounds, returns false (never throws) on failure.

### TwitchService Implementation
- **File:** `src/VyralBot.Integrations/Twitch/TwitchService.cs` (~418 lines)
- **Namespace:** `VyralBot.Integrations.Twitch`
- **Class:** `TwitchService : ITwitchService, ITwitchChatModeApplier, IDisposable`
- **Constructor:** `ILogger<TwitchService>`, `ILoggerFactory`, `IEventBus`, `TwitchOAuthService`, `IChatMessageStore?`, `IDataService?`, `ITwitchEventSubService?`
- **Private fields:**
  - `LightweightTwitchIrc? _client`
  - `string? _channel`, `_botUsername`, `_accessToken`, `_refreshToken`
  - `bool _disposed`, `_intentionalDisconnect`
  - `CancellationTokenSource? _reconnectCts`
  - `int _reconnectLoopRunning` — single-flight guard (#107)
  - `Platform? _platform`
- **Event handling:**
  - `OnConnected` → logging
  - `OnAuthenticationFailed` → `RefreshAndReconnectAsync()` using TwitchOAuthService
  - `OnDisconnected` → `ReconnectAsync()` with exponential backoff (max 5 retries, up to 30s)
  - Reconnect/refresh are single-flight (#107): `TryBeginReconnectLoop()` claims the slot via `Interlocked.CompareExchange` and installs a fresh `_reconnectCts` (cancelling AND disposing any previous source); repeated disconnect/auth-failure signals while a loop runs are ignored. The loop wrapper's `finally` calls `EndReconnectLoop()` — detaches and disposes that loop's source, then clears the flag last — so a later genuine disconnect can reconnect again. `Dispose()` flips `_disposed` first, exchanges out and cancels/disposes the current source, and never waits on the guard. `TryBeginReconnectLoop()` also returns the loop's token, captured from the fresh source **before** it is published into `_reconnectCts` (#208), and both wrappers run their loops on that captured token — the token is never re-read inside the dispatched `Task.Run`, so a racing `Dispose`/replace cannot fault the loop start. `OnAuthenticationFailed` early-outs on intentional disconnect/disposed exactly like `OnDisconnected` (#208): a stale auth failure after the streamer disconnects never starts a refresh loop that resurrects the client. `TryBeginReconnectLoop()` also rechecks `_disposed` **and** `_intentionalDisconnect` after claiming the slot (#235): a disconnect racing the claim cancels the fresh source, releases the slot and returns `null`, so no loop is dispatched after a deliberate disconnect that landed between the entry-point early-out and the claim. Inside the loops, both `RefreshAndReconnectAsync` and `ReconnectAsync` recheck the token, `_intentionalDisconnect` and `_disposed` immediately **before and after** the token-less `_client.ConnectAsync` (#303): a disconnect landing during old-client teardown aborts before the socket opens (the never-connected replacement is torn down), and one landing during the connect tears down the just-connected replacement instead of taking the success path and ending JOINed; `ReconnectAsync`'s backoff-delay `OperationCanceledException` is likewise treated as cancellation, not a failed attempt (#303); its terminal outcome goes through `LogReconnectOutcome` (#323) — a final attempt cancelled by an intentional disconnect/dispose logs a cancelled outcome instead of the misleading "failed after 5 attempts" error, while a genuine final-attempt failure still logs the error. Pinned by `TwitchReconnectFollowUps208Tests` alongside the #107 suite, `TwitchReconnectIntentional235Tests` and `TwitchReconnectInLoop303Tests`.
  - `OnMessageReceived` → publishes `TwitchChatMessageEvent` to EventBus, stores in IChatMessageStore (respects `TwitchChatEnabled` flag) via the private `SafeStoreAsync` helper — since #54 the helper is a non-blocking TryWrite enqueue onto a bounded (1024) DropOldest channel drained serially, in arrival order, by one background consumer task; faults are caught and logged by the consumer, never discarded (#44). `Dispose()` completes the queue, cancels the consumer without waiting for it, and disposes the shutdown CTS (`_storeShutdownCts`) — immediately with no consumer, otherwise on consumer completion without waiting — exactly once on every dispose path (#156, mirroring the #115 YouTube fix)

## All Files
| File | Description |
|------|-------------|
| `src/VyralBot.Integrations/Twitch/ITwitchService.cs` | Interface |
| `src/VyralBot.Integrations/Twitch/TwitchService.cs` | Implementation (418 lines) |
| `src/VyralBot.Integrations/Twitch/Events/` | 9 event record files |
