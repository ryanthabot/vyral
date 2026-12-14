# VyralDeck LAN protocol (v1)

JSON over WebSocket. Server: VyralBot (Windows PC). Client: VyralDeck mobile app.
LAN-only by design; every session is authenticated with a paired-device token.

## Endpoints (desktop, port 5199 by default)

| Endpoint | Auth | Purpose |
|---|---|---|
| `GET /vyraldeck/info` | none | `{app:"VyralDeck", serverName, protocol, tcpPort, discoveryPort, pairedDevices}` |
| `POST /vyraldeck/pair` | PIN | body `{pin, deviceName}` → `{ok:true, token, serverName, protocol}` or 403 `{ok:false, error}` (rate-limited: 5 failures/min) |
| `GET /vyraldeck/ws?token=…` | token | the session WebSocket (401 when the token is unknown); offer the `vyraldeck` subprotocol — the server echoes it when offered (see below) |
| UDP :5198 | none | client broadcasts `VYRALDECK_DISCOVER` → server replies `{app:"VyralDeck", serverName, tcpPort}` |

## WebSocket messages

All messages are single-frame JSON objects with a `type` field (camelCase keys).

**Subprotocol handshake.** The client offers the `vyraldeck` WebSocket
subprotocol (`Sec-WebSocket-Protocol: vyraldeck`). When the client offers it
(matched case-insensitively), the server echoes `vyraldeck` back in the
handshake reply; when the client offers no subprotocol, the handshake
completes with none selected. Offer it: strict clients (e.g. browsers) may
refuse a handshake that ignores an offered subprotocol.

Server → client:

```jsonc
{ "type": "welcome", "serverName": "GAMING-PC", "protocol": 1,
  "layout": { "pages": [ { "id": "…", "name": "Main", "buttons": [ {"id":"…","label":"Clip","icon":"🎬","colorHex":"#9146FF","actionType":"TwitchClip","param1":"","param2":""}, …12 slots ] } ] },
  "state": { "Twitch": true, "Kick": false, "YouTube": false },
  "catalog": [ {"type":"TwitchClip","name":"Twitch: Create Clip","category":"Twitch","param1Label":null,"param2Label":null,"param1Placeholder":"","param2Placeholder":""}, … ] }

{ "type": "config", "layout": { … } }          // layout changed (phone or desktop edit)
{ "type": "state",  "state": { … } }           // live flags pushed on live/offline; context keys also refresh on a periodic pump (deduped)
{ "type": "press_result", "buttonId": "…", "ok": true, "message": "✅ Clip created." }   // saved-button press (buttonId present)
{ "type": "press_result", "ok": false, "message": "Unknown action 'Foo'." }               // ad-hoc action — no buttonId field
{ "type": "config_saved", "ok": true }
{ "type": "pong" }
{ "type": "error", "message": "…" }
```

`press_result` has two shapes, depending on which client message it answers:

- **Saved-button press** (client `press`): the frame includes `buttonId`,
  echoing the pressed button — both on the button-not-found failure
  (`ok:false`, "Button not found …") and on an executed press
  (`ok`/`message` taken from the action result).
- **Ad-hoc action** (client `action`, e.g. the mobile Tools tab — no saved
  button): the frame **omits `buttonId` entirely**, both when the action-type
  name is unknown (`ok:false`, "Unknown action '…'.") and when it executed
  (`ok`/`message` from the action result).

The remaining fields are the same on both paths: `ok` (boolean) and
`message` (result/failure text). Treat `buttonId` as optional — use it to
correlate a result with a button only when it is present.

Client → server:

```jsonc
{ "type": "press", "buttonId": "…" }                                  // fire a saved button
{ "type": "action", "actionType": "TwitchMarker", "param1": "boss", "param2": "" }  // ad-hoc tool
{ "type": "config_set", "layout": { … } }                             // save an edited layout
{ "type": "ping" }
```

`config_set` persists on the PC (config KV store) and is rebroadcast as
`config` to every connected client, including the sender.

## Server send timeouts

Every server send (broadcasts and direct replies alike) is bounded at 2s
per phase: the send-lock wait and the actual socket send each get their
own 2s budget, and the send budget is measured from when the lock is
acquired. A frame that cannot get the lock within 2s is simply dropped
(the connection stays up); only a client whose actual socket send times
out or faults is evicted. So if a client stops reading, the server may
drop/evict that connection after the timeout instead of
blocking on it — the client should simply reconnect (the paired token is
unchanged; no re-pairing is needed). The server also closes sessions on
stop and on unpair; unpair closes are best-effort and concurrent, so a
stalled client cannot delay the unpair of the others.

## Client connection lifecycle

The reference client (`deck_connection.dart`) bounds every phase so a
sleepy/dead PC cannot wedge the dial or block reconnects:

- **Connect: 10s.** The WebSocket dial fails fast with a timeout (not a
  token rejection) if the handshake does not complete in 10s. A
  `Future.timeout` does not cancel the underlying dial, so a handshake
  that completes *after* the timeout — or after a newer connect attempt
  started, or after dispose — is closed on arrival and never adopted as a
  session (attempt generation guard).
- **Socket close: 3s.** Closing a half-open socket is abandoned after 3s
  (the reference is already nulled), so reconnects never wait on a stalled
  close handshake.
- **Heartbeat: ping every 10s, dead after 3 silent intervals.** The server
  has no heartbeat of its own — it only answers `ping` with `pong`. The
  client sends `ping` every 10s on the live connection; *any* inbound
  frame (`pong`, `state`, `config`, …) resets the miss counter. After 3
  ping intervals with no inbound frame at all, the client declares the
  peer dead (PC asleep / network gone with no TCP close), tears the
  session down and reconnects. Older servers need no change: they already
  answer `ping` with `pong`.

## Live-state payload

`welcome.state` and every `state` frame carry the same map:

```jsonc
{ "Twitch": true, "Kick": false, "YouTube": false,
  "nowPlaying": "Never Gonna Give You Up",   // optional: current song-request title
  "uptimeText": "2h 14m",                    // optional: same source the !uptime command reads
  "deathCount": "42" }                       // optional: the shared !death counter
```

The optional context keys are strings, omitted whenever the PC cannot fill
them (no song playing, stream offline, service absent). Clients should render
only the keys they receive and ignore the rest; older clients ignore unknown
keys entirely (they read the platform flags only).

## Action types

`ObsScene` (p1=scene), `ObsStreamStart`, `ObsStreamStop`, `ChatSend` (p1=message,
p2=twitch|kick|youtube), `TwitchClip`, `TwitchMarker` (p1=description),
`TwitchRaid` (p1=channel), `TwitchStopRaid`, `TwitchClearChat`,
`TwitchEmoteOnlyToggle`, `TwitchFollowerOnlyToggle`, `TwitchShieldToggle`,
`KickClearChat`, `KickEmoteOnly` (p2=on/off), `KickFollowerOnly`, `KickSlowMode`,
`SoundPlay` (p1=file, p2=volume), `AlertShow` (p1=title, p2=message),
`WorkflowRun` (p1=workflow name), `LightsFlash` (p1=hex color, p2=times),
`LightsPower` (p2=on/off), `UriLaunch` (p1=uri).

The authoritative list rides along in the `welcome.catalog` message.
