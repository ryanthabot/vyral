# Main ViewModel

## Overview
Central navigation and orchestration ViewModel. Manages sidebar navigation, lazy-loaded scoped ViewModels (31 scopes), profile selection, and platform connection state.

## Source File
- **File:** `src/VyralBot.UI/ViewModels/MainViewModel.cs` (~2865 lines)
- **Namespace:** `VyralBot.UI.ViewModels`
- **Class:** `MainViewModel : ViewModelBase`

## Constructor Dependencies
- `DashboardViewModel` — always-loaded dashboard
- `IServiceProvider` — for creating scoped ViewModels
- `IProfileService` — profile operations
- `ProfileSettingsLoader` — loads profile settings on switch
- `IEventBus` — navigate/profile/platform-connection events
- `IDiscordService` — legacy Discord setup connection state
- `IDiscordBotManager` — managed Discord bots (auto-start, live state)
- `PlatformConnectionService` — platform connect/disconnect orchestration
- `ILogger<MainViewModel>`

## Scoped ViewModels (Lazy-Loaded)
Each gets its own `IServiceScope` created on first navigation. The table lists
all 31 `IServiceScope` fields declared in `MainViewModel.cs`, in declaration
order (the last one, `_discordSetupPageScope`, is declared further down the
file with the Discord setup-page navigation code):

| ViewModel | Scope Field |
|-----------|-------------|
| `PlatformsViewModel` | `_platformsScope` |
| `ChatViewModel` | `_chatScope` |
| `TwitchDashboardViewModel` | `_twitchDashboardScope` |
| `KickDashboardViewModel` | `_kickDashboardScope` |
| `YouTubeDashboardViewModel` | `_youTubeDashboardScope` |
| `DiscordDashboardViewModel` | `_discordDashboardScope` |
| `DiscordBotsViewModel` | `_discordBotsScope` |
| `DiscordBotDetailViewModel` | `_discordBotDetailScope` |
| `SettingsViewModel` | `_settingsScope` |
| `AudioSettingsViewModel` | `_audioSettingsScope` |
| `SoundsViewModel` | `_soundsScope` |
| `StatisticsViewModel` | `_statisticsScope` |
| `EventHistoryViewModel` | `_eventHistoryScope` |
| `AlertSettingsViewModel` | `_alertSettingsScope` |
| `ConditionalRulesViewModel` | `_conditionalRulesScope` |
| `GiveawayViewModel` | `_giveawayScope` |
| `PollViewModel` | `_pollScope` |
| `WatchtimeViewModel` | `_watchtimeScope` |
| `EventTestingViewModel` | `_eventTestingScope` |
| `GoogleDemoSetupViewModel` | `_demoSetupScope` |
| `NgrokSetupWizardViewModel` | `_ngrokSetupWizardScope` |
| `ChatHubViewModel` | `_chatHubScope` |
| `ToolsViewModel` | `_toolsScope` |
| `IntegrationsViewModel` | `_integrationsScope` |
| `DocumentationViewModel` | `_documentationScope` |
| `AutomationViewModel` | `_automationScope` |
| `ModeratorViewModel` | `_moderatorScope` |
| `ObsViewModel` | `_obsScope` |
| `RestreamViewModel` | `_restreamScope` |
| `StreamDeckViewModel` | `_streamDeckScope` |
| `DiscordWebSetupViewModel` | `_discordSetupPageScope` |

Not MainViewModel scopes: `ViewerProfileViewModel` is transient (one per
opened viewer-profile window, resolved by `ChatViewModel`), `ObsStudioViewModel`
and `ObsHostViewModel` are singletons consumed by `ObsViewModel`'s tabs, and
`DiscordBotIntegrationsViewModel` is built by its card control — see their
per-VM docs under `docs/ui/`.

## Observable Properties
- `ViewModelBase? CurrentViewModel` — currently displayed ViewModel
- `string Title` — window title ("Vyral")
- `bool IsSidebarExpanded`
- `bool IsPlatformsExpanded`, `bool IsChatFeaturesExpanded`, `bool IsStreamToolsExpanded`, `bool IsRestreamExpanded` — sidebar section toggles
- `bool IsTwitchConnected`, `bool IsKickConnected`, `bool IsYouTubeConnected`, `bool IsDiscordConnected` — platform state
- `bool ShowProfileSelector`, `bool ShowPinEntry`, `bool ShowCreateProfile`
- `string NewProfileName`

## Navigation Pattern
RelayCommands navigate by setting `CurrentViewModel` to the appropriate scoped ViewModel (created on first access via `IServiceProvider.CreateScope()`). Scopes are disposed on profile switch / memory-pressure cleanup paths in the same file.

## All Files
| File | Description |
|------|-------------|
| `src/VyralBot.UI/ViewModels/MainViewModel.cs` | Main ViewModel (2865 lines) |
