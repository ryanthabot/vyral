# API, Web Server & ngrok

> The API & Webhooks category controls Vyral's embedded Kestrel web server and its ngrok tunnel — the shared infrastructure behind Kick webhooks, the OBS audio browser source, the loopback health endpoint, and the token-gated **Control API** (`/api/status`, `/api/stats/today`, `/api/version`, `POST /api/events/test`).

## Overview

Vyral runs a small ASP.NET Core (Kestrel) web server inside the desktop process, listening on **localhost only** (default port 5000), and optionally exposes it to the internet through an ngrok tunnel. Everything internet-facing flows through this one stack:

- **Kick webhooks** — channel events (follows, subscriptions, moderation, stream metadata) delivered from Kick's servers to `{public-url}/webhooks/kick`. This is the only platform that needs inbound webhooks: Twitch uses an outbound EventSub WebSocket and YouTube polls the API.
- **Browser-source audio** — the server hosts `audio.html` and the `/sounds/*` files plus a `/audio-ws` WebSocket, so OBS (or any browser) can play event sounds on the stream. See [Browser Sources](../stream-tools/browser-sources.md).
- **Health endpoint** — `GET /webhooks/health` returns a simple JSON status payload; it is loopback-only (the TEST HEALTH button opens the loopback URL whenever the local server is running, tunnel up or not — it is not gated on a tunnel URL existing (issue #166) — and tunneled/forwarded requests intentionally cannot reach it; see the tunnel host gate under [What you get once it runs](#what-you-get-once-it-runs)).
- **Control API** — a minimal, read-mostly JSON API under `/api` for community tools and streamer dashboards: live status, today's event counts, the app version, and a way to fire a test event over HTTP. Token-gated (see [The Control API](#the-control-api)).

The whole stack is managed from **Settings → API & Webhooks** and one prerequisite: the 4-step **Ngrok Setup Wizard**.

## User Guide

### First-time setup: the Ngrok Setup Wizard

Click **RUN SETUP** on the Ngrok Tunnel card. The wizard has four steps:

1. **Install ngrok** — opens the Microsoft Store page for ngrok and verifies installation by running `ngrok version`. ngrok must be on your PATH.
2. **Sign in** — opens https://dashboard.ngrok.com/login so you can create/log into an ngrok account.
3. **Copy your authtoken** — opens https://dashboard.ngrok.com/get-started/your-authtoken in an embedded browser, with a modal to paste the token into.
4. **Verify** — the TEST CONNECTION button checks the token's format, starts the web server and a real tunnel, POSTs an unsigned `{}` to `{public-url}/webhooks/kick` through the tunnel (the signature middleware's 401 proves the tunnel reaches Kestrel; `/webhooks/health` itself is loopback-only), and tears both back down. Passing this step means the entire pipeline works.

Finishing the wizard saves the token per-profile (a plaintext `ngrok_credentials.json` inside the profile folder) **and** writes it into ngrok's own machine-level config with `ngrok config add-authtoken` — so the token JSON is per-profile, but the ngrok agent config on your machine is shared across all profiles.

### The main screen

Three cards (plus a static "About Webhook Infrastructure" card):

**Ngrok Tunnel.** Shows RUN SETUP when setup is incomplete (ngrok missing or no token), otherwise CONFIGURE, which opens the inline ngrok configuration screen (see below).

**Webhook Server.** START / STOP buttons, a status dot and text, the current public URL, and two helpers:

- **COPY URL** — copies the tunnel URL to the clipboard.
- **TEST HEALTH** — opens `http://localhost:{port}/webhooks/health` in your browser to verify the local server (the health endpoint is loopback-only; tunneled/forwarded requests intentionally get a 403 there).
- **STOP is blocked while features depend on the server.** If Kick webhooks are enabled, stopping is refused and the card lists the active dependencies. Disable the webhooks first (in the [Kick settings](overview.md)), then stop.

**Server Configuration.**

- **Auto-start on Launch** — persists immediately when toggled. Turning it ON while stopped also starts the whole stack right away. On subsequent launches the stack starts automatically only if the toggle is set *and* a saved ngrok token exists.
- **Local Port** — default 5000; disabled while the server is running. Note the OBS audio browser source uses port 5000 (the page itself is port-agnostic now, but the server port must stay 5000 for the audio source — see [Browser Sources](../stream-tools/browser-sources.md)).

### The ngrok configuration screen

Reached via CONFIGURE on the Ngrok Tunnel card: an Authentication Token text box and a Region combo (us, eu, ap, au, sa, jp, in; default us) with a SAVE SETTINGS button.

Edits to the Authentication Token here **persist** (fixed 2026-08-15): Save calls `NgrokService.SaveAuthTokenAsync`, which writes the per-profile `ngrok_credentials.json` — the same file the setup wizard writes. Region and the other fields save normally too. (The dead `IsEnabled` flag was removed from the ViewModel; the entity column remains but is read by nothing.)

### What you get once it runs

- **Kick webhook events** start arriving. Enable the webhooks toggle in the Kick settings page (Settings → Platforms → Kick); it requires the server to be running, a stored Kick access token, and your Kick user ID. Once enabled, the server cannot be stopped until you disable them again.
- **Browser-source audio** — `http://localhost:5000/audio.html` becomes usable as an OBS browser source for event sounds (volume honored); see [Audio Settings](../stream-tools/audio.md) and [Sounds](../stream-tools/sounds.md).
- **A contained tunnel** — ngrok forwards the whole local port, but a tunnel-host gate in the embedded server treats any request carrying a non-empty `X-Forwarded-For`/`X-Forwarded-Host`/`X-Forwarded-Proto` header as tunneled **regardless of Host** (issue #166: ngrok appends `X-Forwarded-For` to every tunneled request, so forwarding headers can only demote a request, never upgrade it to loopback — a spoofed `Host: localhost` arriving through the tunnel is still gated, and a direct loopback client sending such a header merely fails closed). Tunneled requests may therefore only reach the two authenticated branches: `/webhooks/kick` (RSA signature) and `/api` (Bearer token). Everything else — the health endpoint, overlay pages, `/sounds/*`, `/audio-ws`, `/chatfeed/data`, `/songs/*` — answers 403 to tunneled requests and keeps working normally from `localhost` (plain loopback requests without forwarding headers pass untouched).
- **Auto-reconnect on launch** — with Auto-start on Launch enabled, each start of Vyral brings the whole stack up automatically during profile load.
- **Automatic Kick webhook healing on URL rotation** — if the free-plan tunnel URL changes, the coordinator refreshes the Kick token if needed and resubscribes the webhooks to the new URL (fixed 2026-08-15); the manual off/on toggle is only the fallback if that fails.

### The Control API

Four JSON routes under `/api`, aimed at community tools, overlay dashboards, and scripts. **Every** request must carry `Authorization: Bearer <token>` where the token is the **same webhook auth token** — i.e. the ngrok Authentication Token saved in your profile (see below). There is no separate API key to create.

| Route | Method | Returns |
|---|---|---|
| `/api/status` | GET | Live runtime status: uptime, platform connection states, OBS / restream state, per-platform viewer counts |
| `/api/stats/today` | GET | Event counts by type + platform recorded since **local midnight** (`{ date, sinceLocalMidnight, counts }`) |
| `/api/version` | GET | App version (informational + file version) and the .NET runtime version |
| `/api/events/test` | POST | Fires one canned test event — the exact same payloads as the [Event Testing](../chat-features/event-testing.md) page |

**Finding / setting the token.** The Bearer token is the ngrok Authentication Token: set it via the **Ngrok Setup Wizard** (RUN SETUP on the Ngrok Tunnel card) or the ngrok configuration screen (**CONFIGURE** → Authentication Token → SAVE SETTINGS). It is stored per-profile in `ngrok_credentials.json` inside the profile folder. If **no token is configured, the whole `/api` branch answers `503 {"error":"api_disabled"}`** — the API is off until you set one.

**Firing a test event.** `POST /api/events/test` with a small JSON body:

```bash
curl -X POST http://localhost:5000/api/events/test \
     -H "Authorization: Bearer <your-ngrok-auth-token>" \
     -H "Content-Type: application/json" \
     -d '{ "type": "twitch.cheer", "username": "CoolViewer", "message": "hi" }'
```

`type` must be one of the 17 ids in `TestEventPublisher.SupportedEventTypes` (e.g. `twitch.follow`, `twitch.channelpointsredeem`, `kick.host`, `youtube.superchat`, `discord.boost`); `username` and `message` are optional (defaulting to `TestUser123` / "This is a test message"). The event is published onto the real event bus — **the same warning as the Event Testing page applies: workflows really execute**. Unknown types return `400 {"error":"unknown_event_type","supported":[...]}`, bad JSON `400 invalid_json`, a missing type `400 missing_type` (with the supported list).

**Where you can call it from:**

- **Loopback** — the server binds localhost only, so anything on this PC (`http://localhost:5000/api/...`) works while the Webhook Server is started.
- **Over the internet via ngrok** — with the tunnel running, the same routes answer at `{public-url}/api/...`, and the Bearer token becomes the only thing standing between the public URL and your bot. That is by design (fixed-time token comparison, 16 KB body cap, no secrets in any response), but treat the ngrok token accordingly.

Failure responses are fail-closed: missing/malformed/wrong token → `401 {"error":"unauthorized"}` (with `WWW-Authenticate: Bearer`); bodies over 16 KB → `413 payload_too_large`; no token configured → `503 api_disabled`.

### Troubleshooting

| Symptom | Cause and fix |
|---|---|
| START fails with "port may be in use" | Another process (or a second Vyral remnant) holds the port. Free it or change Local Port while stopped. Remember the audio browser source needs port 5000. |
| "Ngrok is not installed" | ngrok is not on PATH. Install it (wizard step 1 links the Microsoft Store page) and confirm `ngrok version` works in a terminal. |
| Auto-start does nothing at launch | The toggle only fires when a saved ngrok token exists for the *current profile* — the token file is per-profile. Re-run the wizard (or save a token on the configuration screen) for that profile. |
| Kick webhook toggle will not enable | Requires the webhook server running, a Kick access token in the database, and a stored user ID. Start the server first; reconnect Kick if credentials are missing. |
| Public URL changed and Kick events stopped | Usually heals itself — the coordinator resubscribes automatically. If it warned instead, toggle Kick webhooks off and on to resubscribe manually. |
| STOP is refused | A feature (Kick webhooks) depends on the server; the card lists active dependencies. Disable them first. |
| Control API returns 503 `api_disabled` | No webhook auth token is configured for this profile — run the ngrok setup wizard or save a token on the configuration screen. |
| Control API returns 401 `unauthorized` | The Bearer token does not match the profile's ngrok Authentication Token (the exact string from ngrok's dashboard, saved via wizard or CONFIGURE). |

## How It Works (Developer)

The full internals — middleware order, signature validation, subscription orchestration, process management — are documented in [Web Server (Architecture)](../architecture/web-server.md). The essentials for this settings page:

- `WebServerSettingsViewModel.InitializeAsync()` loads the `WebServerSettings` DB row plus the ngrok token from the per-profile JSON, and computes `IsSetupComplete = ngrok on PATH && token non-empty` by spawning `ngrok version`.
- START requires setup to be complete, saves settings, then calls `WebhookCoordinatorService.StartAsync()` — Kestrel first, then the tunnel, then persisting `CurrentTunnelUrl` and `LastStarted` back to the DB.
- STOP is gated by `WebhookCoordinatorService.CanDisableWebServer()`, which consults the `WebServerDependencyTracker` ("Kick" registers a dependency while webhooks are active).
- `OnAutoStartOnLaunchChanged` persists immediately and, if turned ON while stopped, starts the stack on the spot (`WebServerSettingsViewModel.cs:482-499`).
- Boot-time auto-start is handled once, in `WebhookCoordinatorService.InitializeAsync()` during profile load — deliberately not repeated elsewhere to avoid a double start/stop cycle.

## Files & Code

| File | Role |
|---|---|
| [WebServerSettingsView.xaml](../../src/VyralBot.UI/Views/WebServerSettingsView.xaml) | Both screens: the three main cards and the inline ngrok token/region editor |
| [WebServerSettingsViewModel.cs](../../src/VyralBot.UI/ViewModels/WebServerSettingsViewModel.cs) | Load/save, start/stop with dependency gating, setup-completeness check, auto-start side effect |
| [NgrokSetupWizardViewModel.cs](../../src/VyralBot.UI/ViewModels/NgrokSetupWizardViewModel.cs) | The 4-step wizard, including the end-to-end tunnel test (unsigned POST to `/webhooks/kick` expecting 401 — health is loopback-only) and the token save + `ngrok config add-authtoken` write |
| [WebServerEntities.cs](../../src/VyralBot.Data/Entities/WebServerEntities.cs) | `WebServerSettings` entity (single row, Id=1) and `WebhookSubscription` |
| [WebhookCoordinatorService.cs](../../src/VyralBot.Api/Services/WebhookCoordinatorService.cs) | Orchestrates Kestrel + ngrok + Kick subscriptions; auto-start; URL-change warning |
| [NgrokService.cs](../../src/VyralBot.Api/Services/NgrokService.cs) | Spawns the ngrok process, polls its local API for the public URL, monitors for changes, persists the per-profile token |
| [WebServerService.cs](../../src/VyralBot.Api/Services/WebServerService.cs) | The embedded Kestrel host: controllers, validation middleware, static files, `/audio-ws` |
| [ApiController.cs](../../src/VyralBot.Api/Controllers/ApiController.cs) | Control API routes: `/api/status`, `/api/stats/today`, `/api/version`, `POST /api/events/test` |
| [ControlApiAuthMiddleware.cs](../../src/VyralBot.Api/Middleware/ControlApiAuthMiddleware.cs) | Fail-closed Bearer gate for every `/api` path (token = webhook token, fixed-time compare, 16 KB body cap) |
| [TunnelHostGateMiddleware.cs](../../src/VyralBot.Api/Middleware/TunnelHostGateMiddleware.cs) | Tunnel-host containment: any request carrying a non-empty `X-Forwarded-For`/`X-Forwarded-Host`/`X-Forwarded-Proto` header is treated as tunneled regardless of `Host` (forwarding headers can only demote, never upgrade to loopback; a direct loopback client sending such a header fails closed) and may only reach `/webhooks/kick` + `/api`, 403 everything else; plain loopback `Host` without forwarding headers passes untouched (issues #86, #166) |
| [ControlApiStatusService.cs](../../src/VyralBot.Api/Services/ControlApiStatusService.cs) | Builds the `/api/status` payload: uptime, platform/OBS/restream state, viewer counts |
| [TestEventPublisher.cs](../../src/VyralBot.Integrations/Testing/TestEventPublisher.cs) | The 17 canned test-event payloads — shared by the Event Testing page and the control API |

The settings-page save path — token and DB fields together (the token write was added 2026-08-15):

```csharp
// WebServerSettingsViewModel.cs — SaveSettingsAsync
var settings = new WebServerSettings
{
    Id = 1,
    Port = Port,
    NgrokRegion = NgrokRegion,
    AutoStartOnLaunch = AutoStartOnLaunch,
    CurrentTunnelUrl = PublicUrl
};
await _dataService.SaveWebServerSettingsAsync(settings);

// The Authentication Token persists via the ngrok service (same file the wizard writes)
if (!string.IsNullOrWhiteSpace(NgrokAuthToken))
    await _ngrokService.SaveAuthTokenAsync(NgrokAuthToken);
```

The wizard's completion path — the only place the token is persisted, in two places at once:

```csharp
// NgrokSetupWizardViewModel.cs — OnCompleteSetupAsync
await _ngrokService.SaveAuthTokenAsync(_savedNgrokAuth);   // <profile>/ngrok_credentials.json
Process.Start(new ProcessStartInfo
{
    FileName = "ngrok",
    Arguments = $"config add-authtoken {_savedNgrokAuth}", // machine-level ngrok config
    ...
});
```

## Gotchas / Status & Known Issues

- **The Control API reuses the webhook token on purpose** — there is deliberately no second credential to manage; the ngrok Authentication Token is the Bearer token. The trade-off: anyone who can start a tunnel for this ngrok account can call the API, so treat the token like a password. The gate is a path-prefix middleware, so any future route under `/api` is auth-gated by construction, including through a public tunnel.
- **`POST /api/events/test` fires real events** — same payloads as the [Event Testing](../chat-features/event-testing.md) page, same consequences (workflows execute, currency is awarded). Point it at a scratch profile when experimenting.
- **Token edits in the Ngrok Configuration screen persist** (fixed 2026-08-15) — Save writes `ngrok_credentials.json` through `NgrokService.SaveAuthTokenAsync`, the same file the wizard writes.
- **`WebServerSettings.IsEnabled` is a legacy column** — removed from the ViewModel on 2026-08-15; the column still exists in the table but nothing reads or writes it.
- **URL rotation heals automatically** — the coordinator refreshes the Kick OAuth token if needed and resubscribes the webhooks to the new URL; the manual off/on toggle remains only as the failure fallback (fixed 2026-08-15).
- **The audio browser source needs port 5000** — `audio.html` is port-agnostic now (it derives its URLs from `window.location`), but OBS must point at the port the server actually listens on, and the server-side port is what this page configures; the Audio page pins its display to 5000 ([Browser Sources](../stream-tools/browser-sources.md)).
- **The token file is plaintext** per profile, and the wizard also writes machine-level state (the `ngrok config add-authtoken` write is intentional — the ngrok agent needs it). The legacy `VYRALBOT_NGROK_CLIENT_ID/SECRET` user-environment writes are gone (removed 2026-08-15).
- **`NgrokSetupView.xaml` / `NgrokSetupViewModel.cs` are dead code** — a previous-generation UI never referenced by navigation; the active flow is `NgrokSetupWizardView(ViewModel)`.
