using Microsoft.Extensions.Logging;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VyralBot.Core.Models;
using VyralBot.Core.Services.EventBus;

namespace VyralBot.Core.Services.Profiles;

/// <summary>
/// Manages user profiles with isolated settings, credentials, and data.
/// </summary>
public class ProfileService : IProfileService
{
    private const int PinIterations = 100_000;
    private const int PinSaltSizeBytes = 16;
    private const int PinKeySizeBytes = 32;

    private readonly ILogger<ProfileService> _logger;
    private readonly IEventBus? _eventBus;
    private readonly IProfileSwitchCacheRegistry? _switchCacheRegistry;
    private readonly string _profilesRootPath;
    private readonly string _currentProfilePath;
    private Profile? _currentProfile;

    public ProfileService(ILogger<ProfileService> logger, IEventBus? eventBus = null,
        IProfileSwitchCacheRegistry? switchCacheRegistry = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _eventBus = eventBus;
        _switchCacheRegistry = switchCacheRegistry;

        // Deterministic data root: %LOCALAPPDATA%\VyralBot (AppDataRoot.GetRoot) —
        // stable regardless of where the exe sits. The old fixed-walk heuristic
        // produced a different (sometimes uncreatable — e.g. C:\Users\appdata)
        // location for every install depth and crashed first launch elsewhere.
        var portableDataPath = AppDataRoot.GetRoot();
        AppDataRoot.MigrateLegacyData(_logger, portableDataPath);

        _profilesRootPath = Path.Combine(portableDataPath, "profiles");
        _currentProfilePath = Path.Combine(portableDataPath, "current_profile.txt");

        // Ensure profiles directory exists
        Directory.CreateDirectory(_profilesRootPath);

        _logger.LogInformation("ProfileService using portable storage: {Path}", portableDataPath);
    }

    /// <summary>
    /// Gets the current profile name synchronously for DI initialization.
    /// Returns null if no profile is set (first run).
    /// </summary>
    public string? GetCurrentProfileName()
    {
        if (_currentProfile != null)
            return _currentProfile.Name;
            
        // Read current profile name from file
        if (File.Exists(_currentProfilePath))
        {
            var profileName = File.ReadAllText(_currentProfilePath).Trim();
            _logger.LogInformation("Current profile from file: {ProfileName}", profileName);
            return profileName;
        }
        
        // First launch - no profile exists
        _logger.LogInformation("No current profile found - first run detected");
        return null;
    }
    
    public async Task<Profile> GetCurrentProfileAsync()
    {
        if (_currentProfile != null)
            return _currentProfile;

        var profileName = GetCurrentProfileName();
        
        // If no profile name exists (first run), return null
        if (string.IsNullOrEmpty(profileName))
        {
            _logger.LogWarning("No current profile - first run detected");
            return null!;
        }

        // Load profile metadata
        var profilePath = GetProfilePath(profileName);
        var profileJsonPath = Path.Combine(profilePath, "profile.json");

        Profile? loadedProfile = null;
        if (File.Exists(profileJsonPath))
        {
            var json = await File.ReadAllTextAsync(profileJsonPath);
            loadedProfile = JsonSerializer.Deserialize<Profile>(json) ?? throw new InvalidOperationException("Failed to deserialize profile");

            // Issue #167: never adopt the contained name unchecked. The
            // directory (selected by current_profile.txt) is the identity the
            // rest of the app resolves paths from; a valid-but-mismatched
            // Name ("bob" inside alice/) would become _currentProfile and
            // later saves keyed by that Name would write into the sibling
            // "bob" directory, while an invalid traversal Name would be
            // cached before SaveProfileAsync's backstop throws. Same rule
            // GetProfilesAsync enforces: valid name, equal to the directory
            // name. Anything else is refused and falls back to a regenerated
            // profile named for the directory (the missing-file branch below).
            if (!IsValidProfileName(loadedProfile.Name)
                || !string.Equals(loadedProfile.Name, profileName, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "Refusing on-disk current profile in {Path}: contained name '{ProfileName}' is invalid or does not match the current profile directory '{ExpectedName}'; falling back to a profile named for the directory",
                    profilePath, loadedProfile.Name, profileName);
                loadedProfile = null;
            }
        }

        if (loadedProfile != null)
        {
            _currentProfile = loadedProfile;
        }
        else
        {
            // Create new profile (profile.json missing, or refused above)
            _currentProfile = new Profile
            {
                Name = profileName,
                DisplayName = profileName,
                CreatedAt = DateTime.UtcNow,
                LastUsedAt = DateTime.UtcNow
            };

            // Ensure profile directory exists
            Directory.CreateDirectory(profilePath);
            
            // Save profile metadata
            await SaveProfileAsync(_currentProfile);
            
            _logger.LogInformation("Created new profile: {ProfileName}", profileName);
        }

        // Update last used time
        _currentProfile.LastUsedAt = DateTime.UtcNow;
        await SaveProfileAsync(_currentProfile);

        return _currentProfile;
    }

    public async Task<IEnumerable<Profile>> GetProfilesAsync()
    {
        var profiles = new List<Profile>();

        if (!Directory.Exists(_profilesRootPath))
            return profiles;

        var profileDirs = Directory.GetDirectories(_profilesRootPath);

        foreach (var dir in profileDirs)
        {
            var profileJsonPath = Path.Combine(dir, "profile.json");

            if (File.Exists(profileJsonPath))
            {
                try
                {
                    var json = await File.ReadAllTextAsync(profileJsonPath);
                    var profile = JsonSerializer.Deserialize<Profile>(json);
                    if (profile == null)
                        continue;

                    // Issue #125: never trust the on-disk name. Import validates
                    // ZIP names (#88/#103), but a profile.json planted directly
                    // on disk can carry a traversal Name (e.g. "../victim") that
                    // switch/delete would later use as a filesystem path. A
                    // legitimate profile always has Name == its directory name
                    // and passes the same rule CreateProfileAsync enforces;
                    // anything else is quarantined (skipped, logged) here.
                    var dirName = Path.GetFileName(dir);
                    if (!IsValidProfileName(profile.Name)
                        || !string.Equals(profile.Name, dirName, StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogWarning(
                            "Skipping on-disk profile in {Path}: contained name '{ProfileName}' is invalid or does not match its directory",
                            dir, profile.Name);
                        continue;
                    }

                    profiles.Add(profile);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to load profile from {Path}", dir);
                }
            }
        }

        return profiles.OrderByDescending(p => p.LastUsedAt);
    }

    public async Task<Profile> CreateProfileAsync(string name, string? displayName = null, string? pinCode = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Profile name cannot be empty", nameof(name));

        // Validate name (alphanumeric, underscore, hyphen only)
        if (!IsValidProfileName(name))
            throw new ArgumentException("Profile name can only contain letters, numbers, underscores, and hyphens", nameof(name));

        var profilePath = GetProfilePath(name);
        
        if (Directory.Exists(profilePath))
            throw new InvalidOperationException($"Profile '{name}' already exists");

        var profile = new Profile
        {
            Name = name,
            DisplayName = displayName ?? name,
            CreatedAt = DateTime.UtcNow,
            LastUsedAt = DateTime.UtcNow,
            PinCode = string.IsNullOrEmpty(pinCode) ? null : HashPinV2(pinCode)
        };

        Directory.CreateDirectory(profilePath);
        await SaveProfileAsync(profile);

        _logger.LogInformation("Created profile: {ProfileName}", name);
        
        // If this is the first profile (no current profile set), automatically set it as current
        var profiles = await GetProfilesAsync();
        if (profiles.Count() == 1 || !File.Exists(_currentProfilePath))
        {
            await File.WriteAllTextAsync(_currentProfilePath, name);
            _currentProfile = null; // Clear cache
            _logger.LogInformation("Set {ProfileName} as current profile (first profile or no current profile)", name);
        }
        
        return profile;
    }

    public async Task SwitchProfileAsync(string name, string? pinCode = null)
    {
        // Issue #125: refuse traversal names before any path is built or
        // current_profile.txt is written — never switch to a profile whose
        // name escapes the profiles root.
        EnsureValidProfileName(name);

        var oldProfileName = GetCurrentProfileName() ?? "none";
        
        var profilePath = GetProfilePath(name);
        
        if (!Directory.Exists(profilePath))
            throw new InvalidOperationException($"Profile '{name}' does not exist");

        // Validate PIN if required
        if (!await ValidatePinAsync(name, pinCode ?? ""))
            throw new UnauthorizedAccessException("Invalid PIN code");

        // Write new current profile
        await File.WriteAllTextAsync(_currentProfilePath, name);
        
        _logger.LogInformation("Switched from profile '{OldProfile}' to '{NewProfile}'", oldProfileName, name);
        
        // Clear cached current profile to force reload
        _currentProfile = null;

        // Issue #389: drop profile-scoped caches SYNCHRONOUSLY, right
        // after the current_profile.txt rewrite above — from this instant
        // ProfileAwareDataService already serves the new profile's DB, so
        // any cache still holding the previous profile's values is stale
        // on its face. The EventBus publish below only enqueues onto the
        // bounded channel, so under bus saturation (or a DropOldest
        // eviction) the handler-side invalidation could lag arbitrarily
        // past the switch; the subscription remains as belt-and-braces.
        // InvalidateAll never throws (per-callback isolation).
        _switchCacheRegistry?.InvalidateAll();

        // Publish profile switched event
        if (_eventBus != null)
        {
            await _eventBus.PublishAsync(new ProfileSwitchedEvent
            {
                Source = "System",
                OldProfileName = oldProfileName,
                NewProfileName = name
            });
        }
    }

    public async Task DeleteProfileAsync(string name)
    {
        // Issue #125: refuse traversal names before the recursive delete —
        // a poisoned name must never delete outside the profiles root.
        EnsureValidProfileName(name);

        var profilePath = GetProfilePath(name);
        
        if (Directory.Exists(profilePath))
        {
            // Force garbage collection to release any file handles
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            
            // Small delay to ensure file handles are released
            await Task.Delay(100);
            
            try
            {
                Directory.Delete(profilePath, recursive: true);
                _logger.LogInformation("Deleted profile: {ProfileName}", name);
                
                // Check if this was the current profile
                var currentProfileName = GetCurrentProfileName();
                if (currentProfileName == name)
                {
                    // Clear current profile reference
                    if (File.Exists(_currentProfilePath))
                    {
                        File.Delete(_currentProfilePath);
                        _logger.LogInformation("Cleared current_profile.txt after deleting current profile");
                    }
                    _currentProfile = null;

                    // Issue #457: deleting the current profile is a profile
                    // switch to "no profile" — mirror SwitchProfileAsync.
                    // Drop profile-scoped caches SYNCHRONOUSLY, right after
                    // clearing the current profile: from this instant no
                    // profile is active, so any cache still holding the
                    // deleted profile's values is stale on its face, and the
                    // queued EventBus handler below could lag arbitrarily
                    // (or be DropOldest-evicted) while those caches keep
                    // serving the deleted profile until restart/TTL.
                    // InvalidateAll never throws (per-callback isolation).
                    _switchCacheRegistry?.InvalidateAll();

                    // Publish profile switched event (NewProfileName empty =
                    // no successor profile; consumers log + invalidate and
                    // tolerate it — MainViewModel treats Old != New as a
                    // teardown/reload, and cache-only subscribers ignore the
                    // names beyond logging).
                    if (_eventBus != null)
                    {
                        await _eventBus.PublishAsync(new ProfileSwitchedEvent
                        {
                            Source = "System",
                            OldProfileName = name,
                            NewProfileName = string.Empty
                        });
                    }
                }
            }
            catch (IOException ex)
            {
                _logger.LogError(ex, "Failed to delete profile {ProfileName}. Files may be in use.", name);
                throw new InvalidOperationException($"Cannot delete profile '{name}'. Please ensure no other processes are using the profile files.", ex);
            }
        }
    }

    public string GetProfileDataPath(string profileName)
    {
        return Path.Combine(GetProfilePath(profileName), "data");
    }

    public string GetProfileCredentialsPath(string profileName)
    {
        return GetProfilePath(profileName);
    }

    public async Task<bool> ValidatePinAsync(string profileName, string pinCode)
    {
        var profilePath = GetProfilePath(profileName);
        var profileJsonPath = Path.Combine(profilePath, "profile.json");

        _logger.LogInformation("Validating PIN for profile: {ProfileName}", profileName);

        if (!File.Exists(profileJsonPath))
        {
            _logger.LogInformation("No profile.json found - no PIN required");
            return true; // No profile metadata = no PIN
        }

        var json = await File.ReadAllTextAsync(profileJsonPath);
        var profile = JsonSerializer.Deserialize<Profile>(json);

        if (profile?.PinCode == null || string.IsNullOrEmpty(profile.PinCode))
        {
            _logger.LogInformation("Profile has no PIN set - validation passed");
            return true; // No PIN set
        }

        var storedHash = profile.PinCode;

        // v2 format: salted PBKDF2 with a constant-time comparison
        if (storedHash.StartsWith("v2.", StringComparison.Ordinal))
        {
            var isValidV2 = VerifyPinV2(pinCode, storedHash);
            _logger.LogInformation("PIN validation result: {IsValid}", isValidV2);
            return isValidV2;
        }

        // Legacy format: unsalted SHA256. Verify first, then transparently
        // re-hash to v2 on success so old profiles migrate on next unlock.
        var isValid = VerifyPinLegacy(pinCode, storedHash);
        _logger.LogInformation("PIN validation result: {IsValid} (legacy hash, migration pending: {Migrating})",
            isValid, isValid);

        if (isValid)
        {
            try
            {
                profile.PinCode = HashPinV2(pinCode);
                await SaveProfileAsync(profile);
                _logger.LogInformation("Migrated PIN hash to PBKDF2 v2 format for profile: {ProfileName}", profileName);
            }
            catch (Exception ex)
            {
                // Migration is best-effort — validation already succeeded.
                _logger.LogWarning(ex, "Failed to migrate PIN hash to v2 for profile: {ProfileName}", profileName);
            }
        }

        return isValid;
    }

    public async Task UpdateProfilePinAsync(string profileName, string? currentPin, string? newPin)
    {
        var profilePath = GetProfilePath(profileName);
        var profileJsonPath = Path.Combine(profilePath, "profile.json");
        
        if (!File.Exists(profileJsonPath))
            throw new InvalidOperationException($"Profile '{profileName}' does not exist");

        var json = await File.ReadAllTextAsync(profileJsonPath);
        var profile = JsonSerializer.Deserialize<Profile>(json) ?? throw new InvalidOperationException("Failed to deserialize profile");
        
        // Validate current PIN if one exists
        if (!string.IsNullOrEmpty(profile.PinCode))
        {
            var isValid = await ValidatePinAsync(profileName, currentPin ?? "");
            if (!isValid)
                throw new UnauthorizedAccessException("Current PIN is incorrect");
        }
        
        // Update PIN
        profile.PinCode = string.IsNullOrEmpty(newPin) ? null : HashPinV2(newPin);
        
        // Save updated profile
        await SaveProfileAsync(profile);
        
        _logger.LogInformation("Updated PIN for profile: {ProfileName}", profileName);
    }

    public async Task UpdateProfileAsync(Profile profile)
    {
        if (profile == null)
            throw new ArgumentNullException(nameof(profile));

        await SaveProfileAsync(profile);
        
        _logger.LogInformation("Updated profile: {ProfileName}", profile.Name);
    }

    public Task<string> ExportProfileAsync(string profileName, string destinationPath)
    {
        var profilePath = GetProfilePath(profileName);

        if (!Directory.Exists(profilePath))
            throw new InvalidOperationException($"Profile '{profileName}' does not exist");

        // A ".zip" destination is a FILE path — write the archive directly there.
        // Otherwise destinationPath is a directory: generate a timestamped name inside it.
        var zipPath = destinationPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? destinationPath
            : Path.Combine(destinationPath, $"{profileName}_{DateTime.Now:yyyyMMdd_HHmmss}.zip");

        // ZipFile.CreateFromDirectory throws IOException when the destination
        // file already exists, so a re-export to the same chosen path (the
        // SaveFileDialog default, or overwriting an earlier backup) used to
        // fail even though the user confirmed the dialog's overwrite prompt.
        // Create the archive at a temp path in the same directory, then
        // replace the destination — a failed creation leaves any previous
        // backup untouched instead of destroying it.
        var fullZipPath = Path.GetFullPath(zipPath);
        var destinationDirectory = Path.GetDirectoryName(fullZipPath)!;
        Directory.CreateDirectory(destinationDirectory);
        var tempPath = Path.Combine(destinationDirectory,
            $".{Path.GetFileName(fullZipPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            ZipFile.CreateFromDirectory(profilePath, tempPath);
            File.Move(tempPath, fullZipPath, overwrite: true);
        }
        finally
        {
            // Best-effort cleanup: after a successful Move the temp path no
            // longer exists; after a failed create it may be a partial file.
            // Never let cleanup mask the export outcome.
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        _logger.LogInformation("Exported profile {ProfileName} to {ZipPath}", profileName, zipPath);

        return Task.FromResult(zipPath);
    }

    public async Task<Profile> ImportProfileAsync(string zipPath)
    {
        if (!File.Exists(zipPath))
            throw new FileNotFoundException("Profile ZIP file not found", zipPath);

        using var archive = ZipFile.OpenRead(zipPath);

        // Normalize every entry path up front (issue #88). The pre-#88 code
        // validated only the FIRST entry whose file name was "profile.json"
        // (ZipArchiveEntry.Name strips directories), so a crafted ZIP could
        // put a valid nested decoy (sub/profile.json) first and an unchecked
        // poisoned root profile.json second; the poisoned Name then landed
        // on disk unchecked and later switch/delete calls traversed with it.
        // Now: exactly one entry may normalize to the root profile.json,
        // every other profile.json-named entry (nested, duplicate, or
        // case/normalization variants) must also carry a valid name, and no
        // entry may escape the destination — all checked before extraction.
        var normalizedEntries = new List<(ZipArchiveEntry Entry, List<string> Segments)>();
        // Issue #125: duplicate destinations are refused up front, before
        // anything is extracted. Duplicate payload entries otherwise collide
        // mid-ExtractToDirectory (IOException) leaving a partial profile on
        // disk. Destination identity is the normalized segment list,
        // Win32-trimmed (trailing dots/spaces) and case-insensitive, so
        // "data/note.txt", "./data/note.txt", "x/../data/note.txt" and
        // "DATA/NOTE.TXT" all count as the same destination. Directory
        // entries (empty Name) may repeat, but never collide with a file.
        var fileDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dirDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Issue #167: proper-ancestor keys of every earlier destination, so
        // a later FILE entry can be refused when an earlier entry nests
        // under it (the reverse order is caught via fileDestinations).
        var entryAncestorKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            if (EscapesDestination(entry.FullName))
                throw new InvalidOperationException(
                    $"Invalid profile ZIP - entry '{entry.FullName}' resolves outside the profile directory");
            var segments = NormalizeEntrySegments(entry.FullName);

            // Issue #167: ADS colons ("note.txt:hidden") are refused up
            // front. The colon check in EscapesDestination only covers the
            // drive-letter shape at FullName[1]; anywhere else on Windows
            // ExtractToDirectory would silently create an alternate data
            // stream instead of a file. No legitimate export contains ':'.
            if (segments.Any(s => s.Contains(':')))
                throw new InvalidOperationException(
                    $"Invalid profile ZIP - entry '{entry.FullName}' contains ':' in a path segment (alternate data streams are not allowed)");

            // Issue #167: all-dot/all-space segments ("...", " . ", " ")
            // survive NormalizeEntrySegments as literal segments but Win32
            // trims them to nothing/dots at extraction, failing only
            // mid-ExtractToDirectory after a partial profile is on disk.
            // (Single "." segments already drop out and ".." pops above.)
            if (segments.Any(s => s.TrimEnd(' ', '.').Length == 0))
                throw new InvalidOperationException(
                    $"Invalid profile ZIP - entry '{entry.FullName}' contains a path segment that is all dots/spaces");

            normalizedEntries.Add((entry, segments));

            if (segments.Count == 0)
                continue;
            var trimmedSegments = segments.Select(s => s.TrimEnd(' ', '.')).ToList();
            var destinationKey = string.Join("/", trimmedSegments);
            if (entry.Name.Length == 0)
            {
                if (fileDestinations.Contains(destinationKey))
                    throw new InvalidOperationException(
                        $"Invalid profile ZIP - duplicate entry '{entry.FullName}' resolves to the same destination as an earlier entry");
                dirDestinations.Add(destinationKey);
            }
            else
            {
                if (fileDestinations.Contains(destinationKey) || dirDestinations.Contains(destinationKey))
                    throw new InvalidOperationException(
                        $"Invalid profile ZIP - duplicate entry '{entry.FullName}' resolves to the same destination as an earlier entry");
                fileDestinations.Add(destinationKey);
            }

            // Issue #167: file-vs-directory prefix conflicts ("a" plus
            // "a/b.txt") never collide as equal destinations, so they
            // previously died partway through ExtractToDirectory leaving a
            // partial profile. Refuse both orders up front: an earlier
            // file as a proper ancestor of this entry, or this file entry
            // as a proper ancestor of an earlier entry. A directory entry
            // ancestor of a later file ("data/" + "data/note.txt") and
            // repeated directory entries remain legitimate.
            var ancestorKeys = new List<string>();
            for (var i = 1; i < trimmedSegments.Count; i++)
                ancestorKeys.Add(string.Join("/", trimmedSegments.Take(i)));
            if (ancestorKeys.Any(k => fileDestinations.Contains(k)))
                throw new InvalidOperationException(
                    $"Invalid profile ZIP - entry '{entry.FullName}' conflicts with an earlier file entry (a file cannot also be a directory)");
            if (entry.Name.Length > 0 && entryAncestorKeys.Contains(destinationKey))
                throw new InvalidOperationException(
                    $"Invalid profile ZIP - entry '{entry.FullName}' conflicts with an earlier entry nested under it (a file cannot also be a directory)");
            entryAncestorKeys.UnionWith(ancestorKeys);
        }

        var rootEntries = normalizedEntries
            .Where(e => e.Entry.Name.Length > 0
                        && e.Segments.Count == 1
                        && IsProfileJsonSegment(e.Segments[0]))
            .ToList();
        if (rootEntries.Count == 0)
            throw new InvalidOperationException("Invalid profile ZIP - missing profile.json");
        if (rootEntries.Count > 1)
            throw new InvalidOperationException("Invalid profile ZIP - multiple root profile.json entries");

        // Read & validate the single root profile metadata. Never trust the
        // ZIP's profile name as a filesystem path: apply the same rule
        // CreateProfileAsync enforces before GetProfilePath /
        // ExtractToDirectory, so separators, ".." segments or a rooted name
        // in a crafted backup cannot extract outside the profiles root.
        var profileEntry = rootEntries[0].Entry;
        var profile = await ReadProfileEntryAsync(profileEntry);
        ValidateImportedProfileName(profile.Name, profileEntry.FullName);

        // Every other profile.json-named entry is name-bearing too: validate
        // its contained name before anything is extracted, so a nested or
        // second profile.json can never plant an unchecked traversal name.
        foreach (var (entry, segments) in normalizedEntries)
        {
            if (ReferenceEquals(entry, profileEntry) || entry.Name.Length == 0 || segments.Count == 0)
                continue;
            if (!IsProfileJsonSegment(segments[^1]))
                continue;
            var nestedProfile = await ReadProfileEntryAsync(entry);
            ValidateImportedProfileName(nestedProfile.Name, entry.FullName);
        }

        // Check if profile already exists
        var profilePath = GetProfilePath(profile.Name);
        if (Directory.Exists(profilePath))
            throw new InvalidOperationException($"Profile '{profile.Name}' already exists");

        // Extract ZIP to profile directory
        ZipFile.ExtractToDirectory(zipPath, profilePath);

        _logger.LogInformation("Imported profile: {ProfileName}", profile.Name);

        return profile;
    }

    private static async Task<Profile> ReadProfileEntryAsync(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var reader = new StreamReader(stream);
        var json = await reader.ReadToEndAsync();
        return JsonSerializer.Deserialize<Profile>(json)
            ?? throw new InvalidOperationException("Failed to deserialize profile");
    }

    private static void ValidateImportedProfileName(string? name, string entryPath)
    {
        if (!IsValidProfileName(name))
            throw new InvalidOperationException(
                $"Invalid profile ZIP - profile name '{name}' in entry '{entryPath}' can only contain letters, numbers, underscores, and hyphens");
    }

    /// <summary>
    /// The one profile-name rule (letters, numbers, underscores, hyphens),
    /// shared by create, import, on-disk enumeration, switch and delete.
    /// Anchored with \A/\z so a trailing newline cannot slip past "$".
    /// </summary>
    private static bool IsValidProfileName(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[a-zA-Z0-9_-]+\z");

    private static void EnsureValidProfileName(string? name)
    {
        if (!IsValidProfileName(name))
            throw new ArgumentException(
                $"Invalid profile name '{name}'. Profile name can only contain letters, numbers, underscores, and hyphens",
                nameof(name));
    }

    /// <summary>
    /// Lexically resolves an archive entry path into segments: both '/' and
    /// '\' are separators, "." and empty segments drop out, ".." pops the
    /// previous segment. Lets "./profile.json", "sub/../profile.json" and
    /// "sub\profile.json" be recognized for what they extract to.
    /// </summary>
    private static List<string> NormalizeEntrySegments(string fullName)
    {
        var segments = new List<string>();
        foreach (var part in fullName.Split('/', '\\'))
        {
            if (part.Length == 0 || part == ".")
                continue;
            if (part == "..")
            {
                if (segments.Count > 0)
                    segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(part);
        }
        return segments;
    }

    private static bool EscapesDestination(string fullName)
    {
        if (fullName.StartsWith('/') || fullName.StartsWith('\\'))
            return true;
        if (fullName.Length >= 2 && fullName[1] == ':')
            return true;
        var depth = 0;
        foreach (var part in fullName.Split('/', '\\'))
        {
            if (part == "..")
            {
                depth--;
                if (depth < 0)
                    return true;
            }
            else if (part.Length > 0 && part != ".")
            {
                depth++;
            }
        }
        return false;
    }

    private static bool IsProfileJsonSegment(string segment)
    {
        // Trailing dots/spaces are stripped by Win32 path handling, so
        // "profile.json." must not dodge the name-bearing check.
        return string.Equals(segment.TrimEnd(' ', '.'), "profile.json", StringComparison.OrdinalIgnoreCase);
    }

    private string GetProfilePath(string profileName)
    {
        // Backstop for every other entry point (current-profile load, PIN
        // validation, credentials/data paths, export, save): a name that
        // fails the shared rule never becomes a filesystem path, so no
        // caller can traverse outside the profiles root with it.
        EnsureValidProfileName(profileName);
        return Path.Combine(_profilesRootPath, profileName);
    }

    private async Task SaveProfileAsync(Profile profile)
    {
        var profilePath = GetProfilePath(profile.Name);
        var profileJsonPath = Path.Combine(profilePath, "profile.json");
        
        Directory.CreateDirectory(profilePath);
        
        var json = JsonSerializer.Serialize(profile, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(profileJsonPath, json);
    }

    /// <summary>
    /// Produces the v2 PIN hash: salted PBKDF2 (SHA256, 100k iterations, 16-byte salt, 32-byte key)
    /// stored as "v2.&lt;base64salt&gt;.&lt;base64hash&gt;".
    /// </summary>
    private string HashPinV2(string pin)
    {
        if (string.IsNullOrEmpty(pin))
            return "";

        var salt = RandomNumberGenerator.GetBytes(PinSaltSizeBytes);
        using var pbkdf2 = new Rfc2898DeriveBytes(pin, salt, PinIterations, HashAlgorithmName.SHA256);
        var hash = pbkdf2.GetBytes(PinKeySizeBytes);
        return $"v2.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(hash)}";
    }

    /// <summary>
    /// Verifies a PIN against a v2 ("v2.salt.hash") stored value using a constant-time comparison.
    /// </summary>
    private static bool VerifyPinV2(string pin, string storedValue)
    {
        // Format: v2.<base64salt>.<base64hash>
        var parts = storedValue.Split('.');
        if (parts.Length != 3 || parts[0] != "v2")
            return false;

        byte[] salt;
        byte[] expectedHash;
        try
        {
            salt = Convert.FromBase64String(parts[1]);
            expectedHash = Convert.FromBase64String(parts[2]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (salt.Length != PinSaltSizeBytes || expectedHash.Length != PinKeySizeBytes)
            return false;

        using var pbkdf2 = new Rfc2898DeriveBytes(pin ?? "", salt, PinIterations, HashAlgorithmName.SHA256);
        var actualHash = pbkdf2.GetBytes(PinKeySizeBytes);
        return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
    }

    /// <summary>
    /// Verifies a PIN against the legacy unsalted SHA256 hash (kept only for migration).
    /// </summary>
    private static bool VerifyPinLegacy(string pin, string storedHash)
    {
        byte[] expected;
        try
        {
            expected = Convert.FromBase64String(storedHash);
        }
        catch (FormatException)
        {
            return false;
        }

        using var sha256 = SHA256.Create();
        var actual = sha256.ComputeHash(Encoding.UTF8.GetBytes(pin ?? ""));
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}
