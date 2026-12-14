# VyralBot Documentation

## Overview
VyralBot is a WPF streaming bot application supporting Twitch, Kick, YouTube, Discord and TikTok (TikTok is web-setup only — coming soon) with multi-profile support, custom triggers/actions, workflows, currency, commands, giveaways, polls, watchtime tracking, auto-moderation, embedded OBS, restreaming and a mobile StreamDeck companion.

## Tech Stack
- **Framework:** WPF (.NET 10), CommunityToolkit.Mvvm (MVVM pattern)
- **DI/Hosting:** Microsoft.Extensions.Hosting, Serilog logging
- **Database:** SQLite via Dapper (per-profile databases, DPAPI-encrypted secrets at rest)
- **Twitch:** Custom LightweightTwitchIrc (WebSocket IRC), TwitchLib.EventSub.Websockets, Helix moderation APIs
- **Kick:** KickLib NuGet package (WebSocket chat + REST API)
- **EventBus:** System.Threading.Channels (bounded, throttled)
- **Web Server:** Kestrel (port 5000) for webhooks and API
- **Storage:** `appdata` next to the exe when writable, else `%LOCALAPPDATA%\VyralBot` (never scattered)

## Project Structure
```
src/
  VyralBot.UI/          → WPF app, ViewModels, Views, Converters, Services
  VyralBot.Core/        → EventBus, services (Chat, Commands, Currency, Triggers, etc.)
  VyralBot.Data/        → IDataService, DapperDataService, Entities
  VyralBot.Integrations/→ Twitch, Kick, YouTube, Discord, OBS, Restream, lights integrations
  VyralBot.Api/         → ASP.NET controllers (webhooks, API)
  VyralBot.Plugins/     → Plugin system
  VyralBot.Scripting/   → Scripting support
  VyralBot.Workflows/   → Visual workflow engine (WorkflowRuntime graph interpreter, built-in blocks)
```

## ViewModels
Principal ViewModels in `VyralBot.UI/ViewModels/` (see the Documentation Index UI section for per-ViewModel docs; line counts verified December 2026):
| ViewModel | Lines | Description |
|-----------|-------|-------------|
| `MainViewModel` | 2865 | Navigation, scoped VM management, profile orchestration |
| `ChatViewModel` | 8299 | Multi-platform chat (17+ deps) |
| `PlatformsViewModel` | 2129 | Platform connection management |
| `KickWebSetupViewModel` | 1013 | Kick OAuth setup wizard |
| `TwitchWebSetupViewModel` | 750 | Twitch OAuth setup wizard |
| `BaseOAuthSetupViewModel` | 647 | Abstract OAuth base with WebView2 |
| `SettingsViewModel` | 2206 | Profile management and settings |
| `WebServerSettingsViewModel` | 518 | Web server configuration |
| `KickSettingsViewModel` | 462 | Kick platform settings |
| `GiveawayViewModel` | 920 | Giveaway management |
| `NgrokSetupWizardViewModel` | 484 | Ngrok OAuth wizard |
| `EventTestingViewModel` | 195 | Event testing UI (17 test fires via `TestEventPublisher`) |
| `PollViewModel` | 667 | Poll management |
| `CurrencyViewModel` | 662 | Currency system UI |
| `ProfileSelectorViewModel` | 497 | Profile selection (manual INPC) |
| `SoundsViewModel` | 1370 | Sound file management |
| `VariablesViewModel` | 355 | Variable management |
| `EventHistoryViewModel` | 462 | Event log viewer, CSV export (`ui/event-history-viewmodel.md`) |
| `ConditionalRulesViewModel` | 433 | Conditional rule builder |
| `CommandsViewModel` | 1516 | Command management |
| `KickChatSettingsViewModel` | 448 | Kick chat settings |
| `BaseWebSetupViewModel` | 233 | Simplified web setup base |
| `TwitchChatSettingsViewModel` | 501 | Twitch chat settings |
| `StatisticsViewModel` | 505 | Statistics dashboard, aggregated CSV export (`ui/statistics-viewmodel.md`) |
| `AudioSettingsViewModel` | 469 | Audio configuration |
| `VariablePickerViewModel` | 197 | Variable picker control |
| `WatchtimeViewModel` | 195 | Watchtime viewer |
| `KickDashboardViewModel` | 390 | Kick dashboard |
| `TwitchDashboardViewModel` | 482 | Twitch dashboard |
| `AlertSettingsViewModel` | 461 | Alert configuration |
| `GoogleDemoSetupViewModel` | 126 | Google demo setup |
| `DiscordChatSettingsViewModel` | 303 | Discord chat settings |
| `YoutubeChatSettingsViewModel` | 299 | YouTube chat settings |
| `TiktokChatSettingsViewModel` | 252 | TikTok chat settings |
| `DashboardViewModel` | 532 | Dashboard status |
| `ObsViewModel` | 358 | OBS page host (Full OBS / Bot Studio / Collections tabs) (`ui/obs-viewmodel.md`) |
| `ObsStudioViewModel` | 675 | Embedded libobs studio (`ui/obs-studio-viewmodel.md`) |
| `YouTubeDashboardViewModel` | 348 | YouTube dashboard (`ui/youtube-dashboard-viewmodel.md`) |
| `DocumentationViewModel` | 386 | In-app documentation browser (`ui/documentation-viewmodel.md`) |
| `ViewerProfileViewModel` | 807 | Admin viewer-profile window (`ui/viewer-profile-viewmodel.md`) |
| `DiscordBotIntegrationsViewModel` | 885 | Per-bot external-bot integrations card (`ui/discord-bot-integrations-viewmodel.md`) |
| `TwitchSettingsViewModel` | 27 | Twitch settings (minimal) |
| `ViewModelBase` | 11 | Abstract base (ObservableObject) |

## Core Services
| Service | Location | Description |
|---------|----------|-------------|
| EventBus | `VyralBot.Core/Services/EventBus/` | Channel-based pub/sub (capacity 500, 4 concurrent) |
| Chat | `VyralBot.Core/Services/Chat/` | Message store, auto-reply, event settings |
| Commands | `VyralBot.Core/Services/Commands/` | Command registration, execution, cooldowns |
| Currency | `VyralBot.Core/Services/Currency/` | Points, rewards, redemptions |
| Profiles | `VyralBot.Core/Services/Profiles/` | Profile management, PIN security |
| Variables | `VyralBot.Core/Services/Variables/` | Variable replacement with nested support |
| Statistics | `VyralBot.Core/Services/Statistics/` | Event statistics and export |
| Rules | `VyralBot.Core/Services/Rules/` | Condition evaluation engine |
| Audio | `VyralBot.Core/Services/Audio/` | Sound playback via WebSocket |
| Performance | `VyralBot.Core/Services/Performance/` | Metrics monitoring, object pooling |
| WebServer | `VyralBot.Core/Services/WebServer/` | Dependency tracking for web server |
| Giveaway/Poll/Watchtime | `VyralBot.Core/Services/` | Standalone feature services |

## Data Layer
| File | Description |
|------|-------------|
| `VyralBot.Data/IDataService.cs` | Data service interface |
| `VyralBot.Data/DapperDataService.cs` | SQLite/Dapper implementation |
| `VyralBot.Data/Entities/` | Entity files (Guid IDs) |

## Subsystem Map

Where the major subsystems live and which doc covers them:

| Subsystem | Entry points | Doc |
|---|---|---|
| Quotes | `Core/Services/Quotes/QuoteService`, `!quote` command family, Commands page QUOTES tab | [features/quotes.md](features/quotes.md) |
| Song requests | `Core/Services/Songs/SongRequestService`, `!sr` command family, queue lifecycle | [features/song-requests.md](features/song-requests.md) |
| Restream | `Integrations/Restream/` (engine, builder, validation, bandwidth, FFmpeg locator/acquisition), Restream page | [features/restream.md](features/restream.md) |
| Control API | `Api` Bearer-token `/api` surface (`/api/status`, `/api/events/test`) on the embedded web server | [services/embedded-web-server.md](services/embedded-web-server.md) |
| Event testing | `Integrations/Testing/TestEventPublisher`, Event Testing page | [services/test-event-publisher-service.md](services/test-event-publisher-service.md), [ui/event-testing-viewmodel.md](ui/event-testing-viewmodel.md) |
| Welcome + auto-role | `DiscordBotManager` member-join flow, per-bot `WelcomeSettings` | [services/discord-bot-runtime.md](services/discord-bot-runtime.md) |
| Discord dashboard tab | `DiscordDashboardView`/`ViewModel` (fleet KPIs, mod actions, workflow runs) | [ui/discord-dashboard.md](ui/discord-dashboard.md), [ui/discord-bot-detail.md](ui/discord-bot-detail.md) |
| VyralDeck / StreamDeck | `UI/Services/VyralDeck/` (server, pairing, executor), `mobile/vyral_deck/` | [features/vyraldeck.md](features/vyraldeck.md) |
| Crash pipeline | `App` global handlers, `CrashReport`, crash dialog | [services/crash-pipeline.md](services/crash-pipeline.md) |
| OBS remote control | `Integrations/Obs/WebSocket/ObsWebSocketClient` | [services/obs-websocket-client.md](services/obs-websocket-client.md) |
| Session summaries | `Core/Services/Statistics/SessionSummaryService` (post-stream report), Statistics page Sessions tab, `SessionEndedEvent` | [services/session-summary-service.md](services/session-summary-service.md), [ui/statistics-viewmodel.md](ui/statistics-viewmodel.md) |

## Documentation Index

### Architecture
| Doc | Description |
|-----|-------------|
| [architecture/mvvm-pattern.md](architecture/mvvm-pattern.md) | CommunityToolkit.Mvvm patterns |
| [architecture/viewmodel-base.md](architecture/viewmodel-base.md) | ViewModelBase class |
| [architecture/event-bus.md](architecture/event-bus.md) | Channel-based EventBus |
| [architecture/data-layer.md](architecture/data-layer.md) | Dapper/SQLite data access |
| [architecture/dependency-injection.md](architecture/dependency-injection.md) | DI configuration |
| [architecture/deprecated-components.md](architecture/deprecated-components.md) | Removed components |

### Features
| Doc | Description |
|-----|-------------|
| [features/chat-system.md](features/chat-system.md) | Multi-platform chat |
| [features/event-system.md](features/event-system.md) | Event types and flow |
| [features/kick-integration.md](features/kick-integration.md) | KickLib integration |
| [features/twitch-integration.md](features/twitch-integration.md) | Twitch IRC + EventSub + Helix moderation |
| [features/youtube-integration.md](features/youtube-integration.md) | YouTube chat + SuperChat |
| [features/platform-management.md](features/platform-management.md) | Platform config |
| [features/profile-system.md](features/profile-system.md) | Profile management |
| [features/settings-system.md](features/settings-system.md) | Settings and config |
| [features/flow-editor-canvas.md](features/flow-editor-canvas.md) | Visual flow editor canvas |
| [features/workflow-templates.md](features/workflow-templates.md) | Starter workflow templates (Automation page one-click import) |
| [features/marketplace-sharecodes.md](features/marketplace-sharecodes.md) | Command marketplace + sharecode import |
| [features/quotes.md](features/quotes.md) | Quote database + `!quote` command family |
| [features/song-requests.md](features/song-requests.md) | Chat-driven song request queue + `!sr` command family |
| [features/giveaways-and-polls.md](features/giveaways-and-polls.md) | Weighted-raffle giveaways + chat polls (race-hardened draws/votes, `!poll start Q \| A \| B`, `!vote` alias) |
| [features/poll-overlay.md](features/poll-overlay.md) | Poll OBS browser source (live bars, winner highlight, `/poll/data` endpoint) |
| [features/restream.md](features/restream.md) | Multi-platform FFmpeg restream (ingest, fan-out, verified FFmpeg acquisition, uplink hint) |
| [features/vyraldeck.md](features/vyraldeck.md) | VyralDeck mobile companion (LAN server, PIN pairing, 22 deck actions) |
| [features/chat-feed-overlay.md](features/chat-feed-overlay.md) | Chat-feed OBS browser source (face-cam captions, `chatfeed.html`) |
| [features/death-counter.md](features/death-counter.md) | Death counter (`!death` family, Tools card, OBS widget) |
| [features/goals-overlay.md](features/goals-overlay.md) | Goals-progress OBS browser source (`goals.html`) |
| [features/leaderboard-overlay.md](features/leaderboard-overlay.md) | Points-leaderboard OBS browser source (`leaderboard.html`) |
| [features/loyalty-commands.md](features/loyalty-commands.md) | Loyalty economy chat commands (currency + watchtime surface) |
| [features/variables-and-conditional-rules.md](features/variables-and-conditional-rules.md) | Variable substitution engine + conditional auto-reply rules |

### Services
| Doc | Description |
|-----|-------------|
| [services/action-dispatcher.md](services/action-dispatcher.md) | Action execution |
| [services/workflow-runtime.md](services/workflow-runtime.md) | Workflow graph interpreter + run cancellation |
| [services/trigger-engine.md](services/trigger-engine.md) | Trigger system |
| [services/data-service.md](services/data-service.md) | Data service overview |
| [services/data-services-detailed.md](services/data-services-detailed.md) | Detailed data reference |
| [services/interfaces.md](services/interfaces.md) | All service interfaces |
| [services/kick-service.md](services/kick-service.md) | KickLibChatService |
| [services/kick-oauth-service.md](services/kick-oauth-service.md) | KickLibOAuthService |
| [services/twitch-service.md](services/twitch-service.md) | TwitchService |
| [services/lightweight-twitch-irc.md](services/lightweight-twitch-irc.md) | LightweightTwitchIrc |
| [services/moderation.md](services/moderation.md) | Auto-moderation + mod commands + platform parity |
| [services/discord-bot-runtime.md](services/discord-bot-runtime.md) | Discord gateway + multi-bot manager |
| [services/discord-dm-predicates.md](services/discord-dm-predicates.md) | Discord DM predicates (shared ChatViewModel DM/guild checks extracted in #267) |
| [services/embedded-web-server.md](services/embedded-web-server.md) | Embedded Kestrel web server (webhooks + Bearer control API) |
| [services/crash-pipeline.md](services/crash-pipeline.md) | Global exception handling, secret scrubbing, crash dialog |
| [services/reason-phrase-scrubber.md](services/reason-phrase-scrubber.md) | Shared Core scrubbing for server-supplied HTTP reason phrases (HttpRequestNode errors, Discord token-validation log) |
| [services/obs-websocket-client.md](services/obs-websocket-client.md) | obs-websocket 5 remote-control client |
| [services/test-event-publisher-service.md](services/test-event-publisher-service.md) | TestEventPublisher (canned events for testing + control API) |
| [services/performance-monitor.md](services/performance-monitor.md) | Performance + pooling |
| [services/profile-service.md](services/profile-service.md) | ProfileService |
| [services/profile-switch-cache-registry.md](services/profile-switch-cache-registry.md) | Synchronous profile-switch cache invalidation (issue #389) |
| [services/process-management.md](services/process-management.md) | Process management |
| [services/tts-service.md](services/tts-service.md) | TextToSpeechService (!tts + spoken alerts, SAPI) |
| [services/session-summary-service.md](services/session-summary-service.md) | Stream session summaries (post-stream report, SessionEndedEvent) |
| [services/chat-mode-command-service.md](services/chat-mode-command-service.md) | ChatModeCommandService (!emoteonly/!subonly/!followers/!slow with auto-revert) |
| [services/first-time-chatter-service.md](services/first-time-chatter-service.md) | FirstTimeChatterService (first-time-chatter detection, welcome events) |
| [services/fun-command-service.md](services/fun-command-service.md) | FunCommandService (`!8ball`, `!dice`, `!coinflip`, `!lurk`, `!hug`) |
| [services/global-hotkey-service.md](services/global-hotkey-service.md) | GlobalHotkeyService (soundboard hotkeys via Win32 RegisterHotKey) |
| [services/season-service.md](services/season-service.md) | SeasonService (loyalty seasons / competitive resets) |
| [services/stream-effects-lights.md](services/stream-effects-lights.md) | Stream FX smart lights (Philips Hue flashes + power) |
| [services/stream-live-registry.md](services/stream-live-registry.md) | StreamLiveRegistry (per-platform live status + transition events) |
| [services/stream-tools-command-service.md](services/stream-tools-command-service.md) | StreamToolsCommandService (`!so`, `!clip`, `!raid`, `!title`, `!game`, `!uptime`) |
| [services/warning-command-service.md](services/warning-command-service.md) | WarningCommandService (`!warn` manual warnings, escalation ladder) |

### Models
| Doc | Description |
|-----|-------------|
| [models/entities.md](models/entities.md) | All data entities |
| [models/platform-events.md](models/platform-events.md) | All event records |
| [models/trigger-and-action-entities.md](models/trigger-and-action-entities.md) | Trigger/BotAction entities |

### UI
| Doc | Description |
|-----|-------------|
| [ui/main-viewmodel.md](ui/main-viewmodel.md) | MainViewModel navigation |
| [ui/main-window.md](ui/main-window.md) | MainWindow layout |
| [ui/chat-viewmodel.md](ui/chat-viewmodel.md) | ChatViewModel |
| [ui/chat-view.md](ui/chat-view.md) | Chat view |
| [ui/commands-view.md](ui/commands-view.md) | Commands page (built-in/custom/timers/quotes tabs) |
| [ui/dashboard-viewmodel.md](ui/dashboard-viewmodel.md) | DashboardViewModel |
| [ui/dashboard-view.md](ui/dashboard-view.md) | Dashboard view |
| [ui/platforms-viewmodel.md](ui/platforms-viewmodel.md) | PlatformsViewModel |
| [ui/platforms-view.md](ui/platforms-view.md) | Platforms view |
| [ui/settings-viewmodel.md](ui/settings-viewmodel.md) | SettingsViewModel |
| [ui/settings-view.md](ui/settings-view.md) | Settings view |
| [ui/settings-viewmodels.md](ui/settings-viewmodels.md) | Sub-setting ViewModels |
| [ui/settings-views-xaml.md](ui/settings-views-xaml.md) | Settings XAML views |
| [ui/sounds-view.md](ui/sounds-view.md) | Sounds page (sound library, test playback) |
| [ui/statistics-viewmodel.md](ui/statistics-viewmodel.md) | Statistics page (dashboards, aggregated CSV export) |
| [ui/profile-selector.md](ui/profile-selector.md) | Profile selector |
| [ui/data-management.md](ui/data-management.md) | Settings → Data Management (storage, inventory, backup/import) |
| [ui/converters.md](ui/converters.md) | Value converters |
| [ui/converters-reference.md](ui/converters-reference.md) | Converter reference |
| [ui/dialogs-and-modals.md](ui/dialogs-and-modals.md) | Dialogs |
| [ui/discord-bot-detail.md](ui/discord-bot-detail.md) | Per-bot Discord dashboard |
| [ui/discord-dashboard.md](ui/discord-dashboard.md) | Discord DASHBOARD tab (fleet KPIs, mod actions, workflow runs) |
| [ui/event-history-viewmodel.md](ui/event-history-viewmodel.md) | Event History page (event log viewer, CSV export) |
| [ui/event-testing-viewmodel.md](ui/event-testing-viewmodel.md) | Event Testing page (TestEventPublisher UI) |
| [ui/performance-view.md](ui/performance-view.md) | Performance tab (live metrics, health, child processes) |
| [ui/viewer-hub.md](ui/viewer-hub.md) | Viewer Hub (linking, bonuses, odds, goals) |
| [ui/kick-ui-viewmodels.md](ui/kick-ui-viewmodels.md) | Kick ViewModels |
| [ui/kick-web-setup-viewmodel.md](ui/kick-web-setup-viewmodel.md) | Kick OAuth setup |
| [ui/twitch-settings-viewmodel.md](ui/twitch-settings-viewmodel.md) | Twitch ViewModels |
| [ui/oauth-setup-wizards.md](ui/oauth-setup-wizards.md) | OAuth setup wizards |
| [ui/setup-views-xaml.md](ui/setup-views-xaml.md) | Setup XAML views |
| [ui/theme-system.md](ui/theme-system.md) | Theme system |
| [ui/THEMING.md](ui/THEMING.md) | Theming guide (switch/extend themes) |
| [ui/view-code-behind.md](ui/view-code-behind.md) | Code-behind patterns |
| [ui/alert-settings-view.md](ui/alert-settings-view.md) | Visual Alerts settings page (overlay toggles + test buttons) |
| [ui/chat-hub.md](ui/chat-hub.md) | Chat Hub (unified per-platform chat configuration) |
| [ui/obs-viewmodel.md](ui/obs-viewmodel.md) | OBS page host (Full OBS / Bot Studio / Collections tabs) |
| [ui/obs-studio-viewmodel.md](ui/obs-studio-viewmodel.md) | Embedded libobs studio (Bot Studio tab) |
| [ui/youtube-dashboard-viewmodel.md](ui/youtube-dashboard-viewmodel.md) | YouTube dashboard |
| [ui/documentation-viewmodel.md](ui/documentation-viewmodel.md) | In-app documentation browser |
| [ui/viewer-profile-viewmodel.md](ui/viewer-profile-viewmodel.md) | Admin viewer-profile window |
| [ui/discord-bot-integrations-viewmodel.md](ui/discord-bot-integrations-viewmodel.md) | Per-bot external-bot integrations card |

### Other
| Doc | Description |
|-----|-------------|
| [application/app-entry.md](application/app-entry.md) | App startup and DI |
| [integrations/twitch-irc-client.md](integrations/twitch-irc-client.md) | IRC client details |
| [KICK_API_COMPLETE_DOCUMENTATION.md](KICK_API_COMPLETE_DOCUMENTATION.md) | Kick public API reference |
| [copilot-instructions.md](copilot-instructions.md) | Coding guidelines |
| [CHANGELOG.md](CHANGELOG.md) | Release changelog |
| [release-qa-checklist.md](release-qa-checklist.md) | Manual pre-release QA checklist (build, tests, smoke pass) |
| [BUILD_WARNINGS_AND_FIXES.md](BUILD_WARNINGS_AND_FIXES.md) | Build warnings and fixes log |
| [TESTING_KICK_WEBHOOK_FLOW.md](TESTING_KICK_WEBHOOK_FLOW.md) | Kick testing guide — chat via Pusher, webhooks for follows/bans |
| [TWITCH_SETUP_WIZARD_AUDIT.md](TWITCH_SETUP_WIZARD_AUDIT.md) | Twitch setup wizard audit (historical reference) |
