# Profile System

## Overview
File-based profile management with portable storage. Each profile has its own SQLite database, credentials, and settings. Profile data is stored at `{projectRoot}/appdata/profiles/` for portability (not %AppData%).

## Source Files

### IProfileService Interface
- **File:** `src/VyralBot.Core/Services/Profiles/IProfileService.cs`
- **Namespace:** `VyralBot.Core.Services.Profiles`

### ProfileService Implementation
- **File:** `src/VyralBot.Core/Services/Profiles/ProfileService.cs` (~418 lines)
- **Namespace:** `VyralBot.Core.Services.Profiles`
- **Class:** `ProfileService : IProfileService`
- **Constructor params:** `ILogger<ProfileService>`, `IEventBus?` (optional)
- **Storage paths:**
  - `_profilesRootPath` = `{projectRoot}/appdata/profiles/`
  - `_currentProfilePath` = `{projectRoot}/appdata/current_profile.txt`
  - Navigates up 6 levels from `AppDomain.CurrentDomain.BaseDirectory` to find project root
- **Public methods:**
  - `GetCurrentProfileName()` — sync, reads `current_profile.txt`
  - `GetCurrentProfileAsync()` — loads `profile.json`, creates default if missing; a contained name that is invalid or differs from the current-profile directory is refused and regenerated from the directory name (issue #167)
  - `GetProfilesAsync()` — enumerates profile directories
  - `CreateProfileAsync(string name, string? displayName, string? pinCode)` — validates alphanumeric name, creates directory + profile.json, auto-sets as current if first profile
  - `SwitchProfileAsync(string name, string? pinCode)` — validates PIN (SHA256 hash), writes to `current_profile.txt`, synchronously drops profile-scoped caches (`IProfileSwitchCacheRegistry`, issue #389), publishes `ProfileSwitchedEvent` via EventBus
  - `DeleteProfileAsync(string name)` — recursive directory delete; when the deleted profile was the current one, clears current, synchronously drops profile-scoped caches (`IProfileSwitchCacheRegistry.InvalidateAll()`, issue #457 — mirroring `SwitchProfileAsync`, since the queued bus handler can lag/drop while `ProfileAwareDataService` already serves the no-profile context), then publishes `ProfileSwitchedEvent` with `NewProfileName = string.Empty`
  - `GetProfileDataPath(string name)` → `profiles/{name}/data/`
  - `GetProfileCredentialsPath(string name)` → `profiles/{name}/`
  - `ValidatePinAsync(string name, string pin)` — SHA256 hash comparison
  - `UpdateProfilePinAsync(string name, string? oldPin, string? newPin)`
  - `UpdateProfileAsync(Profile profile)` — saves profile.json
  - `ExportProfileAsync(string name, string exportPath)` — exports profile to ZIP
  - `ImportProfileAsync(string importPath)` — imports profile from ZIP; refuses up front (nothing extracted) entries escaping the profile dir, duplicate destinations, file/directory prefix conflicts, all-dot/space segments, and ADS colons (issues #88/#125/#167 — see `docs/services/profile-service.md`)

### Profile Model
- **File:** `src/VyralBot.Core/Models/Profile.cs`
- **Namespace:** `VyralBot.Core.Models`
- **Properties:**
  - `required string Name`
  - `string? DisplayName`
  - `string? Description`
  - `string? PinCode` (SHA256 hashed)
  - `Dictionary<string, string> Settings`

### ProfileAwareDataService
- **File:** `src/VyralBot.UI/Services/ProfileAwareDataService.cs` (~195 lines)
- **Namespace:** `VyralBot.UI.Services`
- **Class:** `ProfileAwareDataService : IDataService`
- **Constructor params:** `IProfileService`, `ILogger<DapperDataService>`
- **Pattern:** Delegation wrapper for IDataService
- **`GetCurrentService()`** — checks if current profile changed, creates new `DapperDataService` pointing at `profiles/{name}/data/vyralbot.db`
- **`ClearConnection()`** — nulls current service, calls `SqliteConnection.ClearAllPools()`, forces GC
- **All IDataService methods** delegate to `GetCurrentService()` result

### Profile Events
- **File:** `src/VyralBot.Core/Services/EventBus/ProfileSwitchedEvent.cs`
- **Events:**
  - `record ProfileSwitchedEvent : EventBase` — `OldProfileName`, `NewProfileName` (published on profile switch)

### Profile Settings UI
- **SettingsViewModel** manages profile CRUD in `src/VyralBot.UI/ViewModels/SettingsViewModel.cs`
  - Constructor: `ILogger<SettingsViewModel>`, `IProfileService`, `IDataService`, `WebServerSettingsViewModel`, `VariablesViewModel`
  - Observable properties: `Profiles`, `CurrentProfile`, `AutoLogin`, `ShowDeleteConfirmation`, `ShowChangePinDialog`, `ShowCreateProfileDialog`, `ShowSwitchProfileDialog`, and related PIN/name fields
  - Exposes `WebServerSettingsViewModel` and `VariablesViewModel` as sub-VMs

## Storage Layout
```
{projectRoot}/
  appdata/
    current_profile.txt          ← Contains current profile name
    profiles/
      {ProfileName}/
        profile.json             ← Profile metadata (name, display, pin hash, settings)
        data/
          vyralbot.db            ← SQLite database (per-profile)
        (credential files)       ← Platform tokens etc.
      {AnotherProfile}/
        profile.json
        data/
          vyralbot.db
```

## Profile Switch Flow (live, no restart)
```
User selects profile → SettingsViewModel.SwitchProfileCommand
  → ProfileService.SwitchProfileAsync(name, pin)
    → ValidatePinAsync (PBKDF2 v2; legacy SHA256 auto-migrates)
    → Write name to current_profile.txt
    → IProfileSwitchCacheRegistry.InvalidateAll() (synchronous cache drops, issue #389)
    → EventBus.PublishAsync(ProfileSwitchedEvent)
      ↓
MainViewModel (subscribed) — DisconnectAllPlatformsAsync:
  stops command timers, workflow triggers (cancels in-flight runs),
  RESTREAM ENGINE (old profile's destinations must not keep streaming),
  Twitch/Kick/YouTube/Discord + all Discord bots
  → disposes Platforms/Chat/Settings VMs+scopes → OnProfileLoadedAsync()
    (reloads settings, reconnects the new profile's platforms)
Profile-scoped cache invalidation (primarily the synchronous registry
above; the ProfileSwitchedEvent subscriptions remain belt-and-braces):
  ChatEventSettingsService (non-blocking generation-guarded clear:
  O(1) swap clear + deferred clear for in-flight/starting loads,
  issues #395/#413/#421), CurrencyService (settings + unified-target caches,
  generation-guarded fills, issue #395), WatchtimeService (activity
  stamps), StreamEffectsConfigService (provider TTL cache),
  SoundService (re-resolves per-profile sounds directory on the
  registry seam, issue #395)
      ↓
ProfileAwareDataService.GetCurrentService() detects profile change
  → Creates new DapperDataService with new DB path, then publishes the
    (name, service) pair as one volatile snapshot under a lock (issue #434:
    never the new name paired with the previous profile's service)
      ↓
All data operations now use new profile's database
```

## Key Design Decisions
- **Portable storage** at project root (not %AppData%) for easy backup/transfer
- **File-based** profile metadata (profile.json) — not in database
- **Per-profile SQLite databases** for complete data isolation
- **PBKDF2 v2 PIN hashing** (salted, 100k iterations, fixed-time compare; legacy SHA256 migrates on unlock) for profile protection
- **EventBus integration** for profile switch notifications
- **ZIP export** for profile portability — includes credentials (DPAPI-wrapped, machine-bound; UI warns before export). Import is service-level only, no UI.
