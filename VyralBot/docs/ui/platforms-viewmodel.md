# Platforms ViewModel

## Overview
Manages platform connection UI for Twitch and Kick. Handles OAuth setup flows and connection/disconnection.

## Source File
- **File:** `src/VyralBot.UI/ViewModels/PlatformsViewModel.cs` (~1126 lines)
- **Namespace:** `VyralBot.UI.ViewModels`
- **Class:** `PlatformsViewModel : ViewModelBase`

## Constructor Dependencies
- `ILogger<PlatformsViewModel>`
- `IDataService`
- `ITwitchService`
- `TwitchOAuthService`
- `TwitchWebSetupViewModel`
- `IKickService`
- `KickLibOAuthService`
- `KickWebSetupViewModel`
- `IProfileService`
- `PlatformConnectionService` (live connected/configured resolution — see `ResolveLiveStatus`)

## Observable Properties
- `string TwitchStatus`, `bool IsTwitchConnected`, `string TwitchChannel`, `string TwitchUsername`
- `string KickStatus`, `bool IsKickConnected`, `string KickUsername`
- `bool ShowTwitchConnection`, `bool ShowKickConnection`
- `string StatusMessage`, `bool IsConnecting`, `bool NeedsSetup`, `bool IsConfigured`
- `bool ShowPlatformSelection`, `bool ShowTwitchSetup`, `bool ShowKickSetup`
- Status semantics (issue #97): `Is*Connected`/`*Status` come from live service state first (`ResolveLiveStatus`); credentials without a live service show "Configured — not connected" and open the connection card (Reconnect) instead of the setup wizard. TikTok is always not-connected/"Coming Soon" — no pipeline exists. Facebook/Rumble have no select commands at all — their cards are disabled Coming Soon (issue #131); `IsFacebookConnected`/`IsRumbleConnected` stay false.

## Exposed Sub-ViewModels
- `TwitchWebSetupViewModel WebSetupViewModel` — Twitch OAuth browser flow
- `KickWebSetupViewModel KickWebSetupViewModel` — Kick OAuth browser flow

## Callbacks
- `Func<Task>? _onPlatformConnectionChanged`
- `Func<Task>? _onNavigateToPlatforms`

## All Files
| File | Description |
|------|-------------|
| `src/VyralBot.UI/ViewModels/PlatformsViewModel.cs` | Platforms ViewModel (1126 lines) |
