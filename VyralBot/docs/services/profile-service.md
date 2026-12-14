# Profile Service

## Overview
File-based profile management with portable storage at `{projectRoot}/appdata/profiles/`. Each profile has its own directory containing profile.json metadata and a data/ subdirectory with a SQLite database.

## Source Files

### IProfileService Interface
- **File:** `src/VyralBot.Core/Services/Profiles/IProfileService.cs`
- **Namespace:** `VyralBot.Core.Services.Profiles`

### ProfileService Implementation
- **File:** `src/VyralBot.Core/Services/Profiles/ProfileService.cs` (~688 lines)
- **Namespace:** `VyralBot.Core.Services.Profiles`
- **Class:** `ProfileService : IProfileService`
- **Constructor:** `ILogger<ProfileService>`, `IEventBus?` (optional), `IProfileSwitchCacheRegistry?` (optional, issue #389)
- **Storage:**
  - `_profilesRootPath` = `{projectRoot}/appdata/profiles/`
  - `_currentProfilePath` = `{projectRoot}/appdata/current_profile.txt`
  - Project root found by navigating up 6 levels from `AppDomain.CurrentDomain.BaseDirectory`
- **Public methods:**
  - `GetCurrentProfileName()` — sync, reads current_profile.txt
  - `GetCurrentProfileAsync()` — loads profile.json, creates default if missing; a contained `Name` that fails the shared name rule or does not match the current-profile directory name (`current_profile.txt`) is refused (logged) rather than adopted, and a fresh profile named for the directory is regenerated instead (issue #167) — so a planted/mismatched profile.json can never redirect later saves into a sibling profile directory
  - `GetProfilesAsync()` — enumerates profile directories; quarantines (skips + logs) any on-disk profile whose contained `profile.json` name fails the shared `^[a-zA-Z0-9_-]+$` rule or does not match its directory name (issue #125), so a planted traversal name is never handed to switch/delete callers
  - `CreateProfileAsync(string name, string? displayName, string? pinCode)` — validates alphanumeric, creates dir + profile.json, auto-sets as current if first
  - `SwitchProfileAsync(string name, string? pinCode)` — refuses names failing the shared name rule with `ArgumentException` before any path is built or `current_profile.txt` written (issue #125), validates PIN (PBKDF2 v2, legacy SHA256 auto-migrated), writes current_profile.txt, synchronously drops profile-scoped caches via `IProfileSwitchCacheRegistry.InvalidateAll()` (issue #389 — before the event publish, because the queued bus handler can lag arbitrarily under saturation while `ProfileAwareDataService` already serves the new profile; see `docs/services/profile-switch-cache-registry.md`), publishes `ProfileSwitchedEvent`. Live mid-session switch: MainViewModel's event handler stops command timers/workflows/restream, disconnects platforms and reloads.
  - `DeleteProfileAsync(string name)` — refuses names failing the shared name rule with `ArgumentException` before the recursive delete, so a poisoned name can never delete outside the profiles root (issue #125); otherwise recursive delete (confirm dialog first; the profile-selector delete path prompts for the profile's PIN when one is set — see `docs/ui/profile-selector.md`. The separate Settings → Profiles delete flow in `SettingsViewModel` does not ask for the PIN). When the deleted profile is the current one, it clears `current_profile.txt` and the cached current profile, then mirrors `SwitchProfileAsync` (issue #457): synchronously drops profile-scoped caches via `IProfileSwitchCacheRegistry.InvalidateAll()` before publishing `ProfileSwitchedEvent` with `OldProfileName` = deleted profile and `NewProfileName = string.Empty` (no successor) — without this, generation-guarded caches kept serving the deleted profile's values until restart/TTL and subscribers never learned the profile went away. Deleting a non-current profile fires neither invalidation nor event.
  - `GetProfileDataPath(string)` → `profiles/{name}/data/`
  - `GetProfileCredentialsPath(string)` → `profiles/{name}/`
  - `ValidatePinAsync(string, string)` — PBKDF2 v2 (`v2.salt.hash`, 100k iterations, fixed-time compare); legacy unsalted SHA256 hashes verified then transparently re-hashed to v2
  - `UpdateProfilePinAsync(string, string?, string?)` — change/remove PIN (requires current PIN; exposed in Settings)
  - `UpdateProfileAsync(Profile)`
  - `ExportProfileAsync(string, string)` → ZIP of the WHOLE profile directory, including the credentials folder. Written via a temp file in the destination directory and moved into place with overwrite, so re-exporting to an existing `.zip` replaces the previous backup instead of throwing (and a failed creation leaves the previous backup intact). Platform tokens in there are DPAPI-wrapped (CurrentUser scope, machine+user bound) — both of the UI export paths (Settings → Profile Management and Data Management, via the shared `ProfileBackupExport` helper since issue #472) show a pre-export warning that imported logins only work on the exporting PC.
  - `ImportProfileAsync(string)` → ZIP import (called by Data Management's "Import Profile Backup" button in Settings → Data Management — see `docs/ui/data-management.md`; refuses with `InvalidOperationException` when a profile with the ZIP's name already exists, and — before any path is built or anything extracted — when the ZIP's `profile.json` name fails the same `^[a-zA-Z0-9_-]+$` rule `CreateProfileAsync` enforces, so import metadata is never trusted as a filesystem path. Hardened for issue #88: the ZIP must contain exactly one entry that normalizes to the root `profile.json` (duplicates and `./`/`sub/../`/case variants are refused) and *every* other `profile.json`-named entry — nested or not — has its contained name validated the same way before extraction, so a valid nested decoy can no longer smuggle an unchecked traversal name into the real top-level `profile.json` for later switch/delete to traverse with; entries resolving outside the profile directory are likewise refused up front. Issue #125: any two entries resolving to the same destination — duplicate payload files under exact, `./`/`x/../`-normalized, Win32 trailing-dot/space, or case variants — are refused up front with `InvalidOperationException` before extraction (no partial profile left on disk; repeated directory entries and legitimate exports are unaffected). The shared name rule is also enforced as a backstop in `GetProfilePath`, so current-profile load, PIN validation, credential/data paths, export and save can never traverse with a poisoned name either. Issue #167: the upfront pass also refuses file-vs-directory prefix conflicts (a file entry `a` plus `a/b.txt`, in either order), segments that are all dots/spaces (`a/.../b.txt`, `...`, ` . ` — Win32 trims them at extraction), and ADS colons anywhere in an entry path (`note.txt:hidden`) — all with `InvalidOperationException` before anything is extracted, instead of failing partway through `ExtractToDirectory` or silently creating alternate data streams. Legitimate exports (one root `profile.json` plus payload files) import unchanged)

### Profile Model
- **File:** `src/VyralBot.Core/Models/Profile.cs`
- **Properties:** `required string Name`, `string? DisplayName`, `string? Description`, `string? PinCode` (PBKDF2 v2 hash), `Dictionary<string, string> Settings`

## Storage Layout
```
{projectRoot}/appdata/
  current_profile.txt
  profiles/
    {name}/
      profile.json
      data/
        vyralbot.db
```

## All Files
| File | Description |
|------|-------------|
| `src/VyralBot.Core/Services/Profiles/IProfileService.cs` | Interface |
| `src/VyralBot.Core/Services/Profiles/ProfileService.cs` | Implementation (688 lines) |
| `src/VyralBot.Core/Services/Profiles/IProfileSwitchCacheRegistry.cs` | Synchronous profile-switch cache invalidation seam (issue #389) |
| `src/VyralBot.Core/Models/Profile.cs` | Profile model |
