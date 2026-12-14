# VyralDeck (StreamDeck / mobile companion)

## Overview
VyralDeck turns a phone (or any LAN client) into a Stream Deck for VyralBot.
The desktop app runs a **LAN-only companion server** — its own Kestrel host,
separate from the loopback webhook server — that paired phones connect to over
WebSocket to press buttons, edit the deck layout and run ad-hoc tools. The
server is **off by default** and started from the StreamDeck page (Restream
group in the sidebar); every session must carry a per-device token issued
through PIN pairing.

- Desktop source: `src/VyralBot.UI/Services/VyralDeck/` (all files below)
- Desktop UI: `StreamDeckViewModel` + `StreamDeckRowModels` (`ViewModels/`)
- Mobile app: `mobile/vyral_deck/` (Flutter, iOS + Android, LAN-only)
- **Wire protocol (authoritative): `mobile/vyral_deck/PROTOCOL.md` (v1)**

## Desktop server (`DeckServer.cs`)
| Endpoint | Auth | Purpose |
|---|---|---|
| `GET /vyraldeck/info` | none | Identity JSON (`app`, `serverName`, `protocol`, `tcpPort`, `discoveryPort`, `pairedDevices`) — lets a phone verify the host before pairing |
| `POST /vyraldeck/pair` | PIN | `{pin, deviceName}` → `{ok, token, serverName, protocol}` or 403 + error |
| `GET /vyraldeck/ws?token=…` | token | The session WebSocket (401 on unknown token); echoes the `vyraldeck` sub-protocol when offered |
| UDP :5198 | none | Discovery: client broadcasts `VYRALDECK_DISCOVER`, server replies `{app, serverName, tcpPort}` |

- TCP port **5199** by default (configurable; port is probed for availability
  before start), bound on all interfaces — LAN only by design.
- **Start honesty (issue #485):** `StartAsync` keeps its 300ms bind grace,
  but only claims running when the run task has NOT completed inside that
  window. A host that faults during startup (e.g. the port grabbed between
  the probe releasing it and Kestrel binding) logs the failure, tears the
  failed start down (state pump + discovery responder stopped, host
  disposed through the same bounded per-port-tracked path as `StopAsync`,
  generation fields cleared), fires no `IsRunningChanged(true)`, leaves
  `IsRunning` false and returns `false` — instead of overwriting the dead
  host's state with a false "Server running".
- **Post-claim fault self-report (issue #532):** a fault surfacing JUST
  AFTER the grace check (heavy load delaying the bind fault) can no longer
  be overwritten into a permanent false "running". `StartAsync` stamps a
  run generation under `_stateLock`, attaches a generation-guarded exit
  observer to the run task at dispatch, and makes the running claim under
  the same lock with a liveness+generation recheck. When the host exits
  unexpectedly on a claimed generation, the observer flips `IsRunning`
  false, fires `IsRunningChanged(false)`, stops that generation's state
  pump + discovery responder (a later `StopAsync` is a no-op once not
  running, so nothing else would stop them), and logs the honest
  unexpected-exit fault — promptly, with no lifecycle call needed.
  Intentional stops cannot false-alarm: `StopAsync` and the failed-start
  teardown advance the generation BEFORE cancelling the run token, so
  their completions are stale-generation no-ops for the observer; the
  #485/#402/#411 bounded teardown and the #437 shared stop budget are
  unchanged.
- On connect the server sends a `welcome` message: current `layout`, live
  `state` (`Twitch`/`Kick`/`YouTube` keys stay PascalCase — the phone looks
  them up by .NET spelling) and the full action `catalog` (so the mobile
  editor never hardcodes a copy).
- Push channels: `config` (layout changed on either side), `state` (a platform
  went live/offline via `IStreamLiveRegistry`, plus a deduped 20s pump for the
  context keys), `press_result`, `pong`, `error`.
- **Broadcast/close bounds (issues #392, #402, #436):** `BroadcastAsync` encodes the
  payload to bytes once, then fans out concurrently. Sends serialize per
  client on its send lock (`_sendLock`); the lock wait and the actual socket
  send are bounded separately at 2s each (`DeckClientConnection.SendRawAsync`):
  a lock-wait timeout/cancellation only drops that broadcast's frame, while
  the socket send gets a fresh 2s budget measured from lock acquisition —
  concurrent broadcasts queueing behind a healthy slow send can no longer
  consume the queued frame's budget and evict the healthy client (#436,
  mirroring the `/audio-ws` #401 gate). An actual-send timeout or fault is
  logged (Warning) per client and the client is
  evicted (removed from the set, socket aborted/disposed best-effort) so
  later broadcasts don't repay its timeout — the same shape as the
  `/audio-ws` broadcast (#365/#380). A failed actual send also condemns the
  connection before releasing the lock, so broadcasts queued behind it
  recheck and drop their frame instead of sending to the dead socket.
  `StopAsync` closes clients concurrently
  and each close is bounded the same way (abort/dispose on timeout), so a
  stalled phone can no longer hang state pushes or shutdown. The remaining
  adjacent paths carry the same bounds (#402): direct per-connection sends
  (welcome, `press_result`, `pong`, `error`, `config_saved`)
  route through `SendDirectAsync` — the socket layer links the caller's
  token with the per-phase 2s timeouts for every send, and an actual-send
  timeout/fault
  logs per client and evicts (a caller-cancelled actual send still propagates as a
  normal disconnect); unpair (`DisconnectDeviceAsync`) fans its closes out
  concurrently instead of awaiting them one by one; and `StopAsync` bounds
  the Kestrel host disposal itself at 5s (`DisposeAppBoundedAsync`, mirroring
  `WebServerService` #347/#366). Issue #424: those phases no longer stack
  their own bounds — client closes (still capped at the per-client 2s as a
  `min()` inside `CloseAsync`), the run-task wait and the host disposal all
  draw from ONE shared 5s monotonic stop budget (mirroring WebServer #396),
  so a fully stalled stop caps at ~5s total instead of ~12s even though
  Issue #440: the per-client close cap is now also non-cooperative — the
  close task itself is awaited under the cap, so a socket whose
  `CloseAsync` ignores its token is aborted/disposed at cap expiry (the
  abandoned close observed by a continuation that owns the close CTS)
  instead of hanging the stop past the shared budget forever.
  `Dispose` sync-blocks on the same path; on timeout it warns, tracks the abandoned
  disposal per port (continuation observes any eventual fault), refuses a
  same-port restart until it settles, and does not claim a clean
  "Server stopped" while the listener may still be held. The bounded-path
  warnings (disposal timeout/fault, direct-send and broadcast stall/fault)
  and the `Log()` helper are try/catch-guarded (#414): a throwing logger
  can never fault shutdown or skip pending tracking / client eviction.
  Disposal-task creation sits inside the try (#461, mirroring WebServer
  #433/#453): a synchronous throw from `DisposeAsync()` is caught as a
  settled faulted disposal (logged, `StopAsync` cleanup still runs) instead
  of escaping `StopAsync`; a settled fault retains no pending entry, while
  a timeout still tracks the abandoned disposal before logging.
- **Stream-context keys:** the state map also carries optional strings the
  mobile app renders as status chips — `nowPlaying` (current song-request
  title via `ISongRequestService.GetCurrentSongRequestAsync`), `uptimeText`
  (compact "2h 14m", same `Stream.StartedAtUtc` config source the `!uptime`
  command reads) and the `deathCount` string (the shared `!death` counter,
  see `docs/features/death-counter.md`; its `CountChanged` event pushes
  immediately, the 20s pump is the fallback). All are resolved lazily from
  `IServiceProvider` and the keys are omitted when the service/data is
  unavailable or empty; older clients ignore unknown keys.
- Client messages: `press` (saved button by id), `action` (ad-hoc tool, no
  saved button), `config_set` (persist an edited layout), `ping`.
- `LanAddress` picks the primary private IPv4 (gateway + 10.x/172.16-31/192.168)
  so the UI can show the address phones should connect to.

## Pairing & security (`DeckPairingStore.cs`)
- **PIN lifecycle:** 6-digit PIN generated with `RandomNumberGenerator`,
  valid **10 minutes**, shown in the StreamDeck page. A PIN is **consumed on
  success — it pairs exactly one device**; a new PIN must be generated for the
  next phone. PINs live only in memory.
- **Rate limiting:** max **5 failed pairing attempts per rolling minute**;
  further attempts get "Too many failed pairing attempts — wait a minute".
- **Per-device tokens:** 256-bit hex (`RandomNumberGenerator.GetHexString(32)`),
  persisted in the profile config KV (`VyralDeck.Devices`) so phones stay
  paired across restarts. Tokens are never logged.
- **Fixed-time compare:** token validation uses
  `CryptographicOperations.FixedTimeEquals` (`ValidateTokenAsync`), which also
  bumps the device's `LastSeenUtc`.
- **Unpair:** `RemoveDeviceAsync` raises `DeviceRemoved` → `DeckServer`
  immediately closes that device's live WebSocket session.
- All pairing state mutations are serialized through a `SemaphoreSlim` gate.

## Executor (`DeckActionExecutor.cs`) — 22 actions
`DeckActionExecutor` dispatches to existing Vyral services (OBS bridge, chat
senders, `IStreamActionsService` Helix/Kick mod APIs, sounds, alerts,
`WorkflowRuntime`, `ILightsClient`). It never throws — every failure returns a
message the desktop status line / mobile app can show.

| Category | Actions |
|---|---|
| OBS (3) | `ObsScene` (p1=scene), `ObsStreamStart`, `ObsStreamStop` |
| Chat (1) | `ChatSend` (p1=message, p2=twitch/kick/youtube, default twitch) |
| Twitch (8) | `TwitchClip`, `TwitchMarker` (p1=description), `TwitchRaid` (p1=channel), `TwitchStopRaid`, `TwitchClearChat`, `TwitchEmoteOnlyToggle`, `TwitchFollowerOnlyToggle`, `TwitchShieldToggle` (toggles read current chat settings then flip) |
| Kick (4) | `KickClearChat`, `KickEmoteOnly`, `KickFollowerOnly`, `KickSlowMode` (p2=on/off) |
| Audio (2) | `SoundPlay` (p1=file, p2=volume 0.0–1.0 clamped; fails honestly when the file is missing/invalid or nothing played — both sound outputs off / no audio output), `AlertShow` (p1=title, p2=message; fails when the alert is not accepted, via `TryShowAlertAsync`) |
| Automation (1) | `WorkflowRun` (p1=workflow name or id; runs via `WorkflowRuntime`, Platform="StreamDeck") |
| Smart home (2) | `LightsFlash` (p1=hex color, p2=times 1–10 default 3), `LightsPower` (p2=on/off) |
| Advanced (1) | `UriLaunch` (p1=uri) |

**URI allowlist:** `UriLaunch` only accepts `http`, `https`, `obs` and
`streamdeck` schemes — a paired phone cannot shell out to local executables
(`file:`, raw `.exe` paths). The launch is a deliberate `Process.Start`
shell hand-off (browser / Stream Deck app), NOT routed through `ProcessManager`,
so zero-orphan shutdown doesn't kill the user's browser.

`DeckModels.cs` defines `DeckActionType` (the one flat enum shared by desktop
page, LAN protocol and mobile app), `DeckButton`, `DeckPage` (**12 slots per
page**), `DeckLayout`, and `DeckActionCatalog` — the human-facing metadata
(display name, category, param labels/placeholders) serialized in `welcome.catalog`.

`ObsRemoteBridge.cs` is a lazily-connected obs-websocket client shared by the
three OBS actions: it locates the local OBS install, connects on first use,
reuses the socket and drops it on any failure so the next press reconnects.

## Layout persistence (`DeckLayoutStore.cs`)
- Source of truth: profile config KV key **`VyralDeck.Layout`** (JSON), with an
  in-memory cache shared by the desktop page and the server.
- Every save raises `LayoutChanged` → `DeckServer` rebroadcasts `config` to
  every connected phone, and the desktop page refreshes when a phone edited
  the layout. `config_set` from a phone persists on the PC and is echoed back
  to all clients including the sender.
- `Normalize` guarantees every page has exactly 12 slots (pads/trims).
- Corrupt JSON falls back to the default layout (Clip / Marker / Start / Stop
  buttons on the "Main" page) rather than crashing.
- Server settings (port, auto-start) persist as `VyralDeck.ServerSettings`.

## Mobile app (`mobile/vyral_deck/`, Flutter)
- **Screens:** `connect_screen.dart` (discovery + manual IP + PIN pairing),
  `deck_screen.dart` (button grid, page switching, long-press edit),
  `tools_screen.dart` (ad-hoc `action` messages without saved buttons).
- **Services:** `discovery.dart` (UDP 5198 broadcast), `pairing.dart`
  (`POST /vyraldeck/pair`; the whole exchange is bounded at 10s overall and
  the reply body is capped at 64KiB, so a host that stalls or trickles the
  response cannot wedge the pairing spinner or grow memory without limit —
  #484), `deck_connection.dart` (WebSocket session,
  token-authenticated; connect bounded at 10s and socket close at 3s so a
  sleepy/dead PC cannot wedge the dial or block reconnects — #448; a dial
  that completes after its timeout/supersession/dispose is closed on
  arrival via a connect-generation guard instead of leaking or adopting —
  #476; periodic `ping` heartbeat every 10s with 3 silent intervals
  (no inbound frame of any kind) declaring the peer dead and allowing
  reconnect, since the server only answers pings and has no heartbeat of
  its own — #476).
- **Core:** `models.dart` + `action_catalog.dart` mirror the desktop models;
  the catalog is refreshed from `welcome.catalog`.
- **Widgets:** `button_editor_sheet.dart` — the same editor as desktop, driven
  by the catalog metadata.
- Release builds land in `releases/` as the VyralDeck APK (never committed).

## Tests
- Desktop: `tests/VyralBot.UI.Tests/StreamDeckServiceTests.cs` (URI-action
  store: scheme allowlist enforcement, upsert/delete, trigger dispatch);
  `Issue392DeckServerBroadcastStallTests.cs` (bounded/evicting broadcast and
  close with stalled/faulting fake sockets);
  `Issue402DeckServerBoundedPathsTests.cs` (bounded host disposal with
  pending tracking, concurrent unpair closes, bounded direct sends);
  `Issue414DeckServerThrowingLoggerTests.cs` (throwing-logger guards on the
  bounded disposal/direct-send/broadcast paths);
  `Issue436DeckServerSendLockWaitTests.cs` (concurrent broadcasts: a queued
  broadcast no longer evicts a slow-but-healthy client on lock-wait budget,
  and a stalled client's actual-send timeout still evicts while the queued
  broadcast drops its frame without a second send);
  `Issue461DeckServerSyncThrowDisposalTests.cs` (synchronous-throw host
  disposal is a settled fault: bounded `StopAsync` cleanup, guarded fault
  warning, no pending entry; timeout still tracks pending before logging);
  `Issue485DeckServerStartHonestyTests.cs` (port grabbed after the probe
  faults Kestrel inside the bind grace: `StartAsync` returns `false`, no
  running event/state, failed-start teardown clears the generation; plus
  normal start/stop/restart and the occupied-port probe path);
  `Issue532DeckServerPostGraceFaultTests.cs` (fake run task faulted just
  after the grace check via the `RunTaskFactoryForTests` seam: running
  flips false + last event false + honest unexpected-exit log + pump/
  discovery stopped within a bounded wait and no lifecycle call;
  intentional stop does not false-alarm; in-grace fault keeps #485
  semantics; source pin for attach-at-dispatch/locked-claim/stop-stamp).
- Mobile: `mobile/vyral_deck/test/widget_test.dart` (`flutter test`);
  `mobile/vyral_deck/test/deck_connection_test.dart` (live-state parsing +
  #448 connect/close timeout and failure-mapping tests + #476 stalled-close
  abandon via dropping proxy, late-completing-connect close, dispose-during-
  connect, heartbeat dead-peer detection and healthy-pong pins);
  `mobile/vyral_deck/test/pairing_test.dart` (#484 pairing timeout against
  stalled/trickling hosts, oversized-body cap, happy path and wrong-PIN
  error mapping).
