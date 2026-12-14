# Web Server (Kestrel + ngrok)

> A developer deep-dive into the embedded ASP.NET Core server: how it is built, its middleware order, the `/audio-ws` bridge, Kick webhook validation and subscription management, the coordinator that orchestrates everything, and the ngrok process wrapper.

## Overview

Everything internet-facing in Vyral is one pipeline inside the desktop process:

```
Kick's servers ──► ngrok tunnel ──► Kestrel (localhost:{Port})
                                        ├─ POST /webhooks/kick  → KickWebhookValidationMiddleware → WebhooksController → EventBus
                                        ├─ GET  /webhooks/health
                                        ├─ /audio-ws            → WebSocket for OBS browser-source sound pushes
                                        └─ wwwroot              → audio.html + /sounds/* static files
```

Five services in `src/VyralBot.Api` cooperate:

| Service | Responsibility |
|---|---|
| `WebhookCoordinatorService` | The orchestrator: start/stop ordering, Kick subscribe/unsubscribe, dependency tracking, ngrok URL-change handling |
| `WebServerService` | Builds and runs the embedded `WebApplication` (Kestrel), pulls shared services from the WPF container |
| `NgrokService` | Spawns the ngrok process, discovers the public URL, monitors for changes, persists the per-profile token |
| `KickWebhookSubscriptionService` | Thin KickLib wrapper that (un)subscribes event types with rate-limit friendly delays |
| `WebServerDependencyTracker` | Tracks which features need the server; powers the "stop is blocked" gate |

Twitch and YouTube do **not** use this stack — Twitch receives events over an outbound EventSub WebSocket, YouTube polls. Only Kick needs inbound webhooks. The user-facing configuration page is [API, Web Server & ngrok](../settings/web-server-ngrok.md); the event fan-out beyond the controller is covered in [Event Bus](event-bus.md).

## Flow

### `WebServerService` — building the server

`StartAsync(port)` (default 5000, actual value from the `WebServerSettings` DB row):

1. **Port pre-check** (requested ports only) — binds a loopback socket to the port and releases it (`IsPortAvailable`); refuses to start if taken. Port `0` skips the probe: the listener assigns a free ephemeral port atomically at bind time (issue #194 — probe-and-release left a claim race).
2. `WebApplication.CreateBuilder()` with `ConfigureKestrel(options => options.ListenLocalhost(port, Http1AndHttp2))` — the server is reachable only from localhost (plus whatever ngrok exposes). For port `0`, `ListenLocalhost` is rejected by Kestrel (its v4/v6 pair could get two different ephemeral ports), so it binds IPv4 loopback explicitly (`Listen(IPAddress.Loopback, 0, …)`); `Port` then reports the listener-bound port read back from `IServerAddressesFeature`.
3. **Shared DI pull-through**: the parent WPF container's `IEventBus` and `ILoggerFactory` are registered into the child container (`WebServerService.cs:512-513`). This is the one line that makes webhook events and WebSocket chat events converge on the same handlers.
4. **Middleware order** (order matters):

```csharp
_app.UseMiddleware<TunnelHostGateMiddleware>();              // tunnel-host gate (below)
_app.UseWebSockets();                                        // /audio-ws upgrade
_app.UseStaticFiles();                                       // wwwroot: audio.html, /sounds/*
_app.UseRouting();
_app.UseMiddleware<KickWebhookValidationMiddleware>();       // signature gate for /webhooks/kick
_app.UseMiddleware<ControlApiAuthMiddleware>();              // Bearer gate for every /api path
_app.MapControllers();                                       // WebhooksController + ApiController
```

The `TunnelHostGateMiddleware` entry is the ngrok containment gate (issue #86): the socket binds loopback only, but the tunnel forwards the **whole port** under its public hostname, so tunnel visitors could otherwise reach every loopback-only surface (`/chatfeed/data`, `/leaderboard/data`, `/songs/*`, `/audio-ws`, `/sounds/*`, static pages) that controllers trust because of the loopback bind. The gate decides on the request `Host` authority plus its forwarding headers (issue #166: ngrok appends `X-Forwarded-For` to every tunneled request, so any request carrying `X-Forwarded-For`/`X-Forwarded-Host`/`X-Forwarded-Proto` with a non-empty value is treated as tunneled **regardless of Host** — forwarding headers can only demote a request, never upgrade it to loopback, so an `X-Forwarded-Host: localhost` claim gains nothing and a spoofed `Host: localhost` arriving through the tunnel is still gated; a direct loopback client sending such a header merely fails closed): a loopback Host (`localhost`, 127.0.0.0/8, `::1`, or no authority) without forwarding headers passes untouched, while any forwarded request (or any other Host) may only reach `/webhooks/kick` (then signature-checked) and `/api` (then Bearer-checked) — everything else is 403 `forbidden_host` before static files or `/audio-ws` run, and dot-segment/backslash traversal off an allowed prefix (`/api/../chatfeed/data`) is refused too. It authenticates nothing itself; it is routing only.

The `/sounds/*` static provider is the one root that moves: it is a delegating `IFileProvider` (`CurrentSoundsDirectoryFileProvider`) that re-reads `ISoundService.GetSoundsDirectory()` on every lookup and serves from whichever profile's sounds folder is current at that moment, so a live profile switch (where `SoundService` re-points its directory on the switch thread, issue #395) is followed by browser sources without restarting the host (issue #528 — the provider used to be rooted once at host-build time, so after a switch it kept serving the previous profile's library and 404'd the new profile's sounds). When there is no current sounds directory (service absent, or its folder not yet created) the provider answers NotFound and the request falls through to the legacy `wwwroot` provider, unchanged. The provider still runs behind `TunnelHostGateMiddleware`, so tunneled requests never reach `/sounds/*` (issue #86).

The `ControlApiAuthMiddleware` entry gates the **Control API** (`ApiController`: `GET /api/status`, `GET /api/stats/today`, `GET /api/version`, `POST /api/events/test`) — every `/api` request must carry `Authorization: Bearer <webhook token>` (the ngrok auth token via `NgrokService`; fixed-time SHA-256 compare, 16 KB body cap, `503 api_disabled` when no token is configured). Because it is a path-prefix middleware, any future `/api` route is gated by construction. User-facing documentation: [API, Web Server & ngrok → The Control API](../settings/web-server-ngrok.md#the-control-api).

5. The server runs via `Task.Run(() => _app.RunAsync(cts.Token))`, but `StartAsync` no longer guesses with a fixed 500 ms sleep: it waits for the host's `ApplicationStarted` signal (listening), the run task exiting, or a 15 s bound, and a failed/timed-out start tears the host down so no socket leaks into a retry. `StopAsync` cancels with a timeout. Since issue #311 the whole start/stop lifecycle is serialized behind one gate (a generation stamp guards every field clear and every `IsRunning` transition): overlapping starts coalesce onto the winner instead of overwriting its app/CTS/run-task fields, a stop issued mid-start waits for the start to settle, and a start issued mid-stop waits for the old generation's teardown — so a loser's teardown can never dispose or null the winner's fields, and a host that exits during startup is never reported running. Since issue #333 the generation stamp/capture run under the same lock as the teardown checks (atomic increments, no stale captures), and after `Dispose()` an explicit disposed flag makes `StartAsync` return `false` and `StopAsync` a no-op instead of resurrecting state (the lifecycle gate is never disposed — disposing it would strand already-queued async waiters forever — so queued callers drain through it and fail cleanly). Since issue #347 every await in the lifecycle uses `ConfigureAwait(false)` — `Dispose` sync-blocks on its teardown stop, so a continuation capturing the WPF UI context would deadlock it — the success path rechecks the disposed flag and its own run token immediately before reporting running (an in-flight start whose instance is being disposed, or whose token was cancelled after `ApplicationStarted`, returns `false` through the normal teardown instead of true), and both host disposals (failed-start teardown and stop) are bounded with a warning log so a hung host disposal cannot hold the lifecycle gate forever — and since issue #433 those bounded-disposal warnings are guarded with pending tracking running before the timeout log (the `DisposeAsync()` creation inside the try), so a throwing logger can never skip the pending tracking or fault a failed start instead of returning honest `false` (the reap timeout/clean-reaped logs and the pending-disposal refusal warning are guarded likewise). Since issue #396 the readiness race also waits on a shutdown signal that `Dispose` completes before queueing behind the gate — a start parked before `ApplicationStarted` wakes promptly instead of out-waiting the 15 s bound while holding the gate — and each teardown (failed-start and stop) runs its run-task wait and host disposal against ONE shared 5 s deadline instead of stacking two 5 s bounds, abandoning whatever remains to the pending-disposal tracking. Since issue #409 a public `StopAsync` completes that same shutdown signal before queueing behind the gate too, so an explicit stop cancels a parked start promptly (symmetric with `Dispose`) instead of queueing behind the gate the parked start holds; the signal is recreated fresh for every start generation, so completing it on stop never poisons a later restart, and the shared teardown deadline is computed on the monotonic `Environment.TickCount64` clock rather than the wall clock, so a system-clock adjustment can neither extend the budget nor expire it instantly. Since issue #366 the already-running coalesce is port-aware (the same explicit port, or port 0 for "any port", still coalesces true; a different explicit port returns false instead of true over the wrong port), out-of-range ports return false instead of throwing from the port probe, and both bounded host disposals track a timed-out disposal as pending — its eventual fault is logged instead of going unobserved, a same-port restart is refused while it may still hold the listener, and a timed-out stop no longer logs the clean unconditional "Web server stopped". Since issue #377 that pending tracking is per-port and keyed by the bound port — an ephemeral predecessor blocks its bound port (not the requested 0), concurrent pendings on two ports are tracked and clear independently, and a pending on one port neither blocks nor evicts another port's start — and the tracking clear runs in a finally around the fault logging, so a throwing logger cannot strand tracked pending state. Since issue #372 the next lifecycle call also retries/reaps the tracked per-port disposals, so a disposal that settles by the next restart attempt no longer refuses its port; since issue #424 a stop's reap runs inside the stop's one shared teardown deadline (reap + run-task wait + host disposal share the single 5s budget instead of stacking a reap bound ahead of it), and a start reaps only the requested explicit port, so a hung disposal on an unrelated port never delays a start. Since issue #440 an ephemeral (port 0) start sweeps only already-settled pending entries and never waits: refusal never judges port 0 and the ephemeral port is assigned atomically at bind, so it cannot collide with the bound port a hung predecessor still holds — still-hung entries stay tracked per port for their own later reap/refusal instead of taxing every ephemeral start with a reap-all wait.

### `/audio-ws` and the static broadcaster bridge

A minimal-API endpoint at `/audio-ws` keeps a `ConcurrentDictionary<WebSocket, bool>` of connected browser-source pages (connect, idle-receive loop, cleanup on close). To let Core-layer services push to those sockets without knowing about Kestrel, the server assigns a static delegate:

```csharp
// WebServerService.cs — bridging Core's SoundService to the Kestrel client set
broadcast = async (string message) =>
{
    var tasks = audioClients.Keys
        .Where(ws => ws.State == WebSocketState.Open)
        .Select(async ws => await ws.SendAsync(/* ... message as text frame behind a per-client send gate (#393), 2s per-client bound; timeout/other faults evict the client (#380) ... */));
    await Task.WhenAll(tasks);
};
_audioBroadcast = broadcast;
VyralBot.Core.Services.Audio.AudioWebSocketBroadcaster.BroadcastAsync = broadcast;
```

`AudioWebSocketBroadcaster` itself is a static class in Core (`Func<string, Task>? BroadcastAsync`, plus a `ConnectedClientCount` the Audio settings page polls for its live client counter). It is a deliberate compile-time seam. The installed fan-out encodes the payload once and bounds each client's send (2-second timeout, per-client fault handling, issue #365), so one stalled browser-source socket neither hangs sound playback nor faults delivery to the remaining clients — timeouts and faults are logged per client. Since issue #380 a timed-out or faulting client is also evicted from the broadcast set (thread-safe removal, best-effort `Abort()`/`Dispose()` by the removal winner alone), so later broadcasts skip it immediately instead of paying the 2-second stall again; healthy clients are unaffected, evicted clients are never resurrected, and the endpoint's finally still owns the connected-client count decrement. Since issue #393 the sends themselves are serialized per client behind a per-socket send gate (`audioSendGates`), because broadcasts arrive from independent concurrent paths and a WebSocket allows only one outstanding `SendAsync` — a racing broadcast's outstanding-send `InvalidOperationException` is a concurrency fault that drops only that frame (logged, client kept), never an eviction; gates are dropped with their socket on disconnect/eviction, and a broadcast queued on a dropped gate rechecks membership before sending. Since the 2026-08-15 fix, `SoundService` broadcasts camelCase `{"type":"play","sound":"...","volume":0..1}` — exactly the shape `audio.html` understands — and the page honors `volume` and derives its WebSocket/sounds URLs from `window.location` (port-agnostic), so browser-source sounds work ([Browser Sources](../stream-tools/browser-sources.md)).

Stopping the server (or a failed start that got as far as installing the delegate) uninstalls it via `AudioWebSocketBroadcaster.ClearBroadcast(...)` (issue #257) — otherwise `SoundService` would keep awaiting a stale closure over the disposed app instance's client set instead of its null-delegate warning path, and dead socket references would stay rooted until the next start installs a fresh delegate over the new client set. The clear only applies if the static slot still holds this instance's delegate, and since issue #276 it is a single atomic compare-exchange, so a concurrent restart's newer delegate can never be cleared by a losing clearer. Every exit path uninstalls and resets the connected-client count only when its own clear owned the slot (issue #289) — a losing clearer leaves a newer instance's count untouched: the run task's own finally (crash/fault/lifetime stop, before `IsRunning` flips false), `StopAsync` — including its not-running path, which only bails when there is nothing left to tear down — and a failed start. Since issue #311 the start/stop lifecycle itself is also serialized behind one gate with generation-guarded `IsRunning`/field transitions, so these paths no longer race a concurrent generation; the identity compare-exchange remains the guard for the gate-free run-task exit.

### `WebhooksController` — event mapping

`POST /webhooks/kick` dispatches on the `Kick-Event-Type` header:

| Kick event type | Result on the EventBus |
|---|---|
| `chat.message.sent` | Accepted but **ignored** — chat arrives via the Pusher WebSocket; this is deliberate duplicate prevention |
| `channel.followed` | `KickFollowEvent` (the webhook path is the one that knows the follower's username — the Pusher path does not) |
| `channel.unfollowed` / `channel.unfollow` | Synthesized bot-authored `KickChatMessageEvent` ("X unfollowed the channel") |
| `channel.subscription.new` / `.renewal` | `KickSubscribeEvent` |
| `channel.subscription.gifts` | `KickGiftSubEvent` |
| `livestream.status.updated`, `moderation.banned`, `kicks.gifted` | Synthesized `KickChatMessageEvent`s authored by "Vyral.Bot" with badge `vyral=1` |

`GET /webhooks/health` returns `{ status: "healthy", timestamp, service: "webhooks" }` — a **loopback-only** surface since the tunnel host gate (403 via the tunnel hostname). The settings page's TEST HEALTH button opens the loopback URL; the ngrok wizard's end-to-end tunnel test instead POSTs an unsigned `{}` to `{public-url}/webhooks/kick` and expects the signature middleware's 401.

Payload parsing is defensive: handlers try several JSON shapes (`follower` / `user` / `sender` / `actor`) because Kick's payloads vary; known gaps (no follower count, months, gifter id, or recipients in some payloads) are logged at the parse sites.

### `KickWebhookValidationMiddleware` — RSA-SHA256 verification

Applies only to POSTs under `/webhooks/kick` (GETs pass through). Requires `Kick-Event-Signature`, `Kick-Event-Message-Id`, and `Kick-Event-Timestamp` headers, returning 401 when missing. Verification:

1. Signed message = `{messageId}.{timestamp}.{body}` (UTF-8 bytes); signature is base64.
2. Fetch Kick's PEM public key from `https://api.kick.com/public/v1/public-key`, cached **statically for 1 hour**.
3. `RSA.VerifyData(..., HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)` — invalid signature → 401.

The middleware enables request buffering and resets the body position so the controller can re-read it.

**Test bypass (opt-in since 2026-08-15):** a message id starting with `test-` or a body containing `"test":true` skips signature validation **only** when the `Configs` key `Kick.AllowTestWebhooks` is set — the default (absent/false) is fail-closed. The flag is cached for 60 seconds and resolved through the WPF host's `App.ServiceProvider` via reflection. Operators who enable it should treat the public tunnel URL as sensitive.

### `KickWebhookSubscriptionService` — rate-limited subscription calls

A thin wrapper over KickLib's `IKickApi.EventSubscriptions` (resolved from a scope because KickLib's API client is scoped). Subscriptions are made **one event type at a time with a 1-second `Task.Delay` between calls** to avoid Kick's rate limits; partial failure continues with the remaining types and reports what succeeded. Also provides single/batch unsubscribe, `GetActiveSubscriptionsAsync`, and `ResubscribeToNewUrlAsync` (unsubscribe-all then subscribe-all — the callback URL itself is configured in the Kick developer portal, pointing at the tunnel).

### `WebhookCoordinatorService` — orchestration

**Start order** (`StartAsync`): Kestrel on `settings.Port` → load the ngrok token from the per-profile JSON → `NgrokService.StartTunnelAsync(port, token, region)` → persist `CurrentTunnelUrl` + `LastStarted` to the DB (reloading settings first so concurrent edits are not clobbered). If either the server or the tunnel fails to start, the other is stopped and the start fails. `StopAsync` mirrors it with a 5-second overall timeout.

**`EnableKickWebhooksAsync(accessToken, broadcasterUserId)`** implements the duplicate-prevention policy from the webhook audit work:

1. Remove leftover `chat.message.sent` subscriptions from older versions of the app.
2. **Unsubscribe ALL existing Kick subscriptions** on Kick's servers (and mark DB rows inactive) — a clean slate prevents accumulation.
3. Subscribe **only to webhook-only event types**: `LivestreamMetadataUpdated` and `ModerationUserBanned`. Follows, subscriptions (new/renewal/gifts), stream status, and kicks-gifted are deliberately *not* subscribed — the KickLib Pusher WebSocket is the primary source for those, and dual delivery caused duplicate events.
4. Save each result as a `WebhookSubscription` row (Platform="Kick", EventType, BroadcasterUserId, WebhookUrl `{PublicUrl}/webhooks/kick`, IsActive).
5. Register the "Kick" dependency in `WebServerDependencyTracker` — from this point `CanDisableWebServer()` returns false and the settings page refuses to stop the server.

`DisableKickWebhooksAsync` unsubscribes server-side, deactivates the rows, and unregisters the dependency.

**URL-change handling** (`OnNgrokUrlChanged`, fixed 2026-08-15): updates `CurrentTunnelUrl` in the DB; if Kick subscriptions were active on the old URL it now heals them automatically — it loads the Kick `Platform` row, refreshes the OAuth token if expired (through an injected `KickLibOAuthService`; DI auto-resolves it), then unsubscribes all server-side and resubscribes to the new URL. Only if that recovery fails does it fall back to the old warning telling the user to disable and re-enable Kick webhooks.

### `NgrokService` — process management

- `StartTunnelAsync(port, authToken, region)` spawns `ngrok http {port} --region {region} --authtoken {token}` as a hidden process (`NgrokService.cs:60-73`); requires a non-empty token and ngrok on PATH (checked by running `ngrok version`).
- The public URL is discovered by polling ngrok's local API `http://127.0.0.1:4040/api/tunnels` up to 5 times, 2 seconds apart, taking the first `https` tunnel's `public_url`.
- A **30-second `Timer`** then polls the same API; on change or disconnect it raises `PublicUrlChanged` (empty string = disconnected).
- `StopTunnelAsync` kills the process tree with a 3-second wait.
- Token persistence: `SaveAuthTokenAsync`/`LoadAuthTokenAsync` read/write `{"AuthToken": ...}` to `ngrok_credentials.json` in the **current profile's** credentials folder — plaintext, per-profile, not in the database.

## Files & Code

| File | Role |
|---|---|
| [WebServerService.cs](../../src/VyralBot.Api/Services/WebServerService.cs) | Kestrel host, shared-DI pull-through, middleware order, `/audio-ws`, port check |
| [WebhookCoordinatorService.cs](../../src/VyralBot.Api/Services/WebhookCoordinatorService.cs) | Start/stop orchestration, Kick enable/disable with unsubscribe-first policy, dependency tracking, URL-change warning |
| [NgrokService.cs](../../src/VyralBot.Api/Services/NgrokService.cs) | ngrok process lifecycle, 4040 API polling, 30s monitor, per-profile token file |
| [KickWebhookSubscriptionService.cs](../../src/VyralBot.Api/Services/KickWebhookSubscriptionService.cs) | Rate-limited KickLib subscribe/unsubscribe wrapper |
| [WebServerDependencyTracker.cs](../../src/VyralBot.Core/Services/WebServer/WebServerDependencyTracker.cs) | Dependency registry behind `CanDisableWebServer()` |
| [WebhooksController.cs](../../src/VyralBot.Api/Controllers/WebhooksController.cs) | Header dispatch, event mapping, health endpoint |
| [ApiController.cs](../../src/VyralBot.Api/Controllers/ApiController.cs) | Control API: `/api/status`, `/api/stats/today`, `/api/version`, `POST /api/events/test` (fires the shared `TestEventPublisher`) |
| [ControlApiAuthMiddleware.cs](../../src/VyralBot.Api/Middleware/ControlApiAuthMiddleware.cs) | Fail-closed Bearer gate for `/api` (webhook token, fixed-time compare, 16 KB cap, 503 when unconfigured) |
| [TunnelHostGateMiddleware.cs](../../src/VyralBot.Api/Middleware/TunnelHostGateMiddleware.cs) | Host-header gate: any forwarded request or non-loopback (tunnel) Host may only reach `/webhooks/kick` + `/api`, 403 everything else; plain loopback Host untouched (issues #86, #166) |
| [KickWebhookValidationMiddleware.cs](../../src/VyralBot.Api/Middleware/KickWebhookValidationMiddleware.cs) | RSA-SHA256 signature validation with 1h key cache and test bypass |
| [AudioWebSocketBroadcaster.cs](../../src/VyralBot.Core/Services/Audio/AudioWebSocketBroadcaster.cs) | One-field static bridge (`Func<string, Task>?`) from Core to the Kestrel client set |
| [WebServerEntities.cs](../../src/VyralBot.Data/Entities/WebServerEntities.cs) | `WebServerSettings` (Id=1 single row) and `WebhookSubscription` entities |

The subscribe-only-webhook-only-events policy, verbatim from the coordinator:

```csharp
// WebhookCoordinatorService.cs — EnableKickWebhooksAsync
// Events handled by Pusher (REMOVED to prevent duplicates):
// - ChannelFollowed, ChannelSubscriptionNew/Renewal/Gifts,
//   LivestreamStatusUpdated, KicksGifted
var eventTypes = new List<KickLib.Models.v1.EventSubscriptions.EventType>
{
    // Events NOT handled by Pusher (webhook-only):
    KickLib.Models.v1.EventSubscriptions.EventType.LivestreamMetadataUpdated,
    KickLib.Models.v1.EventSubscriptions.EventType.ModerationUserBanned
};
```

The signature scheme the middleware enforces:

```csharp
// KickWebhookValidationMiddleware.cs — ValidateSignature (condensed)
var signedMessage = $"{messageId}.{timestamp}.{body}";        // exact concatenation
using var rsa = RSA.Create();
rsa.ImportFromPem(publicKey);                                  // from api.kick.com, cached 1h
return rsa.VerifyData(
    Encoding.UTF8.GetBytes(signedMessage),
    Convert.FromBase64String(signature),
    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
```

## Gotchas

- **Test-payload signature bypass is opt-in** — `test-` message ids or `"test":true` bodies skip validation only with `Kick.AllowTestWebhooks` set; the default is fail-closed (fixed 2026-08-15) ([known issues ledger](../reference/known-issues.md)).
- **ngrok URL rotation heals automatically** — the coordinator refreshes the Kick token if needed and resubscribes; only a failed recovery leaves the manual off/on toggle as the fallback (fixed 2026-08-15).
- **localhost-only bind** — the Kestrel server is unreachable from the LAN by design; only ngrok exposes it, and the tunnel host gate (above) limits tunnel visitors to `/webhooks/kick` + `/api` — the tunnel forwards the whole port, so the bind alone was never the containment. The audio page derives its URLs from `window.location`, so OBS must load it from the same machine (and the server port must stay 5000 for the Audio page's pinned URL).
- **The controller's `TODO: Validate signature` comment is stale** — validation really happens in the middleware; both layers log full payload previews (including usernames) at Information level.
- **`WebServerSettings.IsEnabled` is a legacy column** — the settings ViewModel no longer reads or writes it (removed 2026-08-15); running state is `webServer.IsRunning && ngrok.IsConnected`.
- **The middleware's public-key cache is `static`** — shared across instances and never proactively refreshed; a key rotation inside the 1-hour window relies on signature failures to surface.
- **Duplicate delivery is prevented by policy, not infrastructure** — if KickLib's Pusher handlers and the webhook set ever drift out of sync (someone re-adds a Pusher-covered event type to `eventTypes`), duplicates return silently.
- **`NgrokSetupView`/`NgrokSetupViewModel` are dead code** — the active UI is the wizard (`NgrokSetupWizardView`/`NgrokSetupWizardViewModel`); see [API, Web Server & ngrok](../settings/web-server-ngrok.md).
