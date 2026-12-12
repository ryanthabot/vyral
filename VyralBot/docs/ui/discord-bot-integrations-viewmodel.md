# Discord Bot Integrations ViewModel

## Overview
ViewModel behind the per-bot "Integrations" card on the Discord bot detail
page. The user registers external bot services (BotGhost, MEE6, Dyno,
Carl-bot or a custom one), opens their dashboard to sign in, and lists the
command names those services run. Any name matching a Vyral custom command
for this bot (or an unscoped "all bots" command) or a built-in moderation
command is shown as a conflict that can be disabled on the Vyral side.

## Source Files
- **File:** `src/VyralBot.UI/ViewModels/DiscordBotIntegrationsViewModel.cs` (~885 lines;
  also defines `IntegrationPreset`, `IntegrationItemViewModel` and
  `ConflictRowViewModel` in the same file)
- **Class:** `DiscordBotIntegrationsViewModel : ViewModelBase`
- **View:** `src/VyralBot.UI/Views/Controls/DiscordBotIntegrationsCard.xaml(.cs)`,
  hosted in `Views/DiscordBotDetailView.xaml`
- **Registration:** not DI-registered. The card control is instantiated by
  XAML, so its code-behind builds this ViewModel itself from
  `App.ServiceProvider` (`new DiscordBotIntegrationsViewModel(logger, dataService)`,
  `DiscordBotIntegrationsCard.xaml.cs:50`) and auto-follows the hosting
  detail ViewModel's `BotId`; `Load(botId)` (called by the detail page) loads
  that bot's integrations.

## Constructor Dependencies
- `ILogger<DiscordBotIntegrationsViewModel>?` — null falls back to `NullLogger`
- `IDataService`

## Presets
`Presets`: BotGhost (`botghost.com/dashboard`), MEE6 (`mee6.xyz/dashboard`),
Dyno (`dyno.gg/dashboard`), Carl-bot (`carl.gg/dashboard`), and Other (null
URL — the user fills in name + URL).

## Observable Properties
- Identity/load: `BotId`, `IsLoaded`, `IsBusy`, `StatusText`
- Detected bots: `SelectedDetectedBot`, `DiscoveryCommand` (default `!help`), `HasDetectedBots`, `DetectStatus`
- Lists: `Integrations`, `Conflicts` (via `HasIntegrations` / `HasConflicts`)
- Add/edit form: `IsEditing`, `IsAddMode`, `FormHeaderText`, `SelectedPreset`, `EditName`, `EditUrl`, `EditCommands`
- Empty-state hints: `ShowEmptyIntegrationsHint`, `ShowNoConflictsHint`

## Commands
- `BeginAdd`, `CancelEdit`, `SaveIntegrationAsync`, `EditIntegration`, `RemoveIntegrationAsync`
- `OpenSite` — opens the service's dashboard URL in the browser
- `DisableInVyralAsync` / `ReenableInVyralAsync` — disable/re-enable the
  conflicting Vyral command (custom commands directly; built-ins via the
  persisted disabled list)
- `RefreshDetected` / `DetectCommandsAsync` — discover other bots in the guild

## Storage & Honest V1 scope
- Two Config rows per bot via `IDataService`:
  `DiscordBot.{botId}.Integrations` (JSON array of
  `{Name, WebsiteUrl, CommandNames[]}`) and
  `DiscordBot.{botId}.DisabledBuiltIns` (JSON array of built-in command names).
- BotGhost/MEE6 & co. expose no public API to read a user's command list, so
  the user enters command names manually — the card never claims to sync them.
- The `DisabledBuiltIns` list is enforced at runtime: `ChatViewModel`'s
  Discord moderation handler skips a built-in command for that bot while its
  name is persisted here (`BuiltInModerationCommandNames`: kick, ban, unban,
  mute, unmute, slowmode, purge/clear, help).

## Related
- `docs/ui/discord-bot-detail.md` — the per-bot detail page hosting this card
- `docs/services/discord-bot-runtime.md` — managed-bot runtime services
