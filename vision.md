# Vision

Vyral (VyralBot) is the free Windows app that runs a whole stream from one
window: a multi-platform chat bot, currency and moderation, alerts, overlays
and sounds, an embedded OBS, FFmpeg restreaming to several destinations, a
visual workflow editor with a community marketplace, and the VyralDeck phone
companion — all in a single local process, no subscription. The desktop app
is C# / .NET 10 / WPF (`VyralBot/src/`, an 8-project solution with an embedded
Kestrel server and per-profile SQLite); VyralDeck is a Flutter companion that
talks to the desktop over the LAN only. The ambition is plain: make vyral
better than any other streamer app in the world — more features, better
systems, and above all the ability for viewers to control anything connected
through chat: a redemption that flashes the room lights, turns them off, or
puts an overlay on screen. Chat redeems, overlays and physical-device control
are first-class here, not bolt-on extras. The factory scores every piece of
work against this file.

## Goals

- Be the single app a streamer opens to run the whole stream, with none of
  the stitching together of separate bots, overlay hosts, deck apps and
  restream relays that other setups need.
- Make chat the control surface for the physical room: any connected device
  the streamer has chosen can be driven by commands and redemptions — lights
  flashing to a color, lights off, an overlay appearing — under the
  guardrails below, never by default.
- Keep overlays and chat redeems first-class as the stream grows: alert
  overlays, sounds, text-to-speech and viewer-driven screen effects are core
  surfaces, not a marketplace afterthought.
- Stay local-first and free: data lives on the streamer's PC in per-profile
  storage, secrets are encrypted at rest, and the LAN companion is paired by
  PIN. No account, no cloud dependency, no subscription for core features.
- Keep the standing stack decision: the desktop stays C#/WPF with its native
  Windows integration (embedded libobs, Win32 capture, WebView2 OAuth). No
  Flutter/Electron rewrite of the desktop; Flutter is the mobile companion.
- Describe the app honestly at every step (see current state below): never
  present a "Coming Soon" platform or a narrow device integration as if it
  were finished breadth.

### Where vyral stands today

Live and usable now: Twitch, Kick, YouTube and Discord chat, events and
moderation; currency/points with per-platform ledgers; quotes; song requests;
giveaways and polls (including a poll overlay); text-to-speech; alerts,
sounds and OBS browser-source widgets; a visual workflow editor (40 blocks)
with starter templates and a sharecode marketplace; embedded OBS with
obs-websocket remote control; FFmpeg multi-destination restreaming; a Bearer-
protected Control API on the embedded server; and VyralDeck over the LAN
(PIN pairing, per-device tokens). TikTok is shown in the app as Coming Soon
and is not yet usable — chat and events there do not work today. Lights exist
but are deliberately narrow: Philips Hue over the local bridge plus a generic
webhook client (for example a Home Assistant bridge), and the whole surface
is flash (a color, repeated) and power on/off. That is the starting point for
chat-controlled devices, not the destination.

### Competition review

What each does well, stated plainly, and what vyral will do better. Prices
are as published at the time of writing and will drift.

- **Streamer.bot** — a free, local Windows app with one of the deepest
  automation catalogues available: hundreds of triggers and sub-actions
  across Twitch, YouTube and Kick, OBS/Meld/Streamlabs control, Elgato
  hardware, webhooks, custom C# execution, and web Decks that viewers or mods
  can be handed. It is the benchmark for sheer local automation power.
  Vyral's edge: everything in one process and one wallet — embedded OBS,
  restreaming, currency, moderation, marketplace workflows and a phone deck
  ship together instead of being assembled from separate tools, and
  chat-to-physical-device effects are built-in flows with an allow-list,
  costs, cooldowns and a kill switch, rather than a sub-action a streamer
  wires up alone.
- **Meld (Meld Studio)** — a polished free broadcaster for Windows and macOS
  with built-in multi-destination streaming (including TikTok), multi-chat,
  multitrack 4K recording, and Meld Spark, an AI overlay builder sold as a
  subscription (Spark Pro from $20/month; Spark Max $50/month billed
  annually on the published pricing page). Its strength is broadcast polish
  and fast overlay creation. Vyral's edge: automation-first depth on
  Windows — chat events, currency, moderation, workflows and device control
  in the same app, with no subscription behind the core and no AI tier
  gating overlays.
- **SAMMI** — a free visual-programming toolkit (some community extensions
  carry a one-time charge) where buttons and decks can run complex no-code
  logic, games and viewer interactions; it covers Twitch and YouTube Live
  with OBS and Meld control, a Twitch Extension so viewers can trigger
  buttons from the channel page, voice control, a web Panel deck, and
  community extensions including Philips Hue and Elgato light control. Its
  strength is how far a non-coder can push interactive scenes. Vyral's edge:
  breadth out of the box — Kick and Discord live chat/moderation today,
  built-in currency, restreaming, embedded OBS and a marketplace, with
  redeem-to-device flows guarded by design rather than assembled per setup.
- **Stream Deck (Elgato)** — premium physical macro pads (the 15-key deck is
  roughly $120–150) with dials, excellent software polish and a large plugin
  marketplace, including paid Hue and smart-home plugins; the mobile app
  gives a few free keys and charges for more. Its strength is tactile
  hardware in hand. Vyral's edge: the deck surface is included free —
  VyralDeck on a phone the streamer already owns, plus the same actions
  reachable from chat and redemptions, so no dedicated pad is required to
  control lights, scenes or overlays.
- **Touch Portal** — turns phones and tablets into macro decks with OBS,
  Twitch and Streamlabs integrations and a plugin community that reaches
  smart-home gear; the free tier is only a handful of buttons across two
  pages, and the Pro upgrade is a $13.99 one-time payment (about $28 all-in
  with the small extra upgrades at the time of writing). Its strength is a
  cheap way to revive old devices as control surfaces. Vyral's edge: the
  deck is wired straight into the bot, currency, workflows and PIN-paired
  LAN server, and viewers can drive the same actions through chat — not only
  the person holding the tablet.
- **Macro Deck** — a free, open-source host for Windows, macOS and Linux
  with real flow logic (conditions, loops, variables, scheduled events), a
  reviewed and signed community plugin store, and built-in integrations
  spanning OBS, Home Assistant, Spotify, Twitch, Discord and Streamer.bot;
  the native companion apps unlock with a one-time purchase after a trial.
  Its strength is openness, plugin hygiene and usefulness well beyond
  streaming. Vyral's edge: streaming-native by default — chat events,
  channel points, moderation, overlays, currency, giveaways and restreaming
  are built in, and physical-device control is aimed at viewers through
  priced, cooldown-limited redeems with a streamer kill switch, not only at
  the streamer's own macros.
- **Mix It Up** — a free, local, community-driven bot with commands,
  overlays, games, counters and channel-point redemption handling, now
  covering Twitch, YouTube and Kick (and Velora per its site). Its strength
  is approachable Twitch-first onboarding: easy basics, deep customisation
  when wanted. Vyral's edge: Discord live chat and moderation today, plus
  embedded OBS, restreaming, the workflow marketplace and VyralDeck in the
  same free app, under one profile and wallet system across platforms.
- **Lorr** — the brief names Lorr; no distinct, currently documented product
  under that exact name surfaced in current public sources. The verifiable
  lineage streamers usually mean by that name is LioranBoard, the tool
  renamed SAMMI (covered above): beloved for moving objects around in OBS
  and for chat-triggered custom scenes, now carried forward as SAMMI. Against
  that lineage vyral's edge is the same as against SAMMI — broader live
  platforms, built-in economics and moderation, restreaming and embedded
  broadcasting, and guarded chat control of physical devices as a core flow.
  (Flagged for the owner to confirm what "Lorr" should refer to.)
- **Native platform points** — Twitch Channel Points, YouTube memberships
  and Super Chat/Super Stickers, and Kick's channel-points/rewards features.
  They are free, need no install, and viewers already understand them; on
  Twitch, monetized streamers get up to 50 custom rewards with per-stream,
  per-user and cooldown limits. Their limits are structural: each wallet is
  locked to one platform, balances and rules do not carry across platforms,
  and a native redemption by itself cannot flash a light or put anything on
  screen — fulfillment still needs a person or a desktop app. Vyral's edge:
  one currency and redemption logic across every connected platform, where a
  single redeem can fire an overlay, a workflow and an allowed device effect
  together, and where platforms without native custom rewards still get the
  same viewer-economy tools.

## Target users

- Streamers on Windows who simulcast or rotate across Twitch, Kick, YouTube
  and Discord and want one control room instead of five tabs and three bots.
- Their viewers and moderators, who spend points and trigger redeems to
  affect the stream — on-screen overlays, sounds, scenes and, only where the
  streamer has allowed it, physical devices in the room.
- Creators who already own a phone or tablet for VyralDeck and smart lights
  (Hue bridge, Home Assistant, or any webhook endpoint) and want chat to be
  able to reach them safely.

## Principles

- Small, well-verified changes: evidence recorded, never asserted. Surgical
  edits in fragile areas; the huge chat view model is never rewritten
  wholesale.
- Local-first and private by default: profiles, databases and logs stay on
  the streamer's machine; secrets live per-profile or DPAPI-encrypted and
  are never logged; LAN services are off or PIN-paired unless the streamer
  turns them on.
- Performance and zero-orphans are standing rules (`VyralBot/CONTEXT_MASTER.md`):
  no direct `Process.Start` (everything goes through ProcessManager and is
  killed on shutdown), no `.Result`/`.Wait()`, bounded channels with
  DropOldest, at most 4 concurrent EventBus handlers, info-level logging,
  HttpClient over WebView2 where an API call will do.
- Docs-sync: every new ViewModel, Service or View gets a matching doc under
  `VyralBot/docs/{ui,services,features}/`, and edits update the docs that
  reference them.
- Honest status everywhere: Coming Soon stays Coming Soon until it works;
  device support is described as it ships (today: Hue and generic webhook,
  flash and power), never as general smart-home coverage.
- Overlays and chat redeems are first-class surfaces alongside chat,
  workflows and the deck — a feature that cannot be triggered from chat does
  not count as done for viewer-facing effects.

### Chat control of physical devices (guardrails)

- Nothing is chat-controllable by default. The streamer maintains an
  explicit allow-list of devices and actions; only allow-listed pairs can
  ever be triggered from chat, commands or redemptions.
- Every physical effect carries a per-viewer cost in currency/points and a
  cooldown (per action and, where needed, per viewer), charged only on a
  successful firing.
- A streamer kill switch stops all device effects instantly — from the app,
  the deck and chat — and overrides any queued or running effect.
- Nothing fires from chat while the stream is offline on every connected
  platform; device effects are a live-stream feature, full stop.
- Effects fail safe: a dead bridge or webhook times out fast, restores prior
  light state where the device supports it, and reports failure in chat
  instead of hanging a trigger.
- The factory itself never posts, publishes or commits binaries outward;
  device safety settings are human-owned (see Protected areas).

## Out of scope

- Rewriting the desktop in Flutter or Electron, or moving any core feature
  to a cloud service. The Windows WPF app and its local processes are the
  product.
- Claiming TikTok (or any future platform) as live before its chat and
  events genuinely work, and adding platforms whose surface is a settings
  page with nothing behind it.
- Chat-controllable devices or actions outside the streamer's allow-list,
  effects that fire while offline, and any physical control without cost,
  cooldown and kill-switch coverage.
- A subscription or paid tier for core vyral features; buying hardware,
  services or credits without a human decision.
- macOS/Linux desktop builds. Phones are covered by VyralDeck; the desktop
  is a Windows app.
- Outward publishing by the factory: no posts, releases, messages or binary
  uploads. Factory output is code and docs, merged only under the quality
  bar below.

## Quality bar

Merge rule, stated plainly: the factory may merge on its own review only a
change that passes every check below; protected-area changes (next section)
never merge automatically. Everything that fails a check, is ambiguous, or
touches a protected area goes to the inbox for a human.

- `dotnet build` succeeds and `dotnet test` passes (from `VyralBot/src/`);
  if mobile code is touched, `flutter analyze` is clean and `flutter test`
  passes from `VyralBot/mobile/vyral_deck/`.
- Docs-sync holds: each new ViewModel/Service/View ships with its matching
  doc in `VyralBot/docs/{ui,services,features}/`, and touched features have
  their docs updated in the same change.
- The performance and zero-orphan rules in `VyralBot/CONTEXT_MASTER.md`
  hold (ProcessManager for every process, no blocking waits, bounded
  channels, EventBus concurrency limit, info-level logging).
- Secrets rules hold: nothing secret is logged, hardcoded or committed;
  per-profile credential storage and DPAPI handling are unchanged unless a
  human has approved the protected-area change.
- Chat-device guardrails hold for any physical-effect work: allow-list,
  per-viewer cost and cooldown, kill switch, offline suppression, fail-fast
  timeouts.
- Nothing is published or posted outward by the factory at any point.

## Protected areas

Paths (globs in backticks) and topics that always need a human. The factory
never merges changes that touch them; they go to the inbox.

- `.github/workflows/**`
- `LICENSE`
- `**/auth/**`
- `**/secrets/**`
- `.env*`
- `**/*credentials*.json`
- `**/token*.json`
- `publish-exe.ps1`
- `releases/**`
- `%LOCALAPPDATA%\VyralBot` and `Desktop\Vyral\profiles` profile/user-data paths (topics; never factory-edited)
- OAuth and platform connection flows
- DPAPI and secret-storage handling
- Control API authentication and VyralDeck LAN pairing/authentication
- Lights and physical-device control safety settings (allow-list defaults, costs, cooldowns, kill switch)
- Release binaries and publishing
- Spending money, paid services, or creating accounts/credentials
