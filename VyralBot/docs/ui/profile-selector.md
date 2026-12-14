# Profile Selector

## Overview
Modal window for profile selection on app startup. Uses manual INotifyPropertyChanged (not CommunityToolkit.Mvvm).

## Source Files
- **ViewModel:** `src/VyralBot.UI/ViewModels/ProfileSelectorViewModel.cs` (~497 lines)
  - **Class:** `ProfileSelectorViewModel : INotifyPropertyChanged` (manual implementation, not ViewModelBase)
  - **Constructor:** `IProfileService`, `ILogger<ProfileSelectorViewModel>`
  - **Properties (manual):** `SelectedProfile`, `EnteredPin`, `NewProfileName`, profiles list, dialog state flags
- **View:** `src/VyralBot.UI/Views/ProfileSelectorWindow.xaml`
- **Code-behind:** `src/VyralBot.UI/Views/ProfileSelectorWindow.xaml.cs`

## Features
- Profile list display
- PIN entry for protected profiles
- Create new profile dialog
- Auto-login support
- Delete (VM `DeleteProfileCommand`, guarded: only when more than one profile
  exists — deleting the *current* profile is allowed here, unlike Settings)
  — after the Yes/No confirm, PIN-protected profiles must unlock first:
  a masked PIN prompt (`PromptForDeletePin`, PasswordBox max 6 digits, same
  entry pattern as the unlock flow) validated via `IProfileService.ValidatePinAsync`
  before `DeleteProfileAsync` runs. Wrong/cancelled PIN aborts the delete with an
  error message; the PIN itself is never logged. Deleting the current profile
  relies on the service's empty-successor `ProfileSwitchedEvent` + synchronous
  cache invalidation (issue #457); the VM then drops the profile from the list
  and selects the survivor. The modal confirm has an internal
  `ConfirmDeleteOverride` test seam (issue #470) so the command path can be
  driven headless; production (`null`) keeps the `MessageBox`.

## All Files
| File | Description |
|------|-------------|
| `src/VyralBot.UI/ViewModels/ProfileSelectorViewModel.cs` | Manual INPC ViewModel (497 lines) |
| `src/VyralBot.UI/Views/ProfileSelectorWindow.xaml` | Window XAML |
| `src/VyralBot.UI/Views/ProfileSelectorWindow.xaml.cs` | Code-behind |
