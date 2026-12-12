# OBS ViewModel (OBS page host)

## Overview
ViewModel for the OBS page. It hosts three tabs: **Full OBS** (the real
obs64.exe window hosted in-page, via `ObsHostViewModel`), **Bot Studio** (the
embedded libobs studio, via `ObsStudioViewModel`), and **Collections** (imports
OBS scene-collection JSON verbatim, browses the imported documents as a tree,
and exports byte-identical copies).

## Source Files
- **File:** `src/VyralBot.UI/ViewModels/ObsViewModel.cs` (~358 lines)
- **Class:** `ObsViewModel : ViewModelBase, IDisposable`
- **View:** `src/VyralBot.UI/Views/ObsView.xaml(.cs)` (tabs host
  `Views/ObsHostView.xaml` and `Views/ObsStudioView.xaml`)
- **Registration:** DI singleton in `App.xaml.cs`; reached through
  `MainViewModel`'s `_obsScope` (`NavigateToObsAsync`)

## Constructor Dependencies
- `ObsSceneCollectionStore` — imported scene-collection documents
- `ObsStudioViewModel` — exposed as `Studio` (Bot Studio tab)
- `ObsHostViewModel` — exposed as `Host` (Full OBS tab)
- `IDataService`
- `ILogger<ObsViewModel>`

## Observable Properties
- Tab selection: `IsFullObsTabSelected` (default `true`), `IsStudioTabSelected`, `IsCollectionsTabSelected`
- Collections tab: `Collections` (`ObservableCollection<ObsCollectionRow>`), `SelectedCollection`, `DocumentTree` (`ObservableCollection<ObsTreeNode>`), `CurrentDocument`, `SceneSummary`, `StatusMessage`

## Commands
- `SelectTabAsync(string)` — switches tabs; the Bot Studio engine boots lazily
  the first time that tab is selected, never on app start or on the default
  Full OBS tab
- `LoadAsync`, `ImportAsync`, `LoadCollectionAsync`, `ExportAsync`, `DeleteAsync` — Collections-tab store operations

## Lifecycle
- `InitializeAsync()` (awaited by `MainViewModel` on every OBS navigation)
  loads collections and initializes the Full OBS host; `Dispose()` tears the
  page VM (and its tab children) down.

## Related
- `docs/ui/obs-studio-viewmodel.md` — the embedded-studio tab VM
- `docs/services/obs-websocket-client.md` — remote OBS control seam the
  workflow Streaming blocks and VyralDeck OBS buttons use
