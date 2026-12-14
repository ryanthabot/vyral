# Embedded Web Server (VyralBot.Api)

The embedded Kestrel host (`WebServerService`) runs **in-process** with the WPF
app and binds **loopback only** (`ListenLocalhost`, `WebServerService.cs`). It is
started/stopped by `WebhookCoordinatorService` (optionally with an ngrok tunnel
so Kick can reach it from the internet). It is a separate host from the LAN
VyralDeck `DeckServer` (`UI/Services/VyralDeck/DeckServer.cs`, `ListenAnyIP`,
off by default, PIN-paired device tokens).

**Starting**: `WebServerService.StartAsync(port)` waits for the host's
`ApplicationStarted` signal (listening; 15 s bound, no timed sleep) before
returning, and a failed start tears the host down. The whole lifecycle
(start/stop) is serialized behind one gate with a per-generation stamp
(issue #311): overlapping starts coalesce onto the winner, a stop issued
mid-start waits for it to settle, and a start issued mid-stop waits for
the old teardown — teardown paths act only on their own generation's
captured app/CTS/run-task/delegate and clear the shared fields only
while that generation is current, so a loser's teardown can never
dispose the winner's host (previously: silent loss of browser-source
sounds, or an orphaned listener after stop). The generation stamp and
the stop-side capture run under that same `_stateLock` as the teardown
checks (issue #333), so increments are atomic — no lost update or stale
generation capture under concurrent start/stop churn. After `Dispose()`,
an explicit disposed flag (flipped first, with Dispose's own teardown
stop bypassing the public guard) makes `StartAsync` return honest
`false` and `StopAsync` an idempotent no-op per their existing
contracts, instead of resurrecting a listener/delegate. The lifecycle
gate itself is never disposed (disposing it would strand
already-queued async waiters forever — `SemaphoreSlim.Dispose` does
not fault them), so queued callers drain through it, observe the flag,
and fail cleanly; the semaphore is left for GC (the async wait path
materialises no wait handle). A host that exits between
`ApplicationStarted` and the start returning is re-checked and torn
down, never reported running. Termination is hardened further
(issue #347): every await in the file uses `ConfigureAwait(false)` —
`Dispose` sync-blocks on its teardown stop, so a lifecycle continuation
that captured the caller's `SynchronizationContext` (e.g. the WPF UI
thread that began a profile-load auto-start) would deadlock it — the
success path rechecks the disposed flag and its own run token
immediately before reporting running (a start that was suspended at
readiness while `Dispose` flipped the flag, or whose token was
cancelled after `ApplicationStarted`, falls into the teardown/false
path instead of returning true), and both host disposals
(failed-start teardown and stop) are bounded with a warning
log, so a hung host disposal cannot hold the lifecycle gate and
block every queued Start/Stop/Dispose forever. Gate-hold cap
(issue #396; symmetric stop wake and monotonic deadline since
issue #409): `Dispose` completes a shutdown signal before queueing
behind the gate, so a start parked in the readiness race before
`ApplicationStarted` wakes promptly (returns `false` through the
normal teardown) instead of out-waiting the tokenless 15 s delay
while holding the gate — and a public `StopAsync` completes the
same signal before queueing likewise, so an explicit stop cancels
a parked start promptly instead of queueing behind the gate that
start holds. The signal is per-start (recreated fresh by every
generation before its readiness race), so completing it on stop
never poisons a later restart on the same instance; each teardown
site (failed-start and stop) runs its run-task wait and host
disposal against ONE shared 5 s deadline rather than stacking two
sequential 5 s bounds, abandoning whatever has not settled by
the deadline to the pending-disposal tracking below — worst-case
gate hold drops from ~25 s to one teardown budget. That deadline
is a monotonic `Environment.TickCount64` instant, never wall-clock,
so a system-clock adjustment cannot extend the budget or expire
it instantly. Start/stop honesty round (issue #366): the already-running
coalesce is port-aware — the same explicit port (or `0`, any port)
still coalesces `true`, but a different explicit port returns honest
`false` instead of true over the wrong port; out-of-range ports
(`< 0` or `> 65535`) return `false` with a warning instead of throwing
out of `StartAsync`; and a host disposal that times out at either
site is tracked as pending — its eventual fault is logged (never
unobserved), a same-port restart is refused while it may still hold
the listener, and a timed-out stop logs a pending-disposal message
instead of the clean unconditional "Web server stopped". Pending
tracking is per-port and keyed by the bound port (issue #377): a
pending disposal blocks only its own bound port — concurrent pendings
on two ports are tracked and clear independently, an unrelated port
starts freely, and an ephemeral predecessor (requested `0`) blocks its
actual bound port rather than key `0`; the per-port tracking clear runs
in a `finally` around the fault logging, so a throwing logger cannot
strand tracked pending state. The bounded-disposal timeout/fault
warnings themselves are likewise guarded and track-before-log
(issue #433, mirroring DeckServer #414): pending tracking runs before
the timeout warning, both warnings are try/catch-guarded, and the
`DisposeAsync()` task creation sits inside the try — so a throwing
logger can never skip tracking, fault a failed start instead of
returning honest `false`, or let a later start bind over a still-held
listener. The reap timeout/clean-reaped logs and the pending-disposal
refusal warning are guarded likewise, so a throwing logger cannot
fault the lifecycle call that reaps or refuses. Retry/reap (issue #372): the next
lifecycle call also retries awaiting the tracked per-port disposals
and reaps those that settle, so a disposal settled by the next
restart attempt no longer refuses its port. Issue #424: the reap no
longer takes a fresh bound per call — a stop's reap-all runs inside
the stop's one shared monotonic teardown deadline (reap + run-wait +
disposal share the single 5s budget under the gate), and a start
reaps only the requested explicit port, so a hung disposal on an
unrelated port never delays a start that refusal would not judge on
that port. Issue #440 completes the port-`0` half: an ephemeral start
sweeps only already-settled pending entries and never waits
(`completedOnly`) — refusal never judges port `0`, and the ephemeral
port is assigned atomically at bind so it cannot collide with the
bound port a hung predecessor still holds; still-hung entries stay
tracked per port for their own later reap/refusal, so #366/#377
honesty is unchanged while a hung other-port disposal no longer taxes
every ephemeral start with a 5s reap-all wait. Port `0` binds an
ephemeral IPv4-loopback port atomically (`ListenLocalhost` rejects dynamic
ports) and `Port` reports the bound port — callers must not probe-and-release
a guessed free port instead (issue #194).

## Endpoints

| Route | Method | Auth | Notes |
|---|---|---|---|
| `/webhooks/kick` | POST | RSA-SHA256 signature (`KickWebhookValidationMiddleware`) | Publishes Kick platform events to `IEventBus` (bot actions, currency). |
| `/webhooks/health` | GET | loopback Host only (403 via tunnel, see below) | Static health JSON. |
| `/api/status` | GET | Bearer token (`ControlApiAuthMiddleware`) | Uptime, platform connections/live flags, OBS state, restream state+stats, viewer counts. |
| `/api/stats/today` | GET | Bearer token | Event counts by type+platform since local midnight (from `IStatisticsService`). |
| `/api/events/test` | POST | Bearer token | Fires a canned test event via `TestEventPublisher` — the exact payloads of the Event Testing page. Body: `{"type":"twitch.follow","username":"...","message":"..."}` (≤16 KB). |
| `/api/version` | GET | Bearer token | Entry-assembly version + .NET runtime version. |
| `/audio-ws` | WS | loopback Origin check + 16-connection cap | One-way push of sound-play messages for OBS browser sources. |
| `/songs/queue` | GET | loopback bind + same-origin (no CORS) | `{ current, upcoming }` song-request snapshot for the player page; lazily promotes the queue head to Playing. |
| `/songs/played` | POST | loopback Origin check + 4 KB body cap | Player reports the current video finished/errored — marks Played, promotes next. Body `{"videoId":"..."}` (stale ids are no-ops). |
| `/songs/title` | POST | loopback Origin check + 4 KB body cap | Player reports a resolved title/duration. Body `{"id":"...","title":"...","duration":123}`. |
| `/leaderboard/data` | GET | loopback bind + same-origin (no CORS) | Top-N currency leaderboard snapshot for the overlay page (`leaderboard.html`); `count` clamped to 1..25, optional `platform` filter. See `docs/features/leaderboard-overlay.md`. |
| `/counters/death` | GET | loopback bind + same-origin (no CORS) | `{ count }` death-counter snapshot for the OBS widget (`deathcounter.html`, polls every 3s); 503 `counters_disabled` when the service is not registered. See `docs/features/death-counter.md`. |
| `/chatfeed/data` | GET | loopback bind + same-origin (no CORS) | Last-N chat messages (`{username, platform, message, at}`, newest first) for the caption overlay page (`chatfeed.html`, polls every 2s); `count` clamped to 1..15, optional `platform`/`channel` filters (empty channel = all channels of the platform); 503 `chatfeed_disabled` when `IChatMessageStore` is not registered. See `docs/features/chat-feed-overlay.md`. |
| `/*` (static) | GET | none | `/sounds/*` is served first from the active profile's sounds folder (`ISoundService.GetSoundsDirectory()` — `appdata/profiles/<name>/data/sounds`), then falls back to `wwwroot` (`audio.html`, `songplayer.html`, `leaderboard.html`, `deathcounter.html`, `chatfeed.html`, legacy `/sounds/*`) from `AppContext.BaseDirectory`. The `/sounds` root is resolved per request (`CurrentSoundsDirectoryFileProvider` in `WebServerService.cs` delegates to a `PhysicalFileProvider` for whichever directory `ISoundService` currently reports), so a live profile switch — `SoundService` re-points its directory on the #395 registry seam — is followed without restarting the host (issue #528; previously the provider was rooted once at host-build time and kept serving the previous profile's library). A lookup with no current directory answers NotFound and falls through to the wwwroot fallback as before. |

## Control API (`/api`) — community-tool surface

A minimal, read-mostly API for community tools (the streamer.bot-style
ecosystem). **Auth is absolute, not per-route**: `ControlApiAuthMiddleware`
gates the entire `/api` path prefix in the pipeline *before* `MapControllers`,
so every current and future `/api` route — including unknown paths that would
404 — requires a valid token first. There is no unauthenticated `/api` route.

- **Token**: the existing webhook auth token (the ngrok auth token stored
  per-profile in `ngrok_credentials.json`, loaded by `NgrokService`). No new
  secret to manage; it is never logged.
- **Transport**: `Authorization: Bearer <token>`. Both provided and configured
  tokens are SHA-256 hashed and compared with
  `CryptographicOperations.FixedTimeEquals` (same pattern as VyralDeck device
  tokens — digest comparison also removes length as an oracle).
- **Responses**: missing/bad token → `401 {"error":"unauthorized"}` with
  `WWW-Authenticate: Bearer`; no token configured → `503 {"error":"api_disabled"}`;
  body over 16 KB → `413` (both the `Content-Length` check and a lowered
  `IHttpMaxRequestBodySizeFeature` limit for chunked bodies).
- **No secrets in payloads**: status exposes booleans, enum strings, counters
  and timestamps only — no paths, tokens, tunnel URLs or restream destination
  details (destination URLs embed stream keys).
- **Services**: `ControlApiStatusService` (Api project, singleton in the WPF
  host DI, forwarded into the Kestrel child container by `WebServerService`)
  aggregates platforms/OBS/restream lazily via `IServiceProvider` so it never
  forces engine startup; it caches the latest Kick viewer count from
  `KickStreamStatusEvent` (Twitch/YouTube do not publish viewer counts on the
  bus yet — they report `null`). `TestEventPublisher` (Integrations) is the
  single source of test-event payloads, shared by the Event Testing page and
  `POST /api/events/test`.

**ngrok exposure**: when the tunnel runs, `/api` is public — but the Bearer
gate applies identically (the middleware is host-agnostic), and CORS remains
**default-deny** (no `UseCors`/`AddCors` anywhere in the app, none added): no
`Access-Control-Allow-Origin` is ever emitted, so browsers cannot read
responses cross-origin even with a valid token.

## Tunnel host gate (`/webhooks/kick` + `/api` only)

The socket binds loopback only, but ngrok forwards the **whole port** under
its public hostname — so loopback bind alone never kept tunnel visitors away
from the loopback-only surfaces above (`/chatfeed/data`,
`/leaderboard/data`, `/songs/*`, `/audio-ws`, `/sounds/*`, static pages).
`TunnelHostGateMiddleware` is the first middleware in the embedded pipeline
(also in the standalone `Program.cs` host) and decides on the request's
`Host` authority plus its forwarding headers (issue #166: ngrok appends
`X-Forwarded-For` to every tunneled request, so any request carrying
`X-Forwarded-For`/`X-Forwarded-Host`/`X-Forwarded-Proto` with a non-empty
value is treated as tunneled **regardless of Host** — forwarding headers
can only demote a request, never upgrade it to loopback, so an
`X-Forwarded-Host: localhost` claim gains nothing and a spoofed
`Host: localhost` arriving through the tunnel is still gated; a direct
loopback client sending such a header merely fails closed):

- **Loopback Host, not forwarded** (`localhost` any casing/port/trailing
  dot, 127.0.0.0/8, `::1`, or no authority at all from an HTTP/1.0 client)
  — untouched; local OBS behaviour is unchanged.
- **Any forwarded request, or any other Host** (the tunnel's public
  hostname) — only
  `/webhooks/kick` (segment match, then the RSA signature check) and `/api`
  (segment match, then the Bearer check) pass; **everything else is 403**
  `{"error":"forbidden_host"}` before static files, routing or `/audio-ws`
  can run. Dot segments (`/api/../chatfeed/data`, %-encoded included) and
  backslashes are refused even on the allowed branches so an allowed prefix
  cannot traverse into a loopback-only surface.

Consequence for the app's own probes: `GET /webhooks/health` is loopback-only
now — the settings page's TEST HEALTH button opens the loopback URL whenever
the local server is running, tunnel up or not (it is not gated on a tunnel
URL existing; issue #166), and the ngrok setup wizard verifies the tunnel by
POSTing an unsigned `{}` to `/webhooks/kick` and expecting the signature
middleware's 401.

## Webhook pipeline (order matters)

For `POST /webhooks/kick`, `KickWebhookValidationMiddleware` enforces, in order:

1. Required headers present (`Kick-Event-Signature/Message-Id/Message-Timestamp`) → 401.
2. **Timestamp freshness** — reject if older than 10 min or more than 2 min in the future → 401 (the timestamp is signed, so this bounds replay).
3. **Body size cap** — 256 KB via `Content-Length` check (413) and `IHttpMaxRequestBodySizeFeature` (covers chunked bodies). JSON depth is bounded by `JsonDocument`'s default max depth (64).
4. RSA-SHA256 signature over `{messageId}.{timestamp}.{body}` using the Kick public key (cached 1 h from `api.kick.com/public/v1/public-key`, 10 s HTTP timeout). Failure → 401.
5. **Replay protection** — seen message IDs are deduped in a bounded in-memory cache (5000 entries, 10-min window); duplicates get 200 without reprocessing.
6. **Cross-transport idempotency** (`WebhooksController` + `KickLibChatService`, via `KickEventRouting.TryBeginEvent`) — the same follow/sub/gift can arrive over BOTH a webhook and the Pusher websocket when a matching subscription exists in the Kick dev portal (leftover/manual `channel.subscription.*` subs). Both transports claim the event under a normalized key (`follow:`/`sub:`/`giftsub:` + lowercase username, 60 s window, bounded 2000-entry cache); the loser skips publishing so alerts and currency awards never double-fire. Follows are additionally routed transport-exclusive via `KickEventRouting.WebhookFollowsActive`.

Unknown-but-well-formed event types are acknowledged **200** with an info log (never a warning/500) so Kick does not retry-storm.

The `Kick.AllowTestWebhooks` config flag (default **off**) may waive the
signature check for test-shaped payloads only; every waiver is logged as a
warning (KI-19).

The controller maps malformed JSON to **400** (not 500) and all other failures
to a generic 500 string — no stack traces or paths in responses.

Middleware order in the embedded host: metrics → **TunnelHostGateMiddleware**
→ websockets → static files → routing → **ControlApiAuthMiddleware** →
KickWebhookValidationMiddleware → controllers → `/audio-ws` map.

## audio-ws

- Any local process may connect (loopback bind), but a browser page on a
  non-loopback Origin is refused (403) — browsers do not apply CORS to
  WebSockets, so the Origin check is what stops random websites from
  connecting to `ws://localhost:<port>/audio-ws`.
- Max 16 concurrent clients (503 beyond) — one-way broadcast only
  (`AudioWebSocketBroadcaster`); incoming frames are read and discarded.
- Broadcast fan-out (issue #365): the payload is UTF-8 encoded once per
  broadcast, and each client's send runs under its own 2-second timeout
  with per-client fault handling — a stalled or faulting socket is
  logged (warning) and skipped instead of hanging the broadcast
  (`SoundService` awaits the delegate inline) or faulting the sends to
  the remaining clients.
- Per-client send serialization (issue #393): broadcasts arrive from
  independent concurrent paths (sound playback, workflow PlaySound
  nodes, alerts) and a `WebSocket` allows only one outstanding
  `SendAsync`, so each socket has a send gate (`audioSendGates`, a
  `SemaphoreSlim(1, 1)` per client) acquired before sending; a second
  racing broadcast queues on it instead of faulting with the
  outstanding-send `InvalidOperationException`. After acquiring, the
  send rechecks set membership/state and drops the frame if the client
  was evicted or disconnected while queued. Gates are dropped with
  their socket on disconnect (endpoint finally) and on eviction. As a
  backstop, an outstanding-send `InvalidOperationException` from a
  sender outside the gate (`IsOutstandingSendFault`) drops only the
  frame — it is a concurrency fault on a healthy socket, not a dead
  one, and must never evict.
- Timed-out-client eviction (issue #380): a client whose send times
  out or faults (other than the #393 outstanding-send concurrency
  fault above) is evicted from the broadcast set
  (`EvictFailedAudioClient`: thread-safe `ConcurrentDictionary`
  removal, then best-effort `Abort()`/`Dispose()` by the removal
  winner alone), so later broadcasts skip it immediately instead of
  paying the 2s stall again; an evicted client is never resurrected
  and healthy clients are unaffected. The `/audio-ws` endpoint's
  finally still owns the connected-client count decrement and its
  graceful close is best-effort, so eviction cannot double-count or
  fault the endpoint teardown.
- Broadcast-delegate lifecycle (issues #257/#276/#289): start installs the static
  `AudioWebSocketBroadcaster.BroadcastAsync` delegate over this instance's
  client set; stopping (or a failed start that got as far as installing it)
  uninstalls it via `ClearBroadcast(...)`, so
  `SoundService` takes its null-delegate warning path instead of awaiting a
  stale closure over the disposed app instance's sockets. The clear only
  applies if the slot still holds this instance's delegate, and it is a
  single atomic compare-exchange (#276), so a concurrent restart's newer
  delegate can never be cleared by a losing clearer. Every exit path
  uninstalls and resets the client count only when its own clear owned the
  slot (#289) — a losing clearer leaves a newer instance's count untouched:
  the run task's own finally (crash/fault/lifetime stop, before
  `_isRunning` flips false), `StopAsync` — including its not-running path,
  which now only bails when there is nothing left to tear down — and a
  failed start. The next successful start installs a fresh delegate over
  the new client set. Lifecycle operations themselves are serialized
  (issue #311), so these clears can no longer race a concurrent
  start/stop generation at all; the identity compare-exchange remains
  the guard for the gate-free run-task exit.
- No per-profile scoping: the host serves the active profile's sounds; profiles
  are isolated at process level (one profile per running app instance).

## ngrok lifecycle (`NgrokService`, owned by `WebhookCoordinatorService`)

- The ngrok agent is started through the shared **`IProcessManager`** (tracked,
  entire-tree kill, covered by the shutdown kill-all backstop). The
  `ngrok version` install probe goes through the same manager too — async,
  reads started before a bounded 5 s wait, hung probes killed via the
  manager — so no process path in `NgrokService` bypasses tracking. The
  probe is implemented once in the shared **`NgrokVersionProbe`**
  (VyralBot.Core `ProcessManagement`, issue #152) used by `NgrokService`,
  the settings page and the setup wizard alike. The post-exit pipe drain
  polls stdout-buffer progress once the process has exited (stdout is
  captured line by line, so a grandchild holding the pipe open past ngrok's
  exit cannot hang the probe or lose the version-line installed signal).
  Once growth has been observed the drain stops after the buffer has been
  stable for 500 ms — the #224 short grace repurposed as a stability window
  from last observed growth; while the buffer is still growing — or nothing
  has been captured yet, which a starved pump looks like — it keeps polling
  up to a 3 s hard cap, so a late-pumped version line is not missed and a
  silent or continuously growing pipe terminates at the cap (issues #224/#315;
  worst post-exit wait ~3.5 s incl. pump observation, well under the old
  ~7 s — a healthy probe whose pipe reaches EOF still returns immediately,
  no grace spent). A probe that never exits still waits the
  full 5 s budget, is killed via the manager, and owes its teardown
  observation. All three call sites use
  the same captured-stdout signal, since the manager disposes exited
  processes.
- The tunnel's stdout/stderr are **drained for the life of the process** by
  background pumps (Debug-level only, awaited at stop). ngrok logs
  continuously; undrained redirected pipes fill the OS buffer, ngrok blocks
  on write, and the tunnel freezes mid-stream while still reporting
  connected.
- URL change detection: the local 4040 API is polled every 30 s. A disconnect is
  declared only after **3 consecutive failed checks** (a transient 4040 hiccup
  must not cascade into a Kick unsubscribe/resubscribe cycle), the poll is
  reentrancy-guarded, and a dead ngrok process stops the monitor.
- On a real URL rotation the coordinator persists the new URL and **automatically
  resubscribes** the active Kick webhooks (refreshing an expired Kick OAuth token
  first); when the URL bounces back unchanged, resubscription is skipped. If the
  stored token is missing/refresh fails, the UI is told to re-toggle Kick
  webhooks manually.

## CORS

No `UseCors` anywhere — no CORS headers are emitted, so browsers cannot read
responses cross-origin. Browser sources are served same-origin from this host.

## Secrets

- ngrok auth token: per-profile credentials JSON, never logged (not even its
  path — logs say only "saved"/"not found"). Doubles as the control API Bearer
  token (fixed-time digest compare). The ngrok command line carries it, so
  process-start logs deliberately omit arguments (ProcessManager rule).
- Deck tokens: 128-bit hex from `RandomNumberGenerator`, compared with
  `CryptographicOperations.FixedTimeEquals`, never logged.
- Webhook logs contain message IDs/headers/lengths only — never full payloads.
