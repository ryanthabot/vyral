# Stream FX / Smart Lights

## Overview
Smart-lights subsystem ("Stream FX"): flashes and on/off control of configured
lights, triggered from Discord mod commands, VyralDeck buttons, workflow
blocks (`lights_flash` / `lights_power`, e.g. a `rewardredeemed` event flow)
and the Settings page test button. Two providers behind one facade — Philips Hue (local bridge
v1 HTTP API, no SDK) and a generic webhook (Home Assistant / SmartThings /
LIFX cloud style).

## Source Files
- `src/VyralBot.Integrations/Lights/ILightsClient.cs` — provider contract; `FlashAsync`/`SetPowerAsync` return a user-facing result string and do not throw for transport/bridge failures (failure strings returned) — except caller cancellation, which propagates as `OperationCanceledException` from the caller's token on the webhook path (issue #309; Hue instead polls the token as its abort check and reports a stopped/failure string); `GetLightsAsync` throws a sanitized `InvalidOperationException` when lights cannot be listed (the webhook provider returns an empty list); also carries the default `CheckGateAsync` guardrail preflight (null = no block) that `LightsManager` overrides for the Discord command path
- `src/VyralBot.Integrations/Lights/HueLightsClient.cs` — Hue bridge v1 API client (flash with sRGB→CIE xy color conversion, snapshot + best-effort restore, power); polls an injected live abort check between flash toggles (and in ≤50ms slices of the inter-cycle delay) so a mid-flash provider kill stops the loop and restores; a mid-SetPower abort/failure likewise restores every already-switched light to its pre-batch power and reports switched/restored/not-attempted counts (issue #191) — and since issue #403 the batch PUTs themselves run with the same bounded concurrency (4) as the flash writes, each task re-probing the abort check after acquiring its semaphore slot so queued PUTs never issue after a mid-batch kill while in-flight PUTs complete and are then restored/counted, with the reported failure the first in target order (sanitized) and a mid-batch abort winning over same-batch PUT failures exactly like the flash cycle; since issue #424 the SetPower restore (`RestoreToggledPowerAsync`) runs with the same bounded concurrency (4) as the flash finally-restore, unknown priors still counted without a PUT and the exact restored/failures/unknown counts (#191) preserved per-index; the pre-batch priors snapshot reads with bounded concurrency (4) under a 5s overall deadline, failure strings never echo raw exception text (issue #216), and dot-segment light ids are refused before any request (issue #260). The pre-flash originals snapshot reads with the same bounded concurrency (4) under the same 5s overall deadline (issues #309/#351): a background poll in 50ms slices cancels the linked snapshot token, so a provider flip mid-snapshot stops promptly — even inside one hanging GET — with the in-flight reads cancelled, queued reads never issued, and no toggles; target order is preserved in the snapshot and a deadline expiry (or any non-abort GET failure) fails the flash with the first failure in target order, like a timed-out snapshot GET did before. Every Hue response body (lights list, per-light state, PUT result) is sent `ResponseHeadersRead` and read through a bounded stream copy with a 1 MiB cap under ONE 5s per-request deadline covering send + body (issues #351/#424 — one linked deadline CTS per request started at send time; before #424 the body read restarted a fresh 5s window after the headers, stacking to ~9.9s/request, mirroring the webhook error-body bound from #270): an oversized bridge body aborts the read and reports the existing sanitized failure instead of being buffered whole. The flash cycle PUTs and the finally-restores run with the same bounded concurrency (4, `MaxConcurrentPriorReads`) since issue #394: per-index result slots preserve the first failure/abort in target order (an abort recorded inside a cycle wins over a same-cycle PUT failure, and a caller-cancellation OCE still re-probes the abort reason exactly like the snapshot), each PUT task re-probes the abort check after acquiring its semaphore slot so PUTs queued behind the bound never issue after a mid-cycle kill while in-flight PUTs complete, the failure stops further cycles, and every restore is attempted on every path with the exact failure count — so an N-light x 20-cycle flash costs ~N/4 rounds of bridge latency per cycle instead of N sequential RTTs per cycle
- `src/VyralBot.Integrations/Lights/LightsFailureSanitizer.cs` — shared lights failure-text scrubber (issue #249): `ScrubDescription` (`ReasonPhraseScrubber.Scrub` plus dropping any remaining URL/path-shaped token) and `StripSecrets` (verbatim configured-secret stripping), used by Hue bridge descriptions, webhook body descriptions and the service adapter's unexpected-throw text so all three scrub identically
- `src/VyralBot.Integrations/Lights/WebhookLightsClient.cs` — POSTs `{action, color, times, intervalMs}` JSON with optional Bearer token; failures never echo raw exception text (issue #249, mirroring Hue #216): transport failures collapse to a generic reason, a numeric HTTP status is kept, the reason phrase is never read, and a non-2xx body description (JSON `error`/`message`/`description`/`detail`, or plain text) is surfaced only scrubbed. The body read itself is bounded (issue #270): the request is sent with `ResponseHeadersRead` (the default `ResponseContentRead` would buffer the whole body inside `SendAsync`) and the error body is then streamed with a 16384-byte cap (4× the 4096-char cap, aborting past it), decoded and sliced to the first 4096 chars — a huge/hostile webhook response can no longer buffer unboundedly before the cap applies. One linked 5s deadline CTS per request covers send + body (issue #440, mirroring Hue's #424 shape; the read-side bound itself is from #372/#351): deck/chat callers pass `CancellationToken.None` and the HttpClient timeout does not cover a headers-first body read, so a drip-fed error body previously held the read — and `LightsManager`'s shared effect lock across it — indefinitely; the deadline is applied once at request start and never restarted for the body, so headers arriving near the bound plus a trickling body cannot stack a second window (~10s/request before #440); expiry during the body surfaces the numeric status alone within the bound, while caller cancellation still propagates (#309). A body that faults mid-read surfaces the numeric status alone, as before. Caller cancellation propagates as `OperationCanceledException` instead of collapsing into a failure string (issue #309 — the Flash/SetPower catch-alls and the error-body read all rethrow when the caller's token is cancelled, so `LightsServiceAdapter`'s run-cancellation contract holds for the webhook provider too); an HttpClient timeout (token not cancelled) still collapses to the generic failure string
- `src/VyralBot.Integrations/Lights/LightsManager.cs` — facade routing to the configured provider ("Hue" | "Webhook" | "None"); config re-read per call so Settings changes apply without restart; holds the one-effect lock (one flash **or** power change at a time — concurrent triggers are dropped, not queued, issue #348); **enforces the device guardrails** (Provider=None kill — including aborting a Hue flash already running, via a live provider check handed to the Hue client that probes the provider only (single-key read) on the hot path, never the full snapshot per ≤50ms delay slice (issue #191) — offline gate, per-action flash cooldown, SetPower debounce, Settings-test exemption — see **Device guardrails** below) for every gated entry point, since they all funnel through this singleton; its `CheckGateAsync` peek is the non-consuming preflight the Discord dispatch runs before audit/publish
- `src/VyralBot.UI/Services/StreamEffectsConfigService.cs` — config KV facade + `StreamEffectsSnapshot`; the snapshot is ONE `GetConfigsByCategoryAsync("StreamEffects")` query mapped in memory (issue #368), and `GetProviderAsync` (the mid-effect probe) is a single-key read served from a 250ms-TTL cache that `SetAsync(LightsProviderKey, …)` invalidates immediately — repeated polls inside the TTL cost one SQLite read total, a faulting read is never cached (fail-closed, #139/#191). Issue #382: the constructor also subscribes to `ProfileSwitchedEvent` (shared `IEventBus` singleton, same hook as CurrencyService/WatchtimeService/ChatEventSettingsService) and drops the cache via `InvalidateCaches()` on every switch, so the previous profile's provider/config is never served to the new profile's effects until TTL expiry; the snapshot read stays uncached, so it already re-reads the new profile's values. Issue #389: the bus handler alone could lag under EventBus saturation (queued DropOldest channel — handler latency unbounded, event droppable), so the primary seam is now the synchronous `IProfileSwitchCacheRegistry` registration: `ProfileService.SwitchProfileAsync` drops this cache on the switch thread right after rewriting `current_profile.txt`, before publishing the event (bus subscription retained as belt-and-braces)
- `src/VyralBot.UI/Services/StreamEffectSubscriber.cs` — EventBus subscriber: `StreamEffectEvent` → `ILightsClient` / `IStreamDeckService`; started once at app startup, never throws
- `src/VyralBot.Core/Services/StreamEffects/` — `StreamEffectEvent`, `StreamEffectPayloads` (verb list, anchored `TryMatchVerb` detection, the pinned Discord-only reply, and the pinned ⛔ blocked reply for gate-refused lights verbs), `StreamEffectCommandRouter` (`!flashlights` requires Mod, `!lightson`/`!lightsoff` require SeniorMod, `!streamdeck` requires Admin — see Discord gating below; audited to ModActions; Discord mod channels only; both entry points expose a `LightsGateCheck` seam the composition root wires to the lights gate). On Twitch/Kick/YouTube the same verbs never fire: the unified chat handler replies once (`'!<verb>' runs only in Discord mod channels.`) and publishes/audits nothing
- `src/VyralBot.Core/Services/StreamEffects/ILightsService.cs` — Core-side lights seam (`FlashAsync` / `SetPowerAsync` → `LightsResult`) resolved by the workflow lights nodes; mirrors the `ISoundService` pattern so VyralBot.Workflows needs no Integrations reference
- `src/VyralBot.Integrations/Lights/LightsServiceAdapter.cs` — adapts the `ILightsClient` singleton onto `ILightsService` (❌/⚠️ messages → failed result, throws → failed result with the caught text scrubbed through `LightsFailureSanitizer` — credentials/URLs/paths/control chars stripped, numeric HTTP status kept, benign text unchanged, generic fallback when nothing survives, issue #249 — run cancellation propagates); registered in `App.xaml.cs` against the same LightsManager instance as deck/chat
- `src/VyralBot.Workflows/Nodes/BuiltIn/LightsNodes.cs` — `lights_flash` (Color/Times 1–20/IntervalMs 50–5000, variable-substituted, defaults #FF00AA/5/250) and `lights_power` (Action On/Off) nodes; unconfigured/offline/debounced/already-running fails the node so the error branch routes

## How it works
1. **Config** (per-profile config KV, category `StreamEffects`):
   `Lights.Provider`, `Lights.Hue.BridgeIp`, `Lights.Hue.AppKey`,
   `Lights.Hue.LightIds` (CSV), `Lights.Webhook.Url`, `Lights.Webhook.Token`,
   `Lights.Flash.Times`, `Lights.Flash.IntervalMs`, `Lights.Flash.Color`,
   `Lights.Flash.CooldownSeconds` (default **3**), `Lights.Power.DebounceMs`
   (default **1000**), `StreamDeck.Actions`. Defaults when a key is missing/empty (and, for the
   two ints, unparseable), from `StreamEffectsConfigService`
   (`DefaultProvider` / `DefaultFlashTimes` / `DefaultFlashIntervalMs` /
   `DefaultFlashColor`): provider **None**, flash times **5**, flash
   interval **250ms**, flash colour **#FF00AA**. Load/save round-trip via
   `StreamEffectsConfigService.GetSnapshotAsync` / `SaveSnapshotCoreSettingsAsync`;
   the Hue app key and webhook token are DPAPI-wrapped at rest by that facade
   (see Security).
   - **Hue clamps its flash inputs** (`HueLightsClient.FlashAsync`):
     times ≤ 0 falls back to the configured default (5 when none is wired),
     then times is clamped to **1–20**; an interval < 50ms becomes 250ms,
     then the interval is clamped to **50–5000ms**.
   - **The webhook provider does not clamp** (`WebhookLightsClient.FlashAsync`):
     it sends times/intervalMs **raw** — exactly as passed — in its JSON
     payload (`{action:"flash", color, times, intervalMs}`), so e.g.
     times 100 / interval 10 go out as 100 / 10. The only transformation is
     non-positive values: times ≤ 0 or intervalMs ≤ 0 are sent as `null`.
     The same Settings values therefore behave differently per provider:
     clamped on Hue, passed through raw on webhook.
2. **Hue discovery/pairing** (Settings page): Discover calls
   `https://discovery.meethue.com` (manual IP entry as fallback — no local
   SSDP/mDNS scan); Pair POSTs `{"devicetype":"vyralbot#streamfx"}` to
   `http://<ip>/api` and stores the returned username (link-button flow; Hue
   error 101 → "press the link button" message).
3. **Triggers** (all funnel into the single `ILightsClient` singleton):
   - VyralDeck buttons `LightsFlash` / `LightsPower` → `DeckActionExecutor`
   - Discord mod commands (both `ModCommandEngine` and
     `StreamEffectCommandRouter` entry points; tier and channel gating in
     **Discord gating** below) → `StreamEffectEvent` on the EventBus →
     `StreamEffectSubscriber`. Both entry points run their tier check
     first, then funnel into the one shared
     `StreamEffectPayloads.DispatchAsync` helper: it validates arguments
     once (`streamdeck` needs a non-empty action; a `flashlights` colour,
     when present, must be `#RRGGBB` — the subscriber drops an empty deck
     action and Hue rejects a malformed colour, so neither may be reported
     as triggered), replies `❌ Usage: …` with no event and no audit row on
     invalid input. For lights verbs it then runs the guardrail preflight
     (`LightsGateCheck`, wired in `App.xaml.cs` to the lights manager's
     non-consuming `CheckGateAsync` peek — issue #139): a gate-refused
     effect (offline/cooldown/kill/empty allow-list/…) gets the pinned
     `⛔ '<verb>' blocked — <reason>` reply with **no event and no audit
     row**, instead of the false "triggered" claim the old publish-first
     flow produced when the subscriber's gate rejected after publishing.
     The preflight is a peek: the manager re-gates authoritatively at
     execution (covering workflow/deck paths and any state that flips in
     the publish→subscriber gap). `streamdeck` is never gate-checked. On
     valid, ungated input it writes the canonical
     `streamfx:<verb>` ModActions audit row **before** publishing, so no
     fired effect lacks an audit row on either path. The verbs are
     Discord-mod-channel only: typed on Twitch/Kick/YouTube (anchored
     `!`/`.` prefix, token-boundary match) they get a single honest reply
     that they run only in Discord mod channels — no event, no audit row,
     no effect. A bare `flashlights` is valid input: the subscriber applies
     the configured defaults — for a flash, payload colour/times win when
     present; absent/JSON-null/blank colour (and absent times) fall back to
     the snapshot `FlashColor`/`FlashTimes`, and the interval always comes
     from the snapshot. Invalid-JSON payloads are tolerated (warning logged,
     defaults apply); `LightScene` defaults to on when `state` is absent.
   - Settings → Stream FX → Test Flash
   - Workflow blocks `lights_flash` / `lights_power` (any trigger flow,
     including `rewardredeemed` event flows) → Core `ILightsService` →
     `LightsServiceAdapter` → the same `ILightsClient` singleton
4. **Error handling**: provider offline → friendly `⚠️/❌` result string (not
   an exception for transport/bridge failures — caller cancellation
   propagates as `OperationCanceledException` on the webhook path, issue
   #309, while Hue reports a cancelled caller token as a stopped/failure
   string); HTTP timeout is 5s so a dead bridge fails fast; a failed or
   cancelled flash still attempts to restore the pre-flash light state.
   A flash aborted mid-effect by the provider kill switch (issue #139)
   reports `⚠️ Hue flash stopped — provider changed mid-effect; previous
   light state restored.` and issues no further flash toggles (the webhook
   provider is a single POST, so there is no loop to abort there). A kill
   landing during the pre-flash snapshot (issue #309) stops the snapshot
   itself promptly — the in-flight GET is cancelled by the abort poll, no
   further GETs are issued — and reports `⚠️ Hue flash stopped — provider
   changed mid-effect; no lights were toggled.` (nothing had been toggled,
   so there is nothing to restore); a snapshot that misses the 5s overall
   deadline fails the flash with the usual sanitized failure string.
   **Mid-SetPower partial state (issue #191)**: the batch snapshots each
   light's pre-batch power (best-effort) before toggling — since issue
   #216 those reads run with bounded concurrency (4 in flight) under a
   single 5s overall deadline, so a dead bridge costs one deadline, not
   one HttpClient timeout per light; a read that fails or misses the
   deadline records an unknown prior exactly as a failed sequential read
   did. Since issue #403 the toggle PUTs themselves run with the same
   bounded concurrency (4, `MaxConcurrentPriorReads`) under the same
   abort semantics as the flash cycle PUTs (#394): each PUT task
   re-probes the abort check after acquiring its semaphore slot, so if
   the kill lands mid-batch (or a PUT fails mid-batch), lights already
   switched are restored to their pre-batch power, PUTs still queued
   behind the bound are never issued, in-flight PUTs complete and are
   counted, and the result counts honestly — e.g. `⚠️ Hue power switch
   stopped — provider changed mid-effect. 1 of 3 light(s) switched before
   the stop; 1 restored to their previous state; 2 not attempted.` The
   reported failure is the first in target order (sanitized, issues
   #216/#191); a mid-batch abort wins over same-batch PUT failures, and
   a caller-cancellation OCE re-probes the abort reason exactly like the
   flash cycle, while a timeout-shaped OCE with no abort reason falls
   through to that first failure. Restore
   failures and unknown-prior lights (left as switched) are counted in
   the same message; a partial batch never claims "Lights on/off."
   The Hue bridge answers HTTP 200 with an error array
   (`[{"error":{"type":1,"description":"unauthorized user"}}]`) for a wrong app
   key or a rejected state, so `HueLightsClient` parses Hue error arrays on
   every call (state PUT, power PUT, light list, light snapshot) and treats
   them as failures carrying the bridge's description — never as a false
   "Flashed"/"Lights on." A failed restore PUT is counted and reported as
   `restore(s) failed` without blocking the remaining lights' restores.
   **Failure-string sanitization (issues #216/#249)**: raw `ex.Message`
   text is never echoed into a flash/power result (or the `GetLightsAsync`
   exception the Settings page surfaces/logs — that exception also drops
   its inner exception for the same reason), because transport messages
   routinely embed the request URI with the app key in a path segment,
   credentials, local paths and control chars. Transport/parse failures
   collapse to a generic reason ("the Hue bridge could not be reached…";
   a numeric HTTP status is kept when present), mirroring the gate rule
   from issue #191; the bridge's own error-in-200 description is the one
   exception (#73 semantics preserved), surfaced only after scrubbing
   via `ReasonPhraseScrubber.Scrub` plus dropping any remaining
   URL/path-shaped token, with the configured bridge IP/app key stripped
   verbatim as a final belt. The webhook provider and the workflow
   adapter received the same treatment in issue #249 (held follow-up
   from the PR #245 review), through the shared
   `LightsFailureSanitizer`: the webhook mirrors Hue exactly (generic
   "the webhook could not be reached…" for transport failures, numeric
   status only for bare HTTP failures, server-supplied reason phrase
   never read, and a non-2xx body description preserved only scrubbed),
   while `LightsServiceAdapter` scrub-preserves benign words of an
   unexpected throw (keeping a numeric HTTP status when present, with a
   generic fallback when the text scrubs to nothing) so the workflow
   error branch keeps its diagnostic value without leaking secrets.
   **Result-string prefix convention**: success starts `💡` (Hue
   flash/power, webhook flash/power), failure `❌`, warning `⚠️`.
   `DeckActionExecutor.Msg` derives its Ok flag solely from the
   `✅`/`💡` prefix and `LightsServiceAdapter` maps `❌`/`⚠️` to failure,
   so an unprefixed webhook flash success once surfaced as a deck
   failure (#367) — keep every provider success string prefixed.

### Device guardrails (issue #89)

One gate in `LightsManager` — the `ILightsClient` singleton behind the
Discord subscriber and the workflow `ILightsService` adapter (and used by
VyralDeck) — checked per call, in this order: one-effect-at-a-time lock →
provider configured → **offline gate** → per-action cooldown/debounce →
delegate. Blocked calls return a ⚠️ string and never touch the provider;
blocked attempts do not extend the cooldown window (the window starts when
an attempt is admitted). Defaults are the PM-decided #89 values
(2026-12-12).

- **Kill switch = provider opt-in**: provider **None** blocks *every*
  path (chat, workflow, deck — and the test flash) on every call, since
  the snapshot is re-read per call. There is no separate kill-switch
  setting. It gates *lights only*: `StreamDeckAction` effects are
  unchanged. `GetLightsAsync` (read-only discovery for the picker) is
  not gated. The kill also reaches effects **already running** (issue
  #139): the Hue client polls the live provider between toggles (each
  flash cycle, each individual PUT, and in ≤50ms slices of the
  inter-cycle delay), so saving None mid-flash stops further toggles
  promptly, restores the pre-flash state, and reports the stop instead
  of "Flashed". The pre-flash snapshot GETs are polled the same way
  (issue #309 — background poll cancelling the linked snapshot token
  under the 5s snapshot deadline), so a kill landing mid-snapshot also
  stops promptly with no post-kill GETs or toggles. A failed abort check
  fails closed (aborts + restores).
  Since issue #191 the poll itself is a **provider-only probe** (the
  composition root wires `StreamEffectsConfigService.GetProviderAsync`,
  one KV key): the full snapshot is read only when an effect starts,
  never per delay slice. Since issue #368 the snapshot itself is one
  category query mapped in memory (the two secret keys still unwrap
  exactly once each), and the probe is served from a 250ms-TTL
  single-key cache: repeated ≤50ms polls inside the window cost one
  store read, the first poll after expiry re-reads, and a provider
  write through the config service (`SetAsync`/`SaveSnapshotCoreSettingsAsync`
  — the only production writers of `Lights.Provider`) invalidates the
  cache immediately so the kill still bites on the next poll. A
  faulting probe read propagates and is never cached, preserving the
  fail-closed abort above. Since issue #382 a **profile switch**
  invalidates the same cache the same way (`ProfileSwitchedEvent` →
  `InvalidateCaches()`, bumping the cache generation so an in-flight
  pre-switch read cannot re-cache the previous profile's provider):
  within a single profile the TTL contract is unchanged, but the first
  probe after a switch always re-reads the new profile's database.
  Since issue #389 that drop happens synchronously on the switch itself
  (`IProfileSwitchCacheRegistry`, invoked by
  `ProfileService.SwitchProfileAsync` between the `current_profile.txt`
  rewrite and the `ProfileSwitchedEvent` publish) rather than only when
  the queued bus handler eventually runs — under bus saturation the
  handler could lag arbitrarily past the switch (worst case ~500 queued
  events ahead, or a DropOldest eviction of the switch event itself),
  and only the 250ms TTL bounded the stale window; the bus subscription
  remains as belt-and-braces. The same seam is now also registered by
  CurrencyService / WatchtimeService / ChatEventSettingsService (their
  stale-window backstops were 5min settings TTL / 1min stamps / none).
  See `docs/services/profile-switch-cache-registry.md`.
  The same probe gates each SetPower toggle, and a mid-batch kill
  restores the already-switched lights per their pre-batch snapshot
  (see **Error handling**).
- **Offline gate**: chat/workflow/deck effects fire only when at least
  one of Twitch/Kick/YouTube is live per `IStreamLiveRegistry`
  (`LightsConfig.RequireLive`, default true; fail-closed when no registry
  is wired). Discord alone never registers live, so a Discord-only
  "stream" cannot fire lights — by design (nothing fires while offline).
  **Exemption**: the Settings-page manual test flash (the streamer's own
  local UI action, `settingsManualTest: true` — passed only by
  `SettingsViewModel.TestFlashAsync`) skips the offline gate. The
  provider check and the while-running effect lock still apply to it.
- **Cooldown / debounce** (streamer-editable in Settings → Stream FX):
  per-verb flash cooldown **3s** (`Lights.Flash.CooldownSeconds`)
  between admitted gated flashes — the while-running effect lock is
  unchanged — and SetPower debounce **1000ms** (`Lights.Power.DebounceMs`)
  between admitted gated power changes (toggle strobes are dropped).
  Separate timestamps per action; a rapid repeat is dropped with a ⚠️
  message, never queued. The Settings test flash skips cooldown admission
  and does not consume the chat cooldown.
- **One effect at a time** (issue #348): flash and SetPower share one
  non-queuing lock in `LightsManager`, because both mutate light state — a
  flash snapshots the originals and restores them when its loop ends, so a
  power change landing mid-flash would report "Lights off." and then be
  silently reverted by that restore (and two overlapping power changes
  could interleave their snapshot/PUT phases, each restoring against the
  other's half-applied batch). A flash or power call that arrives while
  any effect is in flight is refused with the ⚠️ "already running"
  message — never queued, and it consumes no cooldown/debounce window.
  This applies to every caller, including the Settings test flash.
  `CheckGateAsync` peeks mirror the refusal for both verbs while an
  effect is in flight, so the Discord preflight never publishes/audits a
  "triggered" effect that execution is about to refuse. Read-only
  discovery (`GetLightsAsync`) takes no lock.
- **Allow-list**: Hue chat/workflow/deck triggers require an explicit
  **non-empty** `LightIds` selection; empty fails closed with an explicit
  ⚠️ "No lights selected…" — it never means every light on the bridge.
  The Settings manual test may use the configured list as today (empty
  there falls back to every reachable light, reachable only via that
  local test button). The webhook provider has no light ids; its
  configured URL is its allow-list entry.
- **Cost: none by default (by design).** No currency is charged for a
  light effect: for chat, the mod-tier gating below *is* the cost;
  workflow authors who want a charge use the existing currency nodes
  explicitly. No per-viewer cooldown either (the cooldowns above are
  per-action) — see **Not implemented**.

### Discord gating (tiers and channels)

Both Discord entry points build the same `StreamEffectEvent` via the shared
`StreamEffectPayloads.DispatchAsync` helper (which builds the payload with
`StreamEffectPayloads.Build`, validates the arguments, runs the lights
guardrail preflight, audits, then publishes) and gate on the caller's effective tier,
resolved by `IModTierResolver.ResolveTierAsync` (explicit assignment and/or
Discord-role→tier mapping) against the `ModTiers` ladder
(TrialMod rank 0 < Mod rank 1 < SeniorMod rank 2 < Admin rank 3, cumulative —
TrialMod may run none of these four verbs):

| Verb | Minimum tier |
|---|---|
| `flashlights` | Mod |
| `lightson` | SeniorMod |
| `lightsoff` | SeniorMod |
| `streamdeck` | Admin |

- **Direct commands** (`!flashlights` / `!lightson` / `!lightsoff` /
  `!streamdeck`, optional `!`/`.` prefix) via `StreamEffectCommandRouter`:
  a caller below the minimum gets
  `⛔ {username}, '{verb}' requires {MinimumTier} tier or higher.` (for
  example `requires Mod tier or higher`) — no event is published and nothing
  is audited. An allowed run with invalid arguments (bare `streamdeck`, or a
  `flashlights` colour that is not `#RRGGBB`) instead gets a `❌ Usage: …`
  reply — still no event and no audit row. A valid run audits first
  (`streamfx:<verb>` in ModActions, channel id as the target), then
  publishes the event.
- **`!mod <verb>`** via `ModCommandEngine`: no resolved tier →
  `❌ You are not a moderator.`; below the minimum →
  `❌ '{verb}' requires {MinimumTier} or higher.` (note: no word "tier").
  Valid runs go through the same shared helper as the direct commands, so
  they are audited with the canonical `streamfx:<verb>` action (channel id
  as the target) **before** publishing — not the bare verb — and invalid
  arguments get a `❌ Usage: !mod …` reply with no event and no audit row.

- **Guardrail-blocked lights verbs** (issue #139, both entry points): after
  the tier check and argument validation, `DispatchAsync` runs the lights
  preflight wired from `LightsManager.CheckGateAsync` (a peek — it consumes
  no cooldown/debounce window). A refused effect replies with the pinned
  `⛔ '<verb>' blocked — <reason>` format (`StreamEffectPayloads.BuildBlockedReply`),
  where `<reason>` is the gate's own message, per block cause: provider
  not configured (kill switch None/unrecognised), offline, flash cooldown
  (`wait Ns`), power debounced, effect already running, `No lights
  selected…` (empty Hue allow-list), `Hue light id invalid…` (dot-segment
  Hue id, issue #260), Hue/webhook not configured, or
  `Lights gate check failed.` when the check itself faults (fail-closed;
  since issue #191 the raw exception text is never echoed into chat — it
  may embed credential/path/URL material, including a Hue app key in a
  URL path segment — so only this generic reason reaches Discord).
  Blocked runs publish **no event and write no audit row** — never an
  audit-as-executed. `streamdeck` is exempt (the gate covers lights only).
  Execution still re-gates in `LightsManager`, so workflow/deck triggers
  and any state flip in the publish→subscriber gap stay protected.

Channel restrictions are enforced at the entry points, not in the router
itself (`StreamEffectCommandRouter.TryHandleAsync` checks no channel):

- **Direct commands** (`ChatViewModel.TryHandleStreamEffectCommandAsync`):
  guild-only — a DM (empty `GuildId`) is silently ignored, firing nothing
  and sending no denial reply. The channel must also pass
  `IsStreamEffectChannelAsync`: an empty channel never passes, a missing
  origin bot id never passes (fail closed — there is no bot whose channel
  this could be, and resolution never falls back to another bot's channel);
  a missing connected-channel service never allows by itself. Otherwise it
  passes when the strict
  `IConnectedChannelService.AcceptsStreamEffectCommandsAsync` accepts it
  (the channel must be configured for the origin bot, monitored, and tagged
  Moderation or Admin — NO legacy allow-all: with nothing configured
  streamfx is denied everywhere, unlike the general `AcceptsCommandsAsync`
  legacy rule), or it is the origin bot's configured mod channel
  (`Mod.ChannelId` config, falling back to that bot's
  `DiscordBots.ModChannelId` row via
  `ModCommandEngine.ResolveModChannelIdAsync(data, botId)` — resolved
  per origin bot, so a non-primary bot's mod channel matches its own
  messages). Anything else silently falls through to other handlers.
- **`!mod <verb>`** (`ModCommandEngine.HandleMessageAsync`): inert when no
  mod channel is configured, and only the ORIGIN bot's configured mod
  channel itself (same `Mod.ChannelId` → that bot's `ModChannelId` row
  resolution, resolved per origin bot since #126) carries `!mod` commands —
  another bot's mod channel does not authorize this bot's commands, and a
  missing origin bot id resolves no channel (inert); any other channel is
  silently dropped. (The App wiring pre-filters via
  `ModChannelFilter.DecideAsync` to the origin bot's mod channel or an
  `AcceptsCommandsAsync` channel and threads its single per-message
  mod-channel resolution onto the forwarded message (issues #117/#126);
  the engine re-checks the exact mod channel against that threaded value
  without resolving again, so `!mod` stream verbs effectively run in the
  mod channel only. During a resolution/`AcceptsCommandsAsync` outage the
  filter fails closed (issue #144): ordinary chatter is dropped at the
  filter and `!mod`/streamfx attempts are forwarded fault-flagged so the
  engine executes nothing and answers `!mod` attempts with the generic
  failure reply. Plain verbs (`!flashlights` …) get no engine fault reply
  (issue #168) — the router entry point above owns their reply surface, so
  a partial-outage router success can never be paired with an engine
  fault reply for the same message.)

## Not implemented (honest gaps)
- **No per-viewer cost / per-viewer cooldown (by design)**: light effects
  charge no currency — tier gating is the chat cost, and workflow authors
  charge explicitly with currency nodes. Cooldowns are per-action
  (global), not per-viewer; the `ILightsClient` seam carries no
  viewer/platform identity.
- **No stream-event hooks**: follow/sub/raid events do NOT trigger light FX
  directly. There is no event→light mapping config and no pipeline from the
  alert/event system into `ILightsClient`; stream events reach lights only
  when the streamer wires a workflow block into an event-triggered flow
  (e.g. `rewardredeemed` → `lights_flash`).
- **No scenes/groups**: individual light ids only (CSV), no Hue groups/scenes,
  no brightness/saturation control.
- **Discovery is cloud-only** (`discovery.meethue.com`); no local SSDP fallback.

## Security
- The Hue app key and webhook bearer token are stored per-profile in the
  config KV (SQLite) **DPAPI-wrapped** via `SecretProtector` (the `v1:`
  CurrentUser-scope envelope used for platform/bot secrets). The wrap lives at
  the `StreamEffectsConfigService` read/write seam: reads unwrap, writes wrap,
  so every caller (Settings VM, `LightsManager`, `StreamActionsService`) only
  ever sees plaintext in memory.
- **Lazy re-encrypt:** rows saved by older builds (plaintext, no `v1:` prefix)
  still read unchanged and are re-encrypted the next time their key is saved —
  no schema change, no destructive migration. An unusable blob (different
  Windows user, corrupted row) is passed through as-is, never destroyed.
- Neither value is ever logged (verified: `Lights/**` has no log statements;
  the config facade has no logger; Settings logs only bridge IP and counts).
- Both secrets are masked in Settings → Stream FX via PasswordBoxes
  (code-behind feeds `SettingsViewModel.HueAppKey` / `WebhookToken`, same
  pattern as the PIN boxes and Discord bot tokens).
- **URL validation + segment escaping (issue #108):** `WebhookLightsClient`
  validates the configured URL (`Uri.TryCreate` absolute, http/https scheme,
  non-empty host; surrounding whitespace trimmed) before creating the
  request or attaching the Bearer token — an invalid URL returns
  `WebhookLightsClient.InvalidUrlMessage` and sends nothing.
  `HueLightsClient` requires the bridge address to be a bare host/IP
  (trimmed; scheme, `/ ? # @ : \ % [ ]`, whitespace/control rejected — the
  value must round-trip as the URI host) and `Uri.EscapeDataString`-escapes
  the appKey and light-id segments at every site (light list, state GET,
  state PUT). Light ids are remote-controlled strings (bridge JSON entry
  names via `ResolveTargetsAsync`), so an id containing `/`, `?`, `#` or
  spaces can no longer steer a credentialed request off-path.
  **Dot-segment ids are refused, not escaped-through (issue #260):** dots are
  unreserved, so escaping leaves `.`/`..` untouched and the bridge path would
  normalize them away (`/lights/../state` → `/state`). `HueLightsClient`
  therefore rejects any target id that — raw or after repeated
  percent-decoding (`%2e%2e`, `.%2e`, double-encoded `%252e%252e`) — contains
  an all-dots path segment when split on `/` or `\` (`.`, `..`, `...`,
  `....//`, `a/../b`, …) with `InvalidLightIdMessage`, before any per-light
  HTTP call (whole batch: a mixed valid/dot selection flashes nothing;
  bridge-JSON dot ids discovered by the Settings-manual-test fallback are
  refused the same way, and `GetStateAsync`/`PutStateAsync` re-check as
  defense in depth). Dotted normal ids are unaffected — segments that merely
  contain dots (`my.light.1`, `.hidden`) still escape and work.
  `LightsManager.CheckGateAsync` mirrors both refusals in its preflight so
  the Discord blocked-reply path names the real reason.

## Tests
`tests/VyralBot.UI.Tests/LightsClientTests.cs` — Hue parse/flash/restore
request shapes, color conversion, unconfigured + invalid-color messages,
webhook payload + Bearer header + `💡` success prefix / `❌` HTTP-failure
prefix, `DeckActionExecutor` LightsFlash success/failure mapping (#367),
manager "None" routing, and Hue
error-in-200 fault injection (PUT/power/list/snapshot error arrays report
failure instead of false success; a failed mid-flash PUT still restores each
light once; a failed restore is reported and does not block the rest).
`tests/VyralBot.UI.Tests/LightsUrlValidationIssue108Tests.cs` — issue #108:
webhook invalid-URL fail-fast (relative/non-http(s)/host-less sends nothing,
no Bearer; valid https still sends), Hue bare-host bridgeIp validation
(scheme/path/query/fragment/@/port rejected on flash/power/list; trimmed IP
still works), appKey/light-id `Uri.EscapeDataString` escaping (configured
ids and bridge-JSON-returned ids, incl. spaces) at the list/snapshot/PUT
sites, and the `LightsManager.CheckGateAsync` preflight mirroring both
invalid-config refusals. (Its SetPower escaping case now uses a
non-dot-segment traversal-char id; dot-segment ids are refused per #260.)
`tests/VyralBot.UI.Tests/LightsDotSegmentIssue260Tests.cs` — issue #260:
dot-segment light ids (`.`, `..`, `...`, `%2e%2e`/mixed-case/double-encoded
forms, `....//`, `./`, `../`, `..\`, `a/../b`) are refused on flash and
power (and through `LightsManager` execution) before any HTTP call,
including a mixed valid+dot batch and a bridge-JSON `..` id from the
Settings-manual-test fallback; the `CheckGateAsync` preflight mirrors the
refusal; normal/dotted ids (`1`, `my.light.1`, `1.2`, `.hidden`) still work,
and `IsDotSegmentLightId` classification is pinned directly.
`tests/VyralBot.UI.Tests/WorkflowLightsNodesTests.cs` — `lights_flash` /
`lights_power` catalog/registry, substitution, defaults/clamping, power
parsing, missing-service and failure routing, and the
`LightsServiceAdapter` message-prefix mapping.
`tests/VyralBot.UI.Tests/StreamEffectValidationTests.cs` — both Discord
entry points (`StreamEffectCommandRouter`, `ModCommandEngine`): invalid
arguments (bare `streamdeck`, malformed `flashlights` colour) get a ❌
usage reply with zero events/audits, audit failure publishes nothing, and
valid input produces identical event/reply/audit on both paths (all four
verbs). Issue #114 pins added there: an insufficient tier combined with
invalid arguments gets the tier denial, never the usage reply, on both
entry points (tier checks run before the shared validation).
`tests/VyralBot.UI.Tests/LightsDeviceGuardrailTests.cs` — the issue #89
guardrail contract (PM defaults): Hue empty-selection refusal on gated
paths (flash + power, no PUTs, incl. through the manager while live),
Settings-test exemption (offline flash fires, empty selection uses the
configured list as today, Provider=None still blocks), Provider=None
blocking at the manager, the workflow adapter and the Discord subscriber,
offline blocks, SetPower debounce, flash cooldown (incl. the
streamer-editable 0 = off), the same debounce through the workflow
`LightsServiceAdapter`, the subscriber over the real manager (None →
nothing, offline → nothing, live + configured → fires), and the snapshot
config defaults (3s / 1000ms, parsed values, garbage fallback).
`tests/VyralBot.UI.Tests/StreamEffectSubscriberTests.cs` — the
payload-to-call contract: snapshot colour/times/interval fallbacks for
`LightFlash` (incl. the router's `color:null` payload and invalid JSON),
payload override, `LightScene` default-on and case-insensitive off,
`StreamDeckAction` blank-action skip / trimmed trigger, unknown effects.
`tests/VyralBot.UI.Tests/StreamEffectFollowUp139Tests.cs` — the issue #139
follow-ups: mid-flash kill (gated fake Hue handler — flipping Provider to
None mid-PUT and mid-delay aborts with exactly the in-flight toggle plus a
pre-flash restore, promptly inside a long delay; client-level
`shouldAbort` probe likewise), Discord reply honesty over the real
router/engine → subscriber → manager stack (pinned ⛔ blocked reply per
reason — not configured/offline/cooldown/debounced/no-lights-selected —
with zero events, zero audit rows and zero provider requests; live +
configured positive control still triggers and audits; `streamdeck`
never gate-blocked; a throwing gate fails closed), and the
`CheckGateAsync` peek consuming no cooldown window.
`tests/VyralBot.UI.Tests/StreamEffectFollowUp191Tests.cs` — the issue #191
follow-ups from the PR #183 review: the delay hot path polls the
provider-only probe and performs zero full-snapshot reads while still
aborting promptly on the kill; a provider flip gated mid-SetPower batch
(since issue #403: flipped while the first bounded wave of 4 switch PUTs
is in flight) restores the switched lights to their pre-batch power,
never attempts the lights still queued, and reports
switched/restored/not-attempted counts;
and a gate check throwing an exception laden with credential/path/URL
material produces only the generic `Lights gate check failed.` blocked
reason in chat (no secrets, paths or URLs), with nothing published or
audited.
`tests/VyralBot.UI.Tests/StreamEffectFollowUp216Tests.cs` — the issue
#216 follow-ups from the PR #207 review: flash/power/GetLights failures
from a fake throwing a credential-bearing transport exception reply with
only the generic reason (no app key, credentials, paths, URLs or control
chars; `GetLightsAsync` also drops the inner exception), while a Hue
error-in-200 description is preserved scrubbed ("unauthorized user"
survives; its embedded URL/path/credential fragments do not); and the
mid-SetPower priors snapshot against a gated fake (first wave of GETs
held in flight × 8 lights; issue #417 sentinel — 4 in flight before any
completes, no wall-clock/elapsed assertion) proves parallel-but-bounded
reads, with a mid-batch failure after slow priors
restoring the correct per-light prior and reporting honest counts (since
issue #403 the concurrently issued third light switches too and is
restored — the counts report the lights actually switched).
`tests/VyralBot.UI.Tests/LightsLifecycleIssue309Tests.cs` — issue #309:
a cancelled webhook flash/power (mid-request, mid-error-body-read, and
through `LightsServiceAdapter`) surfaces `OperationCanceledException`
instead of a failure string, while a timeout-shaped OCE with the caller
token not cancelled still returns the generic failure string; and a Hue
provider flip gated mid-snapshot aborts the flash promptly with no
further GETs or PUTs, while slow snapshot GETs that miss the 5s deadline
fail the flash without toggles.
`tests/VyralBot.UI.Tests/HueIssue351BoundedReadAndParallelSnapshotTests.cs` —
issue #351: the pre-flash originals snapshot against a gated fake (8 lights;
issue #417 sentinel — the first bounded wave of GETs held in flight, exactly
4 issued/in-flight before any completes) proves parallel-but-bounded
snapshot reads with no wall-clock assertion, target order preserved in the
restores despite out-of-order completion; distinct snapshot GET failures
report the first in target order and fail the flash with no PUTs; a provider
flip gated mid-snapshot aborts promptly with the in-flight reads cancelled
and no toggles; and the bounded response reads (1 MiB cap) are pinned at all
three sites — lights list, flash snapshot state, and PUT result — oversized
bodies fail sanitized with the tail never surfaced and at most the cap plus
one read chunk pulled from the wire.
`tests/VyralBot.UI.Tests/HueIssue394ParallelFlashPutTests.cs` — issue #394:
per-cycle flash PUTs and finally-restores against a gated fake (8 lights
x 2 cycles; issue #417 sentinel — each phase's bounded wave held in
flight, exactly 4 issued/in-flight before any completes) prove
parallel-but-bounded writes per phase with no wall-clock assertion;
distinct first/second target PUT failures with inverted completion
order report the first in target order, attempt the whole cycle, stop
further cycles, and restore every light once; parallel restores with
two rejected lights report the exact `(2 restore(s) failed)` count
with every restore attempted; and a kill flipped while the first
bounded wave of 8 is gated in flight stops queued PUTs from ever
issuing (exactly the in-flight wave sent), reports the stop, and still
restores every target.
`tests/VyralBot.UI.Tests/HueIssue403ParallelSetPowerTests.cs` — issue
#403 (follow-up from the PR #400 review): SetPower batch PUTs against a
gated fake (8 lights; issue #417 sentinel — bounded wave held in flight,
exactly 4 issued/in-flight before any completes, plus a regression with
PUT entries staggered 400ms apart) prove parallel-but-bounded writes
with no wall-clock assertion and a plain `Lights on.`; mixed success/failure (lights 2 and 4 rejected,
inverted completion order) reports the first failure in target order
sanitized with the exact #191 counts (3 switched / 3 restored /
2 not attempted) and restores exactly the switched lights; a kill
flipped while the first bounded wave of 8 is gated in flight stops
queued PUTs from ever issuing (exactly the in-flight wave sent, then
restored, 4 of 8 / 4 restored / 4 not attempted); caller cancellation
mid-batch reports the stopped string with 0 switched / 8 not attempted
and no restores; and an all-fail batch reports the first failure in
target order with no partial suffix and no restores.
`tests/VyralBot.UI.Tests/Issue424Round20PerformanceResidualsTests.cs` —
issue #424 (round-20 residuals): the SetPower restore phase against a
fake delaying each restore PUT 300ms proves bounded-parallel restores
(max >1 and <=4 in flight) preserving the exact #191 counts including
an unknown prior left as switched; a bridge answering headers at 4s
then trickling its body forever fails at the one shared 5s deadline
(~5s total, not ~9s stacked); plus the WebServer reap sharing the
stop deadline / reaping only the requested port at start, DeckServer
StopAsync's shared total budget, and Currency's single-flight cold
loads. `tests/VyralBot.UI.Tests/Issue440FollowUp437Tests.cs` — issue
#440 (follow-ups from the PR #437 review): the webhook analog of the
#424 Hue test (headers at 4s + trickling error body completes at the
one shared 5s deadline on both verbs, ~5s not ~9s stacked), a phone
socket whose close ignores its token entirely still releases a
DeckServer stop within the shared budget via abort/dispose, and an
ephemeral (port-0) WebServer start is not taxed by a hung pending
disposal on another port (which stays tracked per port). (Also see
`VyralBot/docs/services/embedded-web-server.md`,
`VyralBot/docs/features/vyraldeck.md`, and
`VyralBot/docs/services/profile-switch-cache-registry.md` for those
three.)
`tests/VyralBot.UI.Tests/StreamEffectFollowUp249Tests.cs` — the issue
#249 follow-up from the PR #245 review: webhook flash/power failures from
a fake throwing a credential-bearing transport exception (and from a
bare HTTP-status exception) reply with only the generic reason plus the
numeric status; non-2xx bodies (JSON and plain text, benign and hostile)
surface their description scrubbed with the status kept, and a hostile
server reason phrase never leaks; `LightsServiceAdapter` failures from a
throwing client fake are scrubbed with benign words preserved (exact
"no route to bridge" pin), numeric status kept, and a generic fallback
when the throw scrubs to nothing; plus a statement-level audit pinning
every exception-message echo under `Integrations/Lights/` to a scrubbed
statement.
`tests/VyralBot.UI.Tests/LightsPowerFlashConcurrencyIssue348Tests.cs` —
issue #348: SetPower during a flash, flash during SetPower, and SetPower
during SetPower are each refused with
`LightsManager.AlreadyRunningMessage` (the shared `_effectLock` — dropped,
not queued, no bridge PUT from the refused call, the running effect
completes and restores normally), and `CheckGateAsync` peeks report the
same refusal for both verbs while an effect is in flight.
`tests/VyralBot.UI.Tests/StreamEffectsConfigReadPath368Tests.cs` — issue #368:
the snapshot issues exactly one category query and zero single-key reads
(with every field mapped identically, secrets unwrapped once, missing
keys keeping today's defaults); 20 back-to-back provider polls cost one
store read; the first poll after TTL expiry re-reads (fake clock); a
`SetAsync` provider change is seen on the next poll; an in-flight probe
read racing a kill write never caches its pre-write value; and a
faulting probe read propagates uncached.
`tests/VyralBot.UI.Tests/StreamEffectsProfileSwitch382Tests.cs` — issue #382:
a profile switch (store mutated to profile B + `ProfileSwitchedEvent`
on the shared bus, fake clock frozen inside the TTL window) makes the
next provider probe and snapshot read profile B, never the cached
profile-A provider; an in-flight probe read racing the switch never
re-caches the previous profile's value; `InvalidateCaches()` forces a
re-read; and within a single profile repeated polls still cost one
store read (the #368 TTL contract preserved).
`tests/VyralBot.UI.Tests/StreamEffectsProfileSwitchSaturation389Tests.cs` — issue #389:
against the PRODUCTION EventBus saturated deterministically (4 gated
filler handlers holding every semaphore slot, frozen clock) and driven
through the real `ProfileService.SwitchProfileAsync`, the first provider
probe after the switch already re-reads profile B (pre-fix it served
profile A's cached provider until the queued handler ran or the TTL
expired); registry pins (throwing-callback isolation, duplicate
registration invoked once, null guard) and
CurrencyService/WatchtimeService synchronous-clear pins on the shared
seam.
