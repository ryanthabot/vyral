# Documentation ViewModel (in-app docs browser)

## Overview
ViewModel for the in-app documentation browser (Home → Documentation).
Renders the AppDocs markdown set GitBook-style: nav tree, search,
back/forward history, cross-links between pages, and read-only code views
for source links.

## Source Files
- **File:** `src/VyralBot.UI/ViewModels/DocumentationViewModel.cs` (~386 lines;
  also defines `DocNavSection` and `DocNavPage` in the same file)
- **Class:** `DocumentationViewModel : ViewModelBase`
- **View:** `src/VyralBot.UI/Views/DocumentationView.xaml(.cs)` (WebView2 host)
- **Registration:** DI singleton in `App.xaml.cs`, reached through
  `MainViewModel`'s `_documentationScope`
- **Docs service:** `src/VyralBot.UI/Services/Docs/DocumentationService.cs` —
  loads `AppDocs/appdocs.json` (manifest of sections/pages) and renders pages
  with Markdig; the same markdown is the source of truth on GitHub and in the app

## Constructor
Parameterless. The constructor kicks off `InitializeAsync()` fire-and-forget
(`_ = InitializeAsync()`) so docs load lazily from the view; a missing AppDocs
folder only degrades this page. `InitializeAsync()` builds the service via
`DocumentationService.Create()` (walks up from the exe to find `AppDocs`,
falls back to an `AppDocs` folder next to the executable), fills `Sections`
from the manifest, and navigates to `index.md`.

## Observable Properties
- `Sections` (`ObservableCollection<DocNavSection>` — sidebar nav tree)
- `CurrentPageTitle`, `CurrentPath`, `StatusMessage`, `HasError`
- `CanGoBack`, `CanGoForward`, `SearchText`
- `CurrentHtml` — complete HTML for the WebView2; always notifies so
  back/forward re-navigates

## Commands
- `OpenPage(DocNavPage?)` — sidebar navigation
- `GoBack` / `GoForward` — history stack (`HistoryEntry` page/code entries)
- `RefreshDocs` — reload manifest and re-render the current entry
- `OpenDocsFolder` — opens the AppDocs folder on disk

## Behaviour notes
- Relative links between AppDocs pages stay in the browser; links out of
  AppDocs into source files (e.g. `../../src/...`) open in the built-in
  read-only code view instead of leaving the app.
- `SearchText` filters the nav sections/pages (`ApplyNavFilter` toggles
  `IsVisible` on sections/pages).
- Missing `AppDocs` folder → `HasError` with a status message telling the
  user where the folder should sit; the rest of the app is unaffected.
