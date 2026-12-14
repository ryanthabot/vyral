# OBS Studio ViewModel (embedded libobs studio)

## Overview
ViewModel for the embedded OBS studio page (the "Bot Studio" tab of the OBS
page): engine lifecycle, live scenes/sources of the running libobs instance,
stream/record/replay outputs and the 1 Hz stats strip. Every service call is
wrapped so a native fault degrades to a status message instead of taking the
app down.

## Source Files
- **File:** `src/VyralBot.UI/ViewModels/ObsStudioViewModel.cs` (~675 lines)
- **Class:** `ObsStudioViewModel : ViewModelBase, IDisposable`
- **View:** `src/VyralBot.UI/Views/ObsStudioView.xaml(.cs)`, hosted in the
  Bot Studio tab of `Views/ObsView.xaml`
- **Registration:** DI singleton in `App.xaml.cs`, injected into
  `ObsViewModel` as its `Studio` tab (not a `MainViewModel` scope)

## Constructor Dependencies
- `ObsEngine` (`VyralBot.Integrations.Obs.Engine`) — libobs lifecycle/status
- `ObsStudioService` — scenes/sources of the running engine
- `ObsOutputService` — stream/record/replay outputs
- `ObsInstallLocator` — locating a usable OBS/libobs install
- `ObsBundledCollectionService` — bundled starter scene collection
- `IDataService` — config persistence (category `Obs`)
- `ILogger<ObsStudioViewModel>`

## Observable Properties
- Engine: `EngineStatusText`, `IsEngineReady`, `IsInitializing`, `IsNotInstalled`
- Scenes/sources: `Scenes`, `SelectedScene`, `SceneSources` (rows carry `IsCurrent`/`Visible`/`Locked`)
- Outputs: `StreamActive`, `RecordActive`, `ReplayActive` and their
  `*Starting` flags; `StatusText`, `ReplaySavedText`
- Stats strip (1 Hz): `FpsText`, `ResolutionText`, `UptimeText`
- Missing sources: `MissingSources`, `HasMissingSources`, `MissingSourcesText`

## Commands
- `InitializeEngineAsync` (can-execute: not ready and not already initializing)
- `RefreshScenesAsync`, `SelectSceneAsync`, `RefreshItemsAsync`
- `SetItemVisibleAsync`, `SetItemLockedAsync` (per-source row toggles)
- `LoadCollectionFromFileAsync`
- `ToggleStreamAsync`, `ToggleRecordAsync`, `ToggleReplayAsync`, `SaveReplayAsync`

## Lifecycle & Persistence
- `InitializeAsync()` reads engine status off the UI thread (status calls can
  block while init/shutdown holds the native gate), then auto-initializes the
  engine unless config `Obs.AutoInit` is `"false"`. This runs when the Bot
  Studio tab is first selected (see `docs/ui/obs-viewmodel.md`), not at app start.
- Config keys (category `Obs`): `Obs.AutoInit`, `Obs.LastCollectionPath`.
- Engine `StatusChanged` arrives on the threadpool; handlers marshal to the UI
  dispatcher. `Dispose()` stops the stats timer and unsubscribes.
