# Settings ViewModel

## Overview
Manages profile settings, PIN security, and exposes sub-ViewModels for web server and variables configuration.

## Source File
- **File:** `src/VyralBot.UI/ViewModels/SettingsViewModel.cs` (~604 lines)
- **Namespace:** `VyralBot.UI.ViewModels`
- **Class:** `SettingsViewModel : ViewModelBase, IDisposable`

## Constructor Dependencies
- `ILogger<SettingsViewModel>`
- `IProfileService`
- `IDataService`
- `WebServerSettingsViewModel`
- `VariablesViewModel`
- `PerformanceViewModel`, `ViewerHubViewModel`, `PlatformStartupSettingsViewModel`, `DataManagementViewModel` and platform/OBS services (see the source for the full list)

## Exposed Sub-ViewModels
- `WebServerSettingsViewModel WebServerSettingsViewModel`
- `VariablesViewModel VariablesViewModel`
- `PerformanceViewModel PerformanceViewModel`
- `ViewerHubViewModel ViewerHubViewModel` (singleton; see [viewer-hub.md](viewer-hub.md))
- `PlatformStartupSettingsViewModel PlatformStartupSettingsViewModel`
- `DataManagementViewModel DataManagementViewModel`

## Profile PIN change (issue #491)
- `ShowChangePinDialogForProfileCommand` allows the PIN dialog only for
  the currently active profile — compared by **name**, not reference
  (same pattern as the #470 delete guard), so a refreshed profile list
  holding a new instance of the still-current profile does not wrongly
  refuse it. `ConfirmDeleteCommand` likewise removes the deleted profile
  from `Profiles` by name.

## Profile deletion (issue #470)
- `RequestDeleteProfileCommand` refuses the currently active profile —
  compared by **name**, not reference, so a refreshed profile list with a
  stale `CurrentProfile` instance cannot wave the delete through.
- `ConfirmDeleteCommand` (PIN prompt first for PIN-protected profiles)
  deletes via `IProfileService.DeleteProfileAsync`, removes the profile from
  `Profiles`, and clears `CurrentProfile` when the deleted profile was the
  current one (the `ProfileSwitchedEvent` teardown in MainViewModel replaces
  this VM, but its handler can lag). Deleting the current profile through
  this path invalidates profile-scoped caches and publishes the
  empty-successor event (issue #457 service contract), covered end-to-end
  by `Issue470DeleteCurrentProfileViewModelPathTests`.

## Profile export (issue #472)
- `ExportProfileCommand` picks the destination with the shared
  `ProfileBackupExport.ChooseExportPath` save dialog (defaults to
  `MyDocuments\<name>_backup.zip`; cancelling is a silent no-op), shows the
  shared DPAPI credentials warning (`ProfileBackupExport.ConfirmExportIncludesCredentials`,
  "Export anyway?" — declining writes nothing), then calls
  `IProfileService.ExportProfileAsync` and reports the final path in
  `StatusMessage`. The same helper backs Data Management's Export Profile
  Backup so the two paths cannot drift; internal
  `ExportPathChooserOverride`/`ExportCredentialsWarningOverride` seams exist
  for tests (covered by `Issue472SettingsExportDialogTests`).

## Lifecycle
- Implements `IDisposable`: `Dispose` stops the Viewer Hub pending-codes
  30s poller (`ViewerHubViewModel.Cleanup`) — the poller otherwise outlives
  the page because ViewerHubViewModel is a singleton. The DI scope disposes
  the page VM on navigation away or Settings re-entry.
- `OnSelectedCategoryChanged` starts the poller while `SelectedCategory` is
  `"ViewerHub"` and stops it for any other category.

## Observable Properties
- `ObservableCollection<Profile> Profiles`
- `Profile? CurrentProfile`
- `bool AutoLogin`
- `string SelectedCategory` (defaults to "Profile", partial method `OnSelectedCategoryChanged`)
- `string? StatusMessage`
- Dialog flags: `ShowDeleteConfirmation`, `ShowChangePinDialog`, `ShowCreateProfileDialog`, `ShowSwitchProfileDialog`
- PIN fields: `CurrentPin`, `NewPin`, `ConfirmNewPin`, `SwitchProfilePin`
- New profile: `NewProfileName`, `NewProfileDisplayName`, `NewProfilePin`
- Platform state: `IsTwitchConnected`, `IsKickConnected`, `IsYouTubeConnected` (+ TikTok/Discord/OBS flags) — all live-resolved via `PlatformConnectionService.IsPlatformConnected` (also a constructor dependency), never the persisted DB status alone (issue #97). Facebook/Rumble cards have no command; Twitch routes to Connections, not the relabeled TwitchSettings stub.
- Platform settings: `SelectedPlatformViewModel`, `ShowPlatformGrid`

## All Files
| File | Description |
|------|-------------|
| `src/VyralBot.UI/ViewModels/SettingsViewModel.cs` | Settings ViewModel (604 lines) |
