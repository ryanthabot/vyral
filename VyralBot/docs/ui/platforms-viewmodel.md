# Platforms ViewModel

## Overview
Manages the Platforms page: platform selection cards, OAuth setup flows and connect/disconnect for Twitch, Kick, YouTube and Discord (live), plus Coming-Soon stubs for TikTok, Facebook Gaming and Rumble. Feature-level companion: `docs/features/platform-management.md`.

## Source File
- **File:** `src/VyralBot.UI/ViewModels/PlatformsViewModel.cs` (~2129 lines)
- **Namespace:** `VyralBot.UI.ViewModels`
- **Class:** `PlatformsViewModel : ViewModelBase` (DI singleton, registered in `App.xaml.cs`)

## Constructor Dependencies (16, in order)
- `ILogger<PlatformsViewModel>`
- `IDataService`
- `ITwitchService`
- `TwitchOAuthService`
- `TwitchWebSetupViewModel`
- `IKickService`
- `KickLibOAuthService`
- `KickWebSetupViewModel`
- `IYouTubeService`
- `YouTubeWebSetupViewModel`
- `TikTokWebSetupViewModel`
- `DiscordWebSetupViewModel`
- `IDiscordService`
- `IDiscordBotManager`
- `IProfileService`
- `PlatformConnectionService` (live connected/configured resolution — see `ResolveLiveStatus`)

The constructor subscribes to each web-setup ViewModel's `SetupCompleted` event and to `IDiscordBotManager.BotsChanged` (live Discord card refresh).

## Observable Properties
- `string TwitchStatus`, `bool IsTwitchConnected`, `string TwitchChannel`, `string TwitchUsername`
- `string KickStatus`, `bool IsKickConnected`, `string KickUsername`
- `string YoutubeStatus`, `bool IsYouTubeConnected`, `string YoutubeUsername`, `Platform? YouTubePlatformRow`
- `string TiktokStatus`, `bool IsTikTokConnected`, `string TiktokUsername`
- `string DiscordStatus`, `bool IsDiscordConnected`, `string DiscordUsername`
- `bool IsFacebookConnected`, `bool IsRumbleConnected` (coming-soon stubs)
- `bool ShowTwitchConnection`, `bool ShowKickConnection`, `bool ShowYouTubeConnection`, `bool ShowTikTokConnection`, `bool ShowDiscordConnection`
- `string StatusMessage`, `bool IsConnecting`, `bool NeedsSetup`, `bool IsConfigured`
- `bool ShowPlatformSelection`, `bool ShowTwitchSetup`, `bool ShowKickSetup`, `bool ShowYouTubeSetup`, `bool ShowTikTokSetup`, `bool ShowDiscordSetup`
- Status semantics (issue #97): `Is*Connected`/`*Status` come from live service state first (`ResolveLiveStatus`); credentials without a live service show "Configured — not connected" and open the connection card (Reconnect) instead of the setup wizard. TikTok is always not-connected/"Coming Soon" — no pipeline exists. Facebook/Rumble have no select commands at all — their cards are disabled Coming Soon (issue #131); `IsFacebookConnected`/`IsRumbleConnected` stay false.

## Exposed Sub-ViewModels
- `TwitchWebSetupViewModel WebSetupViewModel` — Twitch OAuth browser flow
- `KickWebSetupViewModel KickWebSetupViewModel` — Kick OAuth browser flow
- `YouTubeWebSetupViewModel YouTubeWebSetupViewModel` — YouTube browser OAuth; completion auto-connects `IYouTubeService` (skipped when already connected)
- `TikTokWebSetupViewModel TikTokWebSetupViewModel` — wizard exists but is not opened from the card (`SelectTikTokAsync` is a Coming-Soon stub; the wizard saves Status `"Coming Soon"`, never `"Connected"`)
- `DiscordWebSetupViewModel DiscordWebSetupViewModel` — Discord bot-token wizard; the card prefers live `IDiscordBotManager` truth over the Platform row

## Coming-Soon Cards
- **TikTok:** `SelectTikTokAsync` never opens the wizard; it sets `StatusMessage = "TikTok integration is coming soon — chat is not available yet."` There is no TikTok chat pipeline (see `docs/ui/chat-hub.md`).
- **Facebook / Rumble:** no select commands at all (issue #131) — the Platforms and Settings cards are disabled Coming Soon cards; no wizard, no connect, no Platform-row loading. `IsFacebookConnected`/`IsRumbleConnected` stay false for the cards' status rows.

## Callbacks
- `Func<Task>? _onPlatformConnectionChanged`
- `Func<Task>? _onNavigateToPlatforms`
- `Action? _onOpenDiscordSetup` — opens the Discord wizard as its own full-window page
- `Func<Task>? _navigateHomeCallback`

## All Files
| File | Description |
|------|-------------|
| `src/VyralBot.UI/ViewModels/PlatformsViewModel.cs` | Platforms ViewModel (2129 lines) |
| `src/VyralBot.UI/Views/PlatformsView.xaml(.cs)` | Platforms page view |
