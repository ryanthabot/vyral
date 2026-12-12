# OAuth Setup Wizards

## Overview
Browser-based OAuth setup ViewModels and views for platform authentication.

## Base Classes

### BaseOAuthSetupViewModel
- **File:** `src/VyralBot.UI/ViewModels/BaseOAuthSetupViewModel.cs` (~647 lines)
- **Class:** `BaseOAuthSetupViewModel : ViewModelBase` (abstract)
- **Constructor:** `ILogger`, `IDataService`
- **Purpose:** Shared OAuth setup logic with WebView2 integration
- **Secrets policy:** client IDs/secrets, modal inputs (e.g. the ngrok auth
  token) and OAuth callback URLs (they carry the authorization code) are never
  logged — log statements record the outcome only

### BaseWebSetupViewModel
- **File:** `src/VyralBot.UI/ViewModels/BaseWebSetupViewModel.cs` (~233 lines)
- **Class:** `BaseWebSetupViewModel : ViewModelBase` (abstract)
- **Constructor:** `ILogger`
- **Properties:** `_currentStep`, `_showSuccessScreen`
- **Purpose:** Simplified web setup base without WebView2

## Platform-Specific Implementations

### TwitchWebSetupViewModel
- **File:** `src/VyralBot.UI/ViewModels/TwitchWebSetupViewModel.cs` (~750 lines)
- **Class:** `TwitchWebSetupViewModel : ObservableObject` (extends ObservableObject directly)
- **Constructor:** `ILogger`, `TwitchOAuthService`, `IDataService`
- **View:** `src/VyralBot.UI/Views/TwitchWebSetupView.xaml(.cs)`

### KickWebSetupViewModel
- **File:** `src/VyralBot.UI/ViewModels/KickWebSetupViewModel.cs` (~1013 lines)
- **Class:** `KickWebSetupViewModel : ObservableObject` (extends ObservableObject directly)
- **Constructor:** `ILogger`, `KickLibOAuthService`, `IDataService`, `IKickService`
- **View:** `src/VyralBot.UI/Views/KickWebSetupView.xaml(.cs)`

### DiscordWebSetupViewModel
- **File:** `src/VyralBot.UI/ViewModels/DiscordWebSetupViewModel.cs` (~600 lines)
- **Class:** `DiscordWebSetupViewModel : ViewModelBase` (does NOT derive from
  `BaseOAuthSetupViewModel`)
- **Constructor:** `ILogger`, `IDataService`, `IDiscordService`
- **View:** `src/VyralBot.UI/Views/DiscordWebSetupView.xaml(.cs)`
- **Flow:** bot-token, not OAuth authorization-code — the user creates a Discord
  application, copies its bot token, invites the bot (Administrator permission)
  to a server, and connects with `IDiscordService`; the WebView2/step/modal
  surface mirrors the base class so PlatformsView can host it
  (`DiscordWebSetupViewModel.cs:13-19`)
- **Credential storage:** the token is held in memory and masked in the UI.
  `CompleteSetupAsync` refuses to persist unless a token was entered and
  validated, then upserts the `Discord` platform row via
  `IDataService.SavePlatformAsync` with `Status = "Connected"`,
  `AccessToken = <bot token>`,
  `ClientId = <application id derived from the token's first segment>`,
  `Username = <connected bot username>`, `LastError = null`,
  `ConnectedAt`/`UpdatedAt = UtcNow` (`:436-444`). Token values are never
  logged (the log records derived yes/no only, `:253`).

### YouTubeWebSetupViewModel
- **File:** `src/VyralBot.UI/ViewModels/YouTubeWebSetupViewModel.cs` (~1029 lines)
- **Class:** `YouTubeWebSetupViewModel : ObservableObject` (extends ObservableObject directly)
- **Constructor:** `ILogger`, `IDataService`
- **View:** `src/VyralBot.UI/Views/YouTubeWebSetupView.xaml(.cs)`
- **Credential storage:** two saves to the per-profile `Platforms` table via
  `IDataService.SavePlatformAsync`. At Step 2→3 (`ContinueFromStep2Async`) the
  entered Google client id/secret (and Google project id as `ChannelId`) are
  upserted — a new row gets `Status = "Configuring"` (`:467-486`). After the
  OAuth callback, `FinishSetupAutomaticallyAsync` saves `AccessToken`,
  `RefreshToken`, `Username`, `ClientId`, `ClientSecret`, `ChannelId`,
  `TokenExpiresAt = UtcNow + 1h`, `Status = "Connected"`, and
  `ConnectedAt`/`UpdatedAt` (`:743-754`). `ClientSecret` is DPAPI-protected at
  rest by the data layer (`DapperDataService.SavePlatformAsync`); credential
  values themselves are never logged.

### TikTokWebSetupViewModel
- **File:** `src/VyralBot.UI/ViewModels/TikTokWebSetupViewModel.cs` (~757 lines)
- **Class:** `TikTokWebSetupViewModel : ObservableObject` (extends ObservableObject
  directly; no TikTok OAuth service — the field is a commented-out TODO, `:18`)
- **Constructor:** `ILogger`, `IDataService`
- **View:** `src/VyralBot.UI/Views/TikTokWebSetupView.xaml(.cs)`
- **Status — coming soon, authorization blocked:** `StreamConnectSupported` is
  hardcoded `false` (`:32`). `AuthorizeOAuthAsync` refuses immediately with
  OAuthStatus "TikTok stream connect is coming soon" (`:320-321`), and
  `SubmitCallbackUrlAsync` does the same for the manual callback (`:410-411`);
  the callback handler always returns null (`:439`), so no authorization can
  complete. Nothing here implies working TikTok auth or chat.
- **Credential storage as-is:** the Step 2 credential save is a TODO stub
  (`await Task.CompletedTask /* TODO: TikTok credential save */`, `:300`) —
  entered client id/secret live only in memory (`_savedClientId` /
  `_savedClientSecret`) and are not persisted there. The only
  `SavePlatformAsync` (`FinishSetupAutomaticallyAsync`, `:501`) writes whatever
  tokens are in memory with `Status = "Coming Soon"` (explicitly not
  "Connected", `:495-497`), `TokenExpiresAt = null`, and token fields still
  marked `/* TODO: Encrypt */` (`:490-491`).

### GoogleDemoSetupViewModel
- **File:** `src/VyralBot.UI/ViewModels/GoogleDemoSetupViewModel.cs` (~126 lines)
- **Class:** `GoogleDemoSetupViewModel : BaseOAuthSetupViewModel`
- **View:** `src/VyralBot.UI/Views/GoogleDemoSetupView.xaml(.cs)`
- **Demo safety:** credentials are kept in process-scoped environment variables
  (session memory only, never persisted); the OAuth callback returns dummy
  tokens only and rejects callbacks without an authorization code (truthful
  error path); scopes are read-only identity (`openid email profile`)

### NgrokSetupWizardViewModel
- **File:** `src/VyralBot.UI/ViewModels/NgrokSetupWizardViewModel.cs` (~484 lines)
- **Class:** `NgrokSetupWizardViewModel : BaseOAuthSetupViewModel`
- **View:** `src/VyralBot.UI/Views/NgrokSetupWizardView.xaml(.cs)`
- **Token persistence:** the auth token is saved to `ngrok_credentials.json` in
  the profile credentials folder via `NgrokService.SaveAuthTokenAsync` and is
  restored on wizard open / `LoadCredentialsAsync` via `NgrokService.LoadAuthTokenAsync`
  (masked in UI and logs — never logged in clear). The token is NOT passed to
  `ngrok config add-authtoken` — that would expose it on a machine-readable
  command line; `NgrokService.StartTunnelAsync` passes `--authtoken` instead.
- **Token entry:** masked PasswordBox in the modal (code-behind feeds
  `ModalInput`, clears the box when the modal closes).
- **Process handling:** all external processes (store deep link, `ngrok version`
  check) go through `IProcessManager` — no raw `Process.Start` in the wizard.
  The version check uses the shared `NgrokVersionProbe` helper
  (VyralBot.Core `ProcessManagement`, issue #152) — the same single probe
  implementation `NgrokService` and the web-server settings page use.
- **Test lifecycle:** the Step 4 test captures whether the web server / ngrok
  tunnel were already running and only stops what it started itself, so a live
  webhook tunnel is never torn down by the wizard. Distinct error states for
  "not installed" vs "port in use" vs "bad token"; public URL has a copy button.

### GenericWebSetupView
- **View:** `src/VyralBot.UI/Views/GenericWebSetupView.xaml(.cs)`
- **Purpose:** Shared web setup UI template

## All Files
| File | Description |
|------|-------------|
| `src/VyralBot.UI/ViewModels/BaseOAuthSetupViewModel.cs` | Abstract base with WebView2 (647 lines) |
| `src/VyralBot.UI/ViewModels/BaseWebSetupViewModel.cs` | Simplified web setup base (233 lines) |
| `src/VyralBot.UI/ViewModels/TwitchWebSetupViewModel.cs` | Twitch OAuth setup (750 lines) |
| `src/VyralBot.UI/ViewModels/KickWebSetupViewModel.cs` | Kick OAuth setup (1013 lines) |
| `src/VyralBot.UI/ViewModels/DiscordWebSetupViewModel.cs` | Discord bot-token setup (600 lines) |
| `src/VyralBot.UI/Views/DiscordWebSetupView.xaml(.cs)` | Discord setup view |
| `src/VyralBot.UI/ViewModels/YouTubeWebSetupViewModel.cs` | YouTube OAuth setup (1029 lines) |
| `src/VyralBot.UI/Views/YouTubeWebSetupView.xaml(.cs)` | YouTube setup view |
| `src/VyralBot.UI/ViewModels/TikTokWebSetupViewModel.cs` | TikTok setup wizard — coming soon, authorization blocked (757 lines) |
| `src/VyralBot.UI/Views/TikTokWebSetupView.xaml(.cs)` | TikTok setup view |
| `src/VyralBot.UI/ViewModels/GoogleDemoSetupViewModel.cs` | Google demo setup (126 lines) |
| `src/VyralBot.UI/ViewModels/NgrokSetupWizardViewModel.cs` | Ngrok wizard (484 lines) |
