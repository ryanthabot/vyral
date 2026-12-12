# Viewer Profile ViewModel (admin viewer-profile window)

## Overview
ViewModel for the admin viewer-profile window, opened from chat/Viewer Hub
with a username + platform. Loads everything about that viewer through
`IViewerProfileService` on a background thread and marshals results onto the
UI dispatcher. The Refresh button re-runs the load; per-row **Unlink**
removes a single account from the link group (banned-user override), and
per-row **Open** drills into that one account in a full-window overlay fed by
`IViewerProfileService.GetAccountDetailAsync` — Back just hides the overlay,
leaving the underlying profile untouched.

## Source Files
- **File:** `src/VyralBot.UI/ViewModels/ViewerProfileViewModel.cs` (~807 lines)
- **Class:** `ViewerProfileViewModel : ViewModelBase`
- **View:** `src/VyralBot.UI/Views/ViewerProfileWindow.xaml(.cs)` (a `Window`)
- **Registration:** DI **transient** in `App.xaml.cs` (one instance per opened
  window) — not a `MainViewModel` scope. `ChatViewModel` resolves it and
  reuses a single open window (`_openViewerProfileWindow`).

## Constructor Dependencies
- `ILogger<ViewerProfileViewModel>`
- `IViewerProfileService` (`VyralBot.Core.Services.Linking`) — profile/account loads
- `ILinkCodeService` — per-account unlink

## Observable Properties
- Header: `WindowTitle`, `HeaderUsername`, `HeaderPlatform`, `ViewerIdDisplay`, `PlatformUserIdDisplay`, `IsLinked`, `IsLoading` (+ derived `CanRefresh`), `StatusMessage`, `WatchingNowSummary`, `TotalEvents`, `EventsWindowDisplay`, `TotalBalanceDisplay`
- Section flags: `HasAccounts`, `HasStatusRows`, `HasEconomyRows`, `HasTransactions`, `HasActivityRows`, `HasGoals`, `HasGiveaways`, `HasPerks`, `HasEventStats`, `HasPlatformEarnings`, `HasDms`, `HasModActions`
- Drill-down: `IsAccountDrillDownOpen`, `IsDrillDownLoading`, `DrillDownHeader`, `DrillDownPlatformUserIdDisplay`, `DrillDownAccount`, `HasDrillDown*` flags

## Section Collections
`Accounts`, `StatusRows`, `EconomyRows`, `Transactions`, `ActivityRows`,
`Goals`, `Giveaways`, `Perks`, `EventStats`, `PlatformEarningRows`,
`DmRows`, `ModActionRows` — plus mirrored `DrillDown*` collections for the
single-account overlay, so closing the drill-down restores the profile view
exactly as it was.

## Commands
- `RefreshAsync` — re-runs `LoadAsync()`
- `CloseAccountDrillDown` — hides the overlay
- Per-account-row `OpenAsync` / `UnlinkAsync` — delegate back to the owner
  ViewModel (`OpenAccountDrillDownAsync` / `UnlinkAccountAsync`); unlink goes
  through `ILinkCodeService.UnlinkAsync`

## Lifecycle
Call `InitializeAsync(username, platform)` after construction; it performs
the initial load. `IsLinked` is false when the account has no unified
ViewerId, which the view renders as the "not linked" state.
