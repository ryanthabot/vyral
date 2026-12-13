# WorkflowRuntime (graph interpreter + run registry)

`src/VyralBot.Workflows/Runtime/WorkflowRuntime.cs` — DI **singleton**
(`App.xaml.cs`), interprets a `Workflow` graph from its entry node with
Next/Branch routing, native loop interpretation, error branches, the
workflow-level Error Handler chain, a hard step budget (`MaxSteps` 200) and
fire-and-forget safety (`ExecuteAsync` never throws; results persist to the
WorkflowExecutions history table).

## Per-workflow run cancellation (2026-11)

`ExecuteAsync` registers each run in an internal registry
(`_activeRuns`: workflow id → run key → linked `CancellationTokenSource`).
The linked token carries the caller's `ctx.CancellationToken` **plus** the
run's own cancel signal, and is threaded through the interpreter
(`RunChainAsync`/`RunLoopAsync` check it between nodes; a cancelled run ends
with Status `"Cancelled"`). The run unregisters in a `finally` and then
disposes its linked CTS (#115) — unregister-first so a concurrent
`CancelWorkflowRuns` can never surface an `ObjectDisposedException` (it
already catches that race); disposal runs on success, fault and
cancellation exits alike, so no linked source leaks per run.

Public API for hosts (the runtime is a singleton, so every caller shares the
registry):

| Member | Purpose |
|---|---|
| `CancelWorkflowRuns(workflowId)` | Signals every in-flight run of one workflow; returns the count signalled |
| `HasActiveRuns(workflowId)` | True while at least one run is in flight |
| `ActiveRunCount` | Total in-flight runs (diagnostics) |

### Delete/disable wiring (2026-11-07)

`WorkflowTriggerService.LoadWorkflowsAsync` snapshots the cached workflow ids
before each reload and calls `CancelWorkflowRuns(id)` for every id that
vanished after the reload. All delete paths (automation page, flow editor side
panel, component orphan sweep, commands page) and the enable/disable toggle
call `ReloadAsync` right after the row changes, so a workflow deleted or
disabled mid-run stops at its next between-node check and its history row
records Status `"Cancelled"`. Remaining seam: nodes observe
`ctx.CancellationToken`, which is get-only on `ExecutionContext` — registry
cancellation stops the interpreter **between** nodes but cannot interrupt an
in-flight node await (`wait_for_response`, `http_request`). Surfacing the
linked token to nodes needs an `ExecutionContext` change (mutable/linked
token).

## Stream-control blocks + IStreamControlWorkflowBridge (2026-11-07)

Four "Streaming" section blocks (`Nodes/BuiltIn/StreamControlNodes.cs`,
catalog entries in `BlockCatalog`) let chat/workflow triggers control the
stream: `obs_scene` (param `SceneName`, variable-substituted), `obs_stream`
(param `Action` = Start/Stop), `obs_replay` (no params) and `twitch_clip`
(no params).

The Workflows engine keeps its no-Integration-dependencies rule
(`VyralBot.Workflows.csproj` references Core + Data only), so these nodes use
the same seam as `IDiscordWorkflowBridge`: they resolve
`Abstractions.IStreamControlWorkflowBridge` (new file
`Abstractions/StreamControlWorkflowBridge.cs`) from `ctx.Services` and fail
the node — never throw — when it is not registered. The **UI layer** must
register an implementation adapting over the OBS remote bridge
(`UI/Services/VyralDeck/ObsRemoteBridge` / obs-websocket client — scene,
stream start/stop, SaveReplayBuffer) and the Twitch Helix clip call
(`IStreamActionsService.TwitchCreateClipAsync` / `ITwitchService.CreateClipAsync`).

Failure semantics (all four): bridge outcomes map `Ok=false` onto
`NodeResult.Fail(message)` — routable through the node's error branch like
`play_sound`; helpful messages for OBS offline / remote control disabled /
replay buffer not running / Twitch disconnected or offline. Run-level
cancellation is rethrown (WaitNode pattern) so the run records `"Cancelled"`.
Both success and failure info-log through `ctx.Logger`.

## Lights blocks + ILightsService

Two "Lights" section blocks (`Nodes/BuiltIn/LightsNodes.cs`, catalog entries
in `BlockCatalog`) let any flow — including a `rewardredeemed` event flow —
drive the configured room lights: `lights_flash` (params `Color` color
picker default `#FF00AA`, `Times` number default 5 clamped 1–20,
`IntervalMs` number default 250 clamped 50–5000; all variable-substituted,
unparsable numbers fall back to the defaults, empty color passes null) and
`lights_power` (param `Action` = On/Off, substituted; anything else fails
the node without touching the lights).

Like `play_sound`, the nodes resolve a **Core** service lazily from
`ctx.Services`: `VyralBot.Core.Services.StreamEffects.ILightsService`
(`FlashAsync`/`SetPowerAsync` → `LightsResult`), so the Workflows project
keeps its Core+Data-only references and never references Integrations. The
**UI layer** registers `VyralBot.Integrations.Lights.LightsServiceAdapter`
over the existing `ILightsClient` singleton (same `LightsManager` instance
as the VyralDeck/chat triggers — shared provider config re-read per call and
shared one-effect lock; no new config keys or safety settings). The adapter
maps the client's ❌/⚠️-prefixed messages (and any throw, with the caught
text scrubbed through the shared lights sanitizer — issue #249) to a failed
`LightsResult`; the nodes map that onto `NodeResult.Fail(message)` so
unconfigured lights, an offline bridge or an already-running effect route
to the error branch. Run-level cancellation is rethrown (WaitNode pattern).
Only the shipped surfaces exist today: Hue + generic webhook, flash and
power — no scenes/groups/brightness.
## Show-alert block + IWorkflowAlertService (Core)

One "Streaming" section block (`Nodes/BuiltIn/ShowAlertNode.cs`, catalog entry
in `BlockCatalog`) puts an alert overlay on screen from any workflow —
including a `rewardredeemed` redemption workflow, so a single redeem can fire
an overlay, a sound (`play_sound`) and an OBS scene (`obs_scene`) together:
`show_alert` (params `Title` required, `Username` defaulting to `{username}`,
optional `Message` and `ImageUrl`, all variable-substituted).

Like `play_sound`, the node resolves a Core service lazily from
`ctx.Services` — `VyralBot.Core.Services.Alerts.IWorkflowAlertService`
(new `Services/Alerts/` folder, string-only so no WPF types leak into Core or
the Workflows engine, whose references stay Core + Data only). The **UI
layer** registers the implementation (`AlertWorkflowAdapter` in
`App.xaml.cs`, beside `StreamControlWorkflowAdapter`) adapting over
`UI.Services.IAlertService`, always with `applySettings: true`: the persisted
gating is reused, never bypassed — do-not-disturb
(`Notifications.DoNotDisturb`), the master alerts toggle, and the per-event
toggles (`AlertService.IsEventAlertEnabled`, keyed by alert title) — and the
persisted duration/animation/position remain the source of truth, which is
why the block exposes no styling params in v1.

Reporting: `IAlertService.ShowAlertAsync` returns void and silently no-ops
when suppressed, so `IAlertService` gained an additive
`TryShowAlertAsync(...)->Task<bool>` (default interface implementation
delegating to `ShowAlertAsync`, so existing implementers/fakes keep
compiling; `AlertService` overrides it with the real gating-aware result,
false on suppression/exception, true when shown or accepted into the
bounded FIFO queue). The adapter maps that bool onto
`WorkflowAlertOutcome(Shown, Message)`. Node semantics mirror
`StreamControlNodeHelper`: missing service or blank title fails without
touching the service, `Shown=false` maps onto
`NodeResult.Fail(message)` (error branch / workflow Error Handler), service
exceptions fail instead of throwing, and run-level cancellation is rethrown
so the run records `"Cancelled"`.

## HTTP Request block — SSRF guardrails, response cap, status semantics

`Nodes/HttpNode.cs` (`http_request`; params `Method`/`Url`/`Headers`/`Body`/
`SaveAs`, all but `Method` `{variable}`-substituted — `Headers` is split per
configured line first and each half substituted separately with CR/LF
stripped, so a variable cannot inject header lines; `SaveAs` is substituted
too). This block is reachable with viewer-steerable variables (e.g. a
community-shared flow with `Url = https://{args}`), so it may only talk to
the public internet:

- **Address check before connecting.** The host is resolved and *every*
  resulting address must be public (`HttpRequestNode.IsPublicAddress`):
  loopback, RFC1918, link-local (incl. `169.254.169.254` cloud metadata),
  CGNAT `100.64/10`, `0/8`, documentation/benchmark/multicast/reserved
  ranges, IPv6 ULA/link-local/site-local, and v4-mapped/NAT64/6to4 forms
  embedding a non-public IPv4 are refused. A mixed public+private DNS answer
  is refused outright. Literal-IP hosts skip DNS. Exotic IPv4 spellings
  (decimal/octal/hex/short forms — `2130706433`, `0177.0.0.1`, `0x7f.0.0.1`,
  `127.1`) are normalised by `System.Uri` and classified by the resulting
  canonical address; the trailing-dot form of a literal (`127.0.0.1.`,
  `0x7f.0.0.1.`) is classified by parsing the dot-trimmed host, so it can
  never slip past the literal check into resolver-dependent handling.
  Public addresses in exotic spellings stay allowed (normalised safely);
  a trailing-dot *hostname* (`example.com.`) resolves as before.
- **Redirects are manual** (max `MaxRedirects` = 5 hops, `307/308` preserve
  method+body, `303`/`301`+`302`-POST downgrade to GET) and each hop —
  including every redirect target — is re-validated before it is sent.
  `Authorization`/`Cookie` are dropped on a cross-origin redirect.
- **Connect-callback backstop.** The shared `SocketsHttpHandler` disables
  proxies and installs a `ConnectCallback` that re-resolves, re-checks every
  address, and dials only a validated address — closing the DNS-rebinding
  race between the pre-check and the connect. (An injected test handler
  bypasses sockets, so tests rely on the pre-check, which runs either way;
  the internal handler/resolver seam exists for `VyralBot.UI.Tests` via
  `InternalsVisibleTo` on the Workflows project.)
- **Response cap.** The body is streamed (`ResponseHeadersRead`) under one
  overall 15 s deadline (linked token — `HttpClient.Timeout` alone stops
  covering the download once headers are read) and capped at
  `MaxResponseBytes` = 1 MiB. An oversized response is truncated at the cap,
  stored, and **fails** the node.
- **Status semantics.** Only 2xx succeeds. Non-2xx (incl. a redirect with no
  `Location`) fails the node to its error branch — but `{http_status}` and
  the capped body are stored first, so an error handler can inspect them.
  Error messages use a redacted URL — user-info, query string and fragment
  stripped (a `?token=...` in a substituted URL must never reach the error
  branch, logs or chat) — and transport/resolver exception text embedded in
  a message is scrubbed the same way, since it can contain the full URL.
  The invalid-URL message echoes only the redacted form as well. The
  server-supplied reason phrase echoed alongside a non-2xx status is
  scrubbed the same way (issues #161/#189): control chars stripped, embedded
  URLs lose user-info/query/fragment, a bare `?token=…`/`#…` truncates the
  rest, and a sensitive credential assignment is dropped with **any**
  separator — `token=…`, `token:…`, `token;…`, spaced forms (`token = …`),
  quoted values, percent-encoded separators (`token%3A…`, `token%3D…`), or
  an auth-scheme prefix (`Bearer …`, `Basic:…`, `Authorization:Bearer …`) —
  including the encoded-whitespace (`%20`/`%09`/`%0B`/`%0C`), double-encoded
  (`%2520`-style, #204/#234), triple-encoded (`%252520`-style, #250) and
  quadruple-encoded (`%25252520`-style, #307) separator forms — recognised
  escape lengths are 3, 5, 7 or 9 chars, so quintuple-encoded forms
  (`%25252525XX`) stay beyond the bound and untouched — and repeated
  separator runs standalone
  (`token %3D%3D …`, #250) or glued to the name (`token== …`,
  `token:= …`, `token;== …`, #328) —
  whitespace collapsed, and the phrase capped at
  `MaxReasonPhraseLength` = 128 chars. The scrubbing lives in the shared
  `VyralBot.Core/Services/Security/ReasonPhraseScrubber.cs` (also used by
  `DiscordService.ValidateTokenAsync` for its rejection log, the only other
  `ReasonPhrase` echo in `src/` — see
  [reason-phrase-scrubber.md](reason-phrase-scrubber.md)); the numeric
  status code is always surfaced, and benign phrases (e.g. `Not Found`,
  `Token Expired`) pass through unchanged. CRLF or
  whitespace substituted into the *host* makes the URL invalid (blocked);
  in the *path* it is percent-encoded by `Uri`, never sent raw.

Breaking change, by design: flows that used this block to call LAN-only
endpoints (Hue bridge, Home Assistant, router admin, `localhost` APIs) now
fail with a "non-public IP address" error. Those targets keep their
dedicated integrations (e.g. the lights webhook client), which are
streamer-configured rather than URL-variable-driven. Regression coverage:
`tests/VyralBot.UI.Tests/HttpRequestNodeSecurityTests.cs`.
