# Platform Management

## Overview
Multi-platform configuration and connection management. The Platform entity stores credentials, connection state, and per-platform settings. **Live today:** Twitch, Kick, YouTube and Discord. **Coming Soon (not usable):** TikTok, Facebook Gaming and Rumble — their cards/flags exist, but no chat pipeline reads them (mirrors the TikTok wording in `docs/ui/chat-hub.md`). PlatformsViewModel provides the UI for connecting/disconnecting platforms. Its per-VM doc lives in `docs/ui/platforms-viewmodel.md` (kept in sync with this page).

## Source Files

### Platform Entity
- **File:** `src/VyralBot.Data/Entities/Platform.cs` (147 lines)
- **Namespace:** `VyralBot.Data.Entities`
- **Properties:**
  - `Guid Id`
  - `string Name` (required) — platform identifier (e.g., "Twitch", "Kick")
  - `bool Enabled` (default `true`)
  - `string? AccessToken`, `string? RefreshToken`, `DateTime? TokenExpiresAt`
  - `string? Username`, `string? UserId`
  - `string? ChannelId`, `string? ChatroomId` (Kick-specific)
  - `string? ClientId`, `string? ClientSecret`
  - `string Status` (default `"Disconnected"`), `string? LastError`, `DateTime? ConnectedAt`
  - Per-platform chat/auto-start flags (all `bool`, default `false`; the auto-start property is `*ChatAutoStart`, not `*AutoStart`):
    - `bool KickChatEnabled`, `bool KickChatAutoStart`
    - `bool TwitchChatEnabled`, `bool TwitchChatAutoStart`
    - `bool YoutubeChatEnabled`, `bool YoutubeChatAutoStart`
    - `bool TiktokChatEnabled`, `bool TiktokChatAutoStart` — Coming Soon, inert (no TikTok pipeline; startup settings never persist/read the auto-start flag)
    - `bool DiscordChatEnabled`, `bool DiscordChatAutoStart`
    - `bool FacebookChatEnabled`, `bool FacebookChatAutoStart` — Coming Soon, inert
    - `bool RumbleChatEnabled`, `bool RumbleChatAutoStart` — Coming Soon, inert
  - `DateTime CreatedAt`, `DateTime UpdatedAt`

### PlatformsViewModel
- **File:** `src/VyralBot.UI/ViewModels/PlatformsViewModel.cs` (~2129 lines)
- **Namespace:** `VyralBot.UI.ViewModels`
- **Class:** `PlatformsViewModel : ViewModelBase` (DI singleton, `App.xaml.cs`)
- **Constructor params (16, in order):**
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
  - `PlatformConnectionService`
- **Observable properties:**
  - Twitch: `string TwitchStatus`, `bool IsTwitchConnected`, `string TwitchChannel`, `string TwitchUsername`
  - Kick: `string KickStatus`, `bool IsKickConnected`, `string KickUsername`
  - YouTube: `string YoutubeStatus`, `bool IsYouTubeConnected`, `string YoutubeUsername`, `Platform? YouTubePlatformRow`
  - TikTok: `string TiktokStatus`, `bool IsTikTokConnected`, `string TiktokUsername` (status reflects the stored row; connect is Coming Soon)
  - Discord: `string DiscordStatus`, `bool IsDiscordConnected`, `string DiscordUsername`
  - Facebook/Rumble coming-soon stubs: `bool IsFacebookConnected`, `bool IsRumbleConnected` (always false — disabled Coming Soon cards, #131)
  - Connection/setup visibility: `bool ShowTwitchConnection`, `bool ShowKickConnection`, `bool ShowYouTubeConnection`, `bool ShowTikTokConnection`, `bool ShowDiscordConnection`; `bool ShowPlatformSelection`, `bool ShowTwitchSetup`, `bool ShowKickSetup`, `bool ShowYouTubeSetup`, `bool ShowTikTokSetup`, `bool ShowDiscordSetup`
  - Shared: `string StatusMessage`, `bool IsConnecting`, `bool NeedsSetup`, `bool IsConfigured`
- **Exposed sub-ViewModels:**
  - `TwitchWebSetupViewModel WebSetupViewModel`
  - `KickWebSetupViewModel KickWebSetupViewModel`
  - `YouTubeWebSetupViewModel YouTubeWebSetupViewModel`
  - `TikTokWebSetupViewModel TikTokWebSetupViewModel`
  - `DiscordWebSetupViewModel DiscordWebSetupViewModel`
- **Callbacks:** `Func<Task>? _onPlatformConnectionChanged`, `Func<Task>? _onNavigateToPlatforms`, `Action? _onOpenDiscordSetup` (opens the Discord wizard as its own full-window page), `Func<Task>? _navigateHomeCallback`

### Platform Events
- **File:** `src/VyralBot.Core/Services/EventBus/ProfileSwitchedEvent.cs`
- `record PlatformChatRoutingChangedEvent : EventBase` — `string Platform`, `bool Enabled`
- `record PlatformConnectionChangedEvent : EventBase` — `string Platform`, `bool Connected`, `string? Channel`, `string? BotUsername`

### Data Operations
- **IDataService** methods for platforms (in `src/VyralBot.Data/IDataService.cs`):
  - `Task<IEnumerable<Platform>> GetPlatformsAsync()`
  - `Task<Platform?> GetPlatformByNameAsync(string name)`
  - `Task<Platform?> GetPlatformByIdAsync(Guid id)`
  - `Task SavePlatformAsync(Platform platform)`
  - `Task DeletePlatformAsync(Guid id)`

## Platform Connection Flow
```
PlatformsViewModel
  ├── Show platform selection (Twitch / Kick / YouTube / Discord live;
  │   TikTok / Facebook / Rumble cards are Coming Soon stubs)
  │
  ├── Twitch Setup:
  │   └── TwitchWebSetupViewModel → TwitchOAuthService (PKCE)
  │     → Save tokens to Platform entity
  │     → ITwitchService.ConnectAsync(botUsername, accessToken, refreshToken, channel)
  │       → LightweightTwitchIrc connects to IRC
  │       → TwitchEventSubService connects via WebSocket
  │
  ├── Kick Setup:
  │   └── KickWebSetupViewModel → KickLibOAuthService (PKCE)
  │     → Save tokens to Platform entity
  │     → IKickService.ConnectAsync(username, accessToken, refreshToken, username, broadcasterUserId)
  │       → KickLib client connects via WebSocket
  │
  ├── YouTube Setup:
  │   └── YouTubeWebSetupViewModel (browser OAuth)
  │     → OnYouTubeSetupCompleted loads the Platform row and auto-connects
  │       IYouTubeService.ConnectAsync(username, accessToken, refreshToken, username)
  │       (skipped if already connected, to avoid a duplicate poll loop)
  │
  ├── Discord Setup:
  │   └── SelectDiscordAsync opens the wizard as its own page via
  │       _onOpenDiscordSetup (falls back to inline ShowDiscordSetup)
  │     → OnDiscordSetupCompleted / LoadDiscordPlatformAsync prefers LIVE
  │       truth from IDiscordBotManager (a connected managed bot) over the
  │       Platform row, and only auto-connects IDiscordService.ConnectAsync(token)
  │       from the row when no managed bot is connected
  │
  ├── TikTok (Coming Soon): SelectTikTokAsync does NOT open the
  │   TikTokWebSetup wizard — it logs and sets StatusMessage
  │   "TikTok integration is coming soon — chat is not available yet."
  │   (TikTokWebSetupViewModel.FinishSetupAutomaticallyAsync still saves a
  │   Platform row with Status = "Coming Soon", never "Connected".)
  │
  └── Facebook / Rumble (Coming Soon): disabled cards only —
      no select commands at all (#131); no setup wizard, no connect,
      no Platform-row loading; IsFacebookConnected/IsRumbleConnected
      stay false for the cards' status rows.
```

## Key Design Decisions
- **Single Platform entity** stores all platform configs (one row per platform name)
- **Per-platform chat enable/auto-start flags** on the Platform entity itself (`*ChatEnabled` / `*ChatAutoStart`); TikTok, Facebook and Rumble flags are stored but inert until those pipelines ship
- **OAuth handled by dedicated services** (TwitchOAuthService, KickLibOAuthService, and the YouTube/Discord web-setup ViewModels) not the Platform entity
- **Web setup ViewModels** (TwitchWebSetupViewModel, KickWebSetupViewModel, YouTubeWebSetupViewModel, TikTokWebSetupViewModel, DiscordWebSetupViewModel) manage browser-based OAuth flows; the TikTok wizard is currently unreachable from the platform card
- **EventBus notifications** for connection state changes via PlatformConnectionChangedEvent
- **Discord live truth wins:** the Discord card resolves from `IDiscordBotManager` when a managed bot is connected (and refreshes on `BotsChanged`), falling back to the Platform row token only when no managed bot is live
- **Live status resolution:** `Is*Connected`/`*Status` come from live service state first (`ResolveLiveStatus` over `PlatformConnectionService`); saved credentials without a live service show "Configured — not connected" and open the connection card (Reconnect) instead of the setup wizard
