# YouTube Dashboard ViewModel

## Overview
ViewModel for the YouTube dashboard page: connection status, channel/username,
an optional WebView2 stream preview, edit-stream-info fields, and a live
activity feed fed by YouTube chat events.

## Source Files
- **File:** `src/VyralBot.UI/ViewModels/YouTubeDashboardViewModel.cs` (~348 lines)
- **Class:** `YouTubeDashboardViewModel : ViewModelBase`
- **View:** `src/VyralBot.UI/Views/YouTubeDashboardView.xaml(.cs)`
- **Registration:** DI singleton (`App.xaml.cs`), reached through
  `MainViewModel`'s `_youTubeDashboardScope`

## Constructor Dependencies
- `ILogger<YouTubeDashboardViewModel>`
- `IDataService`
- `IEventBus`
- `IStreamActionsService` — applying stream title/description edits

## Observable Properties
- Connection: `Username`, `ChannelName`, `Status`, `IsConnected`, `IsLive`
- Preview: `ShowStreamPreview`, `ShowPreviewPanel`, `StreamUrl`, `StatusMessage`
- Edit stream info: `IsEditStreamInfoOpen`, `EditStreamTitle`, `EditStreamDescription`
- `RecentActivity` — capped live activity feed (`MaxActivityItems = 50`, oldest dropped)

## Commands
- `PreviewStreamAsync` / `CloseStreamPreview` — WebView2 preview
  (`StreamPreviewWebView`; the view raises `WebView2InitializeRequested`)
- `TogglePreviewPanel`
- `SaveSettingsAsync`
- `ToggleEditStreamInfo` / `ApplyStreamInfoAsync`

## Lifecycle
`InitializeAsync()` loads the saved YouTube settings and subscribes (once,
guarded by `_isSubscribed`) to `YouTubeChatMessageEvent` and
`YouTubeLiveChatStateEvent` on the `IEventBus`, appending to `RecentActivity`
and tracking live/connected state. Closing the preview disposes the WebView2
control so it frees immediately.
