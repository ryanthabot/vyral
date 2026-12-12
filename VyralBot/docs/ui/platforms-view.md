# Platforms View

## Overview
XAML view for platform connection management.

## Source Files
- **XAML:** `src/VyralBot.UI/Views/PlatformsView.xaml`
- **Code-behind:** `src/VyralBot.UI/Views/PlatformsView.xaml.cs`
- **DataContext:** `PlatformsViewModel`

## Features
- Platform selection grid (Twitch, Kick, YouTube, Discord, TikTok/Facebook/Rumble Coming Soon, OBS)
- OAuth setup wizard integration (TwitchWebSetupView, KickWebSetupView)
- Connection status display — bound to live state (`*Status` / `Is*Connected` from `PlatformConnectionService.IsPlatformConnected` via `ResolveLiveStatus` in PlatformsViewModel: "Connected", "Configured — not connected", "Error — not connected", "Not connected"); never the DB row alone, and no static permission checklists (issue #97)
- OBS grid card routes to the embedded OBS page (Window `NavigateToObsCommand`); TikTok is Coming Soon with no chat pipeline claim
- Facebook/Rumble grid cards are disabled Coming Soon cards (`IsEnabled="False"`, dimmed, no `Cursor="Hand"`/click binding — same pattern as their Settings cards; issue #131); there are no SelectFacebook/SelectRumble commands
- Connect/disconnect buttons

## All Files
| File | Description |
|------|-------------|
| `src/VyralBot.UI/Views/PlatformsView.xaml` | Platforms view XAML |
| `src/VyralBot.UI/Views/PlatformsView.xaml.cs` | Code-behind |
