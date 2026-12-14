using Microsoft.Extensions.Logging;
using VyralBot.Data;
using System.Globalization;
using System.Windows.Media;
using System.Windows.Threading;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Profiles;

namespace VyralBot.Core.Services.Audio;

/// <summary>
/// Manages sound files and playback for event alerts.
/// </summary>
public class SoundService : ISoundService
{
    private readonly ILogger<SoundService> _logger;
    private readonly IDataService _dataService;
    private readonly IProfileService? _profileService;
    private readonly string _globalDirectory = Path.Combine(AppContext.BaseDirectory, "wwwroot", "sounds");
    // Volatile: the profile-switch registry re-points this on the switch
    // thread while playback/upload callers read it from other threads.
    private volatile string _soundsDirectory;

    // Upper bound on dedupe suffixes tried by UploadSoundAsync, so a library
    // planted with many unusable (e.g. escaping-link) candidates terminates
    // with ArgumentException instead of spinning.
    private const int MaxDedupeAttempts = 100;

    public SoundService(
        ILogger<SoundService> logger,
        IDataService dataService,
        IProfileService? profileService = null,
        IEventBus? eventBus = null,
        IProfileSwitchCacheRegistry? switchCacheRegistry = null)
    {
        _logger = logger;
        _dataService = dataService;
        _profileService = profileService;

        // Legacy app-global location: wwwroot/sounds under the app output. Still used
        // verbatim on first run (before any profile exists) and kept as the static-root
        // fallback for browser sources.

        // Sounds are user data, so the default location is the current profile's data
        // folder (profiles are the app's user-data boundary). Profiles can also be
        // switched live mid-session (Settings → Switch Profile), so the directory is
        // re-resolved on every ProfileSwitchedEvent instead of being fixed at
        // construction.
        _soundsDirectory = ResolveSoundsDirectory();
        Directory.CreateDirectory(_soundsDirectory);
        MigrateLegacySounds(_globalDirectory);

        // Issue #395: the sounds directory is a per-profile pointer, so
        // it belongs on the synchronous #389 seam like every other
        // profile-scoped cache: ProfileService invokes the registry on
        // the switch thread right after rewriting current_profile.txt,
        // whereas the bus handler below only runs when the queued event
        // is eventually dispatched (and never if DropOldest evicts it) —
        // until then playback/uploads would keep using the previous
        // profile's library. The bus subscription remains as
        // belt-and-braces (re-resolving to the same directory is a no-op).
        switchCacheRegistry?.Register(RefreshSoundsDirectory);

        if (eventBus != null)
        {
            eventBus.SubscribeAsync<ProfileSwitchedEvent>(async e =>
            {
                _logger.LogInformation(
                    "Profile switched ({OldProfile} -> {NewProfile}); switching sounds directory",
                    e.OldProfileName, e.NewProfileName);

                RefreshSoundsDirectory();
                await Task.CompletedTask;
            });
        }
    }

    /// <summary>
    /// Re-points <see cref="_soundsDirectory"/> at the now-current
    /// profile's sounds folder (issue #395 registry seam, shared with the
    /// belt-and-braces bus handler). Runs synchronously on the switch
    /// thread: one current-profile resolution plus a directory-ensure
    /// (a no-op when the folder already exists).
    /// </summary>
    private void RefreshSoundsDirectory()
    {
        _soundsDirectory = ResolveSoundsDirectory();
        Directory.CreateDirectory(_soundsDirectory);
    }

    /// <summary>
    /// Resolves the active sounds directory: the current profile's data folder when a
    /// profile is active, else the legacy app-global wwwroot/sounds location.
    /// </summary>
    private string ResolveSoundsDirectory()
    {
        var profileName = _profileService?.GetCurrentProfileName();
        return string.IsNullOrWhiteSpace(profileName)
            ? _globalDirectory
            : Path.Combine(_profileService!.GetProfileDataPath(profileName), "sounds");
    }

    /// <summary>
    /// One-time best-effort migration into the per-profile sounds folder. Sources are
    /// the app-global wwwroot/sounds under the app output and (older still) the
    /// VyralBot.Api/wwwroot/sounds folder next to it. Copies files over only while the
    /// profile folder is still empty (no overwrite, never deletes the old location,
    /// never throws).
    /// </summary>
    private void MigrateLegacySounds(string globalDirectory)
    {
        try
        {
            var legacyDirectories = new[]
            {
                globalDirectory,
                Path.Combine(AppContext.BaseDirectory, "..", "VyralBot.Api", "wwwroot", "sounds")
            };

            // Running against the app-global location (first run, no profile yet):
            // that IS the legacy location — nothing to migrate.
            var destinationRoot = Path.GetFullPath(_soundsDirectory);
            if (legacyDirectories.Any(d =>
                    string.Equals(Path.GetFullPath(d), destinationRoot, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            // Only migrate the first time: once the profile has any sound file, the
            // profile folder is authoritative and the old location is left untouched.
            if (Directory.GetFiles(_soundsDirectory).Any(IsSupportedAudioFile))
            {
                return;
            }

            var migrated = 0;
            foreach (var legacyDirectory in legacyDirectories)
            {
                if (!Directory.Exists(legacyDirectory))
                {
                    continue;
                }

                foreach (var file in Directory.GetFiles(legacyDirectory))
                {
                    var destination = Path.Combine(_soundsDirectory, Path.GetFileName(file));
                    if (!File.Exists(destination))
                    {
                        File.Copy(file, destination);
                        migrated++;
                    }
                }
            }

            if (migrated > 0)
            {
                _logger.LogInformation(
                    "Migrated {Count} sound file(s) from the app-global sounds folder into {Directory} (originals kept)",
                    migrated, _soundsDirectory);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to migrate legacy sound files into {Directory}", _soundsDirectory);
        }
    }

    public Task<List<string>> GetSoundFilesAsync()
    {
        try
        {
            var files = Directory.GetFiles(_soundsDirectory, "*.*")
                .Where(f => IsSupportedAudioFile(f))
                .Select(Path.GetFileName)
                .Where(f => f != null)
                .Cast<string>()
                .OrderBy(f => f)
                .ToList();

            return Task.FromResult(files);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting sound files");
            return Task.FromResult(new List<string>());
        }
    }

    public async Task<string> UploadSoundAsync(string sourceFilePath, string? fileName = null)
    {
        if (!File.Exists(sourceFilePath))
        {
            throw new FileNotFoundException("Source sound file not found", sourceFilePath);
        }

        if (!IsSupportedAudioFile(sourceFilePath))
        {
            throw new NotSupportedException("Unsupported audio format. Supported: .wav, .mp3, .ogg, .m4a");
        }

        fileName ??= Path.GetFileName(sourceFilePath);
        var destPath = ResolveSoundPath(fileName)
            ?? throw new ArgumentException(
                $"Invalid sound file name: '{fileName}'. Sound names must be plain file names inside the sounds library.",
                nameof(fileName));

        // If file exists, append number to avoid overwrite
        if (File.Exists(destPath))
        {
            var requestedFileName = fileName;
            var nameWithoutExt = Path.GetFileNameWithoutExtension(fileName);
            var extension = Path.GetExtension(fileName);
            var foundCandidate = false;

            for (var counter = 1; counter <= MaxDedupeAttempts; counter++)
            {
                var candidateFileName = $"{nameWithoutExt}_{counter}{extension}";
                // A deduped name built from the validated plain name does not
                // always resolve: an existing candidate entry can be a
                // symlink/junction escaping the library, which the resolver
                // rejects with null (#106). Treat that as "candidate
                // unusable" and advance to the next suffix instead of
                // dereferencing/copying through a null path.
                var candidatePath = ResolveSoundPath(candidateFileName);
                if (candidatePath is null || File.Exists(candidatePath))
                {
                    continue;
                }

                fileName = candidateFileName;
                destPath = candidatePath;
                foundCandidate = true;
                break;
            }

            if (!foundCandidate)
            {
                throw new ArgumentException(
                    $"Invalid sound file name: '{requestedFileName}'. Sound names must be plain file names inside the sounds library.",
                    nameof(fileName));
            }
        }

        await Task.Run(() => File.Copy(sourceFilePath, destPath));
        _logger.LogInformation("✅ Uploaded sound file: {FileName}", fileName);

        return fileName;
    }

    public Task<bool> DeleteSoundAsync(string fileName)
    {
        try
        {
            var filePath = ResolveSoundPath(fileName);
            if (filePath is null)
            {
                _logger.LogWarning("Rejected invalid sound file name for deletion: {FileName}", fileName);
                return Task.FromResult(false);
            }

            if (!File.Exists(filePath))
            {
                _logger.LogWarning("Sound file not found for deletion: {FileName}", fileName);
                return Task.FromResult(false);
            }

            File.Delete(filePath);
            _logger.LogInformation("🗑️ Deleted sound file: {FileName}", fileName);
            return Task.FromResult(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting sound file: {FileName}", fileName);
            return Task.FromResult(false);
        }
    }

    public async Task PlayEventSoundAsync(string eventType, string platform)
    {
        try
        {
            // Master toggle (Settings → Notifications)
            var eventSoundsEnabled = await _dataService.GetConfigValueAsync("Notifications.EventSoundsEnabled");
            if (bool.TryParse(eventSoundsEnabled, out var enabled) && !enabled)
            {
                _logger.LogDebug("Event sounds disabled (Settings → Notifications) - skipping playback");
                return;
            }

            // Focus mode / do-not-disturb (Settings → Notifications): one switch that
            // mutes every intrusive notification surface (event sounds + overlay alerts).
            // Read on every playback so the toggle takes effect without a restart.
            var doNotDisturb = await _dataService.GetConfigValueAsync("Notifications.DoNotDisturb");
            if (bool.TryParse(doNotDisturb, out var dnd) && dnd)
            {
                _logger.LogDebug("Do-not-disturb active (Settings → Notifications) - skipping playback");
                return;
            }

            // Get audio settings
            var settings = await GetAudioSettingsAsync();
            if (!settings.StreamerSoundsEnabled && !settings.StreamSoundsEnabled)
            {
                _logger.LogDebug("All sounds disabled - skipping playback");
                return;
            }

            // Get sound file mapped to this event
            var soundFile = await GetEventSoundFileAsync(eventType, platform);
            if (string.IsNullOrEmpty(soundFile))
            {
                _logger.LogDebug("No sound mapped to event {EventType} on {Platform}", eventType, platform);
                return;
            }

            // Get volume (master * event-specific)
            var volume = settings.MasterVolume / 100f;
            var eventVolume = await GetEventVolumeAsync(eventType, platform);
            volume *= eventVolume;

            await PlaySoundFileAsync(soundFile, volume);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error playing event sound for {EventType} on {Platform}", eventType, platform);
        }
    }

    // Upper bound on waiting for the local MediaPlayer to open a file and
    // start playing (#490). Local files open in well under a second; the
    // bound only guards against a player that neither opens nor fails.
    private static readonly TimeSpan LocalPlaybackStartTimeout = TimeSpan.FromSeconds(5);

    public async Task<bool> PlaySoundFileAsync(string soundFile, float volume = 1.0f)
    {
        // True once the sound has started on at least one enabled output:
        // the browser-source broadcast was dispatched, or the local player
        // opened the file and began playing. Reported to callers that need
        // an honest result (deck buttons, workflow nodes, test previews);
        // fire-and-forget callers ignore it. Never throws — failures log
        // and come back as false (#459; local start outcome per #490).
        var played = false;
        try
        {
            var filePath = ResolveSoundPath(soundFile);
            if (filePath is null)
            {
                _logger.LogWarning("Rejected invalid sound file name: {SoundFile}", soundFile);
                return false;
            }

            if (!File.Exists(filePath))
            {
                _logger.LogWarning("Sound file not found: {SoundFile}", soundFile);
                return false;
            }

            var settings = await GetAudioSettingsAsync();

            if (!settings.StreamerSoundsEnabled && !settings.StreamSoundsEnabled)
            {
                _logger.LogDebug("All sounds disabled - skipping playback of {SoundFile}", soundFile);
                return false;
            }

            // Play locally for streamer. Started first (its own STA thread)
            // so the broadcast below overlaps the local open; the start
            // outcome is awaited after the broadcast leg (#490).
            Task<bool>? localStart = null;
            if (settings.StreamerSoundsEnabled)
            {
                localStart = PlayLocalSoundAsync(filePath, volume);
            }

            // Send to browser source for stream
            if (settings.StreamSoundsEnabled)
            {
                // Browser-source page contract (wwwroot/audio.html):
                //   {"type":"play","sound":"<file>","volume":<0..1>}
                // Property names are camelCase by construction (anonymous type),
                // and volume is the final loudness (master × per-event), clamped to 0..1.
                var broadcastVolume = Math.Clamp(float.IsNaN(volume) ? 1f : volume, 0f, 1f);
                var payload = new
                {
                    type = "play",
                    sound = soundFile,
                    volume = broadcastVolume
                };
                var json = System.Text.Json.JsonSerializer.Serialize(payload);
                // Snapshot the static slot once: the web server's stop path
                // clears it (issue #257), so re-reading the field between the
                // null check and the invoke could turn a live broadcast into
                // a null-reference fault instead of the warning path below.
                var broadcastAsync = AudioWebSocketBroadcaster.BroadcastAsync;
                if (broadcastAsync != null)
                {
                    await broadcastAsync(json);
                    played = true;
                }
                else
                {
                    _logger.LogWarning("No AudioWebSocketBroadcaster available to broadcast audio event");
                }
            }

            // Local leg outcome: true only when the player actually opened
            // the file and called Play() (MediaOpened without a preceding
            // MediaFailed/exception). A faulting local player therefore
            // reports false here instead of the old dispatch-only true
            // (#490); if the stream leg already played, the overall result
            // stays true.
            if (localStart != null)
            {
                try
                {
                    if (await localStart.WaitAsync(LocalPlaybackStartTimeout))
                    {
                        played = true;
                    }
                }
                catch (TimeoutException)
                {
                    _logger.LogWarning(
                        "Local playback of {SoundFile} did not start within {Timeout} - treating the local output as not played",
                        soundFile, LocalPlaybackStartTimeout);
                }
            }

            if (played)
            {
                _logger.LogDebug("🔊 Played sound: {SoundFile} (Volume: {Volume}, Streamer: {Streamer}, Stream: {Stream})",
                    soundFile, volume, settings.StreamerSoundsEnabled, settings.StreamSoundsEnabled);
            }

            return played;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error playing sound file: {SoundFile}", soundFile);
            return played;
        }
    }

    public bool SoundFileExists(string fileName)
    {
        var filePath = ResolveSoundPath(fileName);
        return filePath != null && File.Exists(filePath);
    }

    public string GetSoundsDirectory()
    {
        return _soundsDirectory;
    }

    public async Task InitializeDefaultSoundsAsync()
    {
        _logger.LogInformation("Checking for default sound files...");

        var defaultSounds = new Dictionary<string, string>
        {
            { "follow.wav", "Default follow sound" },
            { "subscribe.wav", "Default subscribe sound" },
            { "raid.wav", "Default raid sound" },
            { "cheer.wav", "Default cheer sound" },
            { "giftsub.wav", "Default gift sub sound" }
        };

        foreach (var sound in defaultSounds)
        {
            var filePath = Path.Combine(_soundsDirectory, sound.Key);
            if (!File.Exists(filePath))
            {
                _logger.LogInformation("⚠️ Default sound missing: {FileName} - You'll need to provide custom sounds", sound.Key);
                // Note: We can't generate actual audio files programmatically
                // Users will need to provide their own or download sound packs
            }
        }

        await Task.CompletedTask;
    }

    // Helper methods

    /// <summary>
    /// Resolves a caller-supplied sound name to a full path strictly inside
    /// <see cref="_soundsDirectory"/>, or null when the name is not a plain
    /// file name. Sound names can arrive from untrusted content (e.g. the
    /// variable-substituted SoundName of a play_sound block in an imported
    /// sharecode/marketplace workflow), so empty or rooted names, names
    /// containing directory separators or a volume separator, and "." / ".."
    /// are rejected outright; the final full-path containment check under the
    /// sounds directory is defense-in-depth. Callers keep their existing
    /// failure mode for a null result (throw / false / log-and-return).
    ///
    /// Two lexical-containment residuals are closed here as well (#66):
    /// dot/space aliases ("...", ".. ", ". ") are trimmed by
    /// <see cref="Path.GetFullPath"/> onto the sounds directory itself and are
    /// rejected because no real file-name stem remains, and an existing
    /// symlink/junction entry whose fully resolved final target (every path
    /// component resolved, including intermediate directory links) lies
    /// outside the sounds directory is rejected (a link planted by a sync tool or an extracted
    /// sound pack must not let play/exists/delete/upload-copy follow it out
    /// of the library). Links whose final target stays inside keep resolving
    /// to their lexical path, and non-existent plain names keep the lexical
    /// behaviour so new uploads still work.
    /// </summary>
    private string? ResolveSoundPath(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        if (Path.IsPathRooted(fileName))
        {
            return null;
        }

        // Plain file names only: no separators of either kind (on any OS),
        // no ':' (drive-relative names like "C:file.wav"), no traversal segments.
        if (fileName.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, ':' }) >= 0
            || fileName is "." or "..")
        {
            return null;
        }

        try
        {
            var fullDirectory = Path.GetFullPath(_soundsDirectory);
            var fullPath = Path.GetFullPath(Path.Combine(fullDirectory, fileName));

            var directoryWithSeparator = fullDirectory.EndsWith(Path.DirectorySeparatorChar)
                ? fullDirectory
                : fullDirectory + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            // Dot/space aliases ("...", ".. ", ". ") collapse onto the sounds
            // directory itself under GetFullPath's trailing dot/space trimming;
            // no file-name stem remains, so this is not a sound file at all.
            if (string.Equals(
                    TrimTrailingDirectorySeparators(fullPath),
                    TrimTrailingDirectorySeparators(fullDirectory),
                    comparison))
            {
                return null;
            }

            if (!fullPath.StartsWith(directoryWithSeparator, comparison))
            {
                return null;
            }

            if (LinkTargetEscapesSoundsDirectory(fullPath, fullDirectory, directoryWithSeparator, comparison))
            {
                return null;
            }

            return fullPath;
        }
        catch (Exception)
        {
            // Unparseable name (invalid characters, over-long path, ...):
            // treat as invalid rather than letting it reach the file system.
            return null;
        }
    }

    private static string TrimTrailingDirectorySeparators(string path)
    {
        var rootLength = Path.GetPathRoot(path)?.Length ?? 0;
        var end = path.Length;
        while (end > rootLength
            && (path[end - 1] == Path.DirectorySeparatorChar
                || path[end - 1] == Path.AltDirectorySeparatorChar))
        {
            end--;
        }

        return end == path.Length ? path : path[..end];
    }

    /// <summary>
    /// True when <paramref name="fullPath"/> exists as a symlink/junction (or a
    /// dangling link to a not-yet-existing target) whose OS-resolved final
    /// target is outside the sounds directory. Resolution is component-wise
    /// (see <see cref="TryResolveFinalLinkTarget"/>): chains of links, links
    /// in intermediate path components, and relative targets are all
    /// resolved, so a target that merely looks inside because it passes
    /// through a directory link in the library is still caught. Plain
    /// existing files and plain non-existent names have no link component
    /// and never escape here. A link loop fails closed (treated as escaping).
    /// </summary>
    private static bool LinkTargetEscapesSoundsDirectory(
        string fullPath,
        string fullDirectory,
        string directoryWithSeparator,
        StringComparison comparison)
    {
        if (!TryResolveFinalLinkTarget(fullPath, comparison, out var finalTargetPath, out var isLinkLoop))
        {
            return false; // Not a link entry: lexical containment already passed.
        }

        if (isLinkLoop)
        {
            return true;
        }

        // The sounds directory itself may be reached through a junction (e.g.
        // a relocated profile folder), in any component: a final target under
        // the canonically resolved library root (every component resolved)
        // is inside even if its spelling differs from the lexical directory.
        var libraryRootWithSeparator = directoryWithSeparator;
        if (TryResolveFinalLinkTarget(fullDirectory, comparison, out var finalDirectoryPath, out var directoryIsLinkLoop)
            && !directoryIsLinkLoop)
        {
            var trimmed = TrimTrailingDirectorySeparators(finalDirectoryPath);
            libraryRootWithSeparator = trimmed.EndsWith(Path.DirectorySeparatorChar)
                ? trimmed
                : trimmed + Path.DirectorySeparatorChar;
        }

        return !finalTargetPath.StartsWith(directoryWithSeparator, comparison)
            && !finalTargetPath.StartsWith(libraryRootWithSeparator, comparison);
    }

    /// <summary>
    /// Resolves <paramref name="path"/> the way the OS would, component by
    /// component: every cumulative prefix is checked for a
    /// <see cref="FileSystemInfo.LinkTarget"/> and the leftmost link found is
    /// spliced in (relative targets resolved against that prefix's parent,
    /// the remaining suffix re-attached), then the walk restarts on the
    /// spliced path. Restarting matters: a spliced target can itself pass
    /// through further links, in its final or any intermediate component
    /// (e.g. sounds/via.wav -> sounds/dirlink/out.wav with dirlink -> outside
    /// resolves to the true outside location, where reading only the final
    /// component's LinkTarget would stop at a lexical inside path). Dangling
    /// targets are handled because the target is read from the link entry
    /// itself and need not exist. Returns false when no component of the
    /// path is a link at all. When it returns true,
    /// <paramref name="finalTargetPath"/> is the fully resolved end of the
    /// chain (which may not exist, for a dangling link), or
    /// <paramref name="isLinkLoop"/> is set when the chain cycles, exceeds
    /// the depth guard, or hits an entry that cannot be inspected — callers
    /// fail closed on those.
    /// </summary>
    private static bool TryResolveFinalLinkTarget(
        string path,
        StringComparison comparison,
        out string finalTargetPath,
        out bool isLinkLoop)
    {
        finalTargetPath = path;
        isLinkLoop = false;

        var currentPath = path;
        var splicedAny = false;
        var visited = new HashSet<string>(comparison == StringComparison.OrdinalIgnoreCase
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);

        for (var splice = 0; splice < 40; splice++)
        {
            string? linkPrefix = null;
            string? linkTarget = null;

            foreach (var prefix in GetPathPrefixes(currentPath))
            {
                string? prefixTarget;
                try
                {
                    // Directory.Exists follows links, so a link to a directory
                    // is a DirectoryInfo (junctions included); everything else,
                    // including a dangling link, probes as a FileInfo.
                    FileSystemInfo entry = Directory.Exists(prefix)
                        ? new DirectoryInfo(prefix)
                        : new FileInfo(prefix);
                    prefixTarget = entry.LinkTarget;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _ = ex;
                    // An entry we cannot inspect for a link target must not be
                    // followed by callers — unless nothing is there at all (a
                    // plain non-existent name probes as null rather than
                    // throwing, but stay safe on runtimes where it throws).
                    if (splicedAny || DirectoryEntryExists(prefix))
                    {
                        isLinkLoop = true; // fail closed, same as a loop
                        return true;
                    }

                    continue;
                }

                if (prefixTarget is not null)
                {
                    linkPrefix = prefix;
                    linkTarget = prefixTarget;
                    break;
                }
            }

            if (linkPrefix is null)
            {
                finalTargetPath = currentPath;
                return splicedAny;
            }

            if (!visited.Add(linkPrefix))
            {
                isLinkLoop = true;
                return true;
            }

            var suffix = currentPath[linkPrefix.Length..]
                .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var absoluteTarget = Path.IsPathRooted(linkTarget!)
                ? linkTarget!
                : Path.Combine(Path.GetDirectoryName(linkPrefix) ?? string.Empty, linkTarget!);
            currentPath = Path.GetFullPath(
                suffix.Length == 0 ? absoluteTarget : Path.Combine(absoluteTarget, suffix));
            splicedAny = true;
        }

        // Chain longer than any sane link depth: fail closed.
        isLinkLoop = true;
        return true;
    }

    /// <summary>
    /// Every cumulative prefix of <paramref name="path"/>, shortest first
    /// (the root itself excluded — a drive/UNC root is never a link).
    /// </summary>
    private static IEnumerable<string> GetPathPrefixes(string path)
    {
        var root = Path.GetPathRoot(path) ?? string.Empty;
        var prefix = root;
        foreach (var segment in path[root.Length..].Split(
                     new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            prefix = Path.Combine(prefix, segment);
            yield return prefix;
        }
    }

    /// <summary>
    /// True when an entry with this path is present in its parent directory's
    /// listing, even when neither File.Exists nor Directory.Exists sees it
    /// (a dangling symlink's target does not exist).
    /// </summary>
    private static bool DirectoryEntryExists(string path)
    {
        var parent = Path.GetDirectoryName(path);
        if (parent is null || !Directory.Exists(parent))
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return Directory.EnumerateFileSystemEntries(parent)
            .Any(entry => string.Equals(entry, path, comparison));
    }

    private bool IsSupportedAudioFile(string filePath)
    {
        var extension = Path.GetExtension(filePath).ToLowerInvariant();
        return extension is ".wav" or ".mp3" or ".ogg" or ".m4a";
    }

    private async Task<AudioSettings> GetAudioSettingsAsync()
    {
        var settingsJson = await _dataService.GetConfigValueAsync("AudioSettings");
        if (string.IsNullOrEmpty(settingsJson))
        {
            return new AudioSettings
            {
                StreamerSoundsEnabled = true,
                StreamSoundsEnabled = true,
                MasterVolume = 100,
                WebSocketPort = 8080
            };
        }

        try
        {
            var settings = System.Text.Json.JsonSerializer.Deserialize<AudioSettings>(settingsJson);
            return settings ?? new AudioSettings
            {
                StreamerSoundsEnabled = true,
                StreamSoundsEnabled = true,
                MasterVolume = 100,
                WebSocketPort = 8080
            };
        }
        catch
        {
            return new AudioSettings
            {
                StreamerSoundsEnabled = true,
                StreamSoundsEnabled = true,
                MasterVolume = 100,
                WebSocketPort = 8080
            };
        }
    }

    private async Task<string?> GetEventSoundFileAsync(string eventType, string platform)
    {
        var key = $"EventSound_{platform}_{eventType}";
        var soundFile = await _dataService.GetConfigValueAsync(key);
        return soundFile;
    }

    private async Task<float> GetEventVolumeAsync(string eventType, string platform)
    {
        var key = $"EventVolume_{platform}_{eventType}";
        var volumeStr = await _dataService.GetConfigValueAsync(key);
        if (string.IsNullOrWhiteSpace(volumeStr))
        {
            return 1.0f;
        }

        // Values are persisted as invariant "F2" strings in the 0..1 range
        // ("0.00".."1.00") by SoundsViewModel. Legacy rows may hold whole-percent
        // integers (e.g. "70") — normalize those to 0..1 as well, then clamp.
        if (double.TryParse(volumeStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var volume))
        {
            if (volume > 1.0)
            {
                volume /= 100.0;
            }

            return (float)Math.Clamp(volume, 0.0, 1.0);
        }

        return 1.0f;
    }

    /// <summary>
    /// Starts local playback and completes with its start outcome: true
    /// once the player has opened the file and begun playing, false on
    /// MediaFailed, a player exception, or a thread that cannot start.
    /// The returned task does not wait for the sound to finish.
    /// </summary>
    private Task<bool> PlayLocalSoundAsync(string filePath, float volume)
    {
        // All supported formats (including .wav) play through WPF MediaPlayer so the
        // volume setting is honored — System.Media.SoundPlayer has no volume API,
        // which made .wav event sounds ignore master/per-event volume. Each playback
        // runs on its own short-lived STA thread with its own MediaPlayer instance,
        // so simultaneous sounds still overlap.
        return PlayWithMediaPlayer(filePath, volume);
    }

    /// <summary>
    /// Plays all supported formats (.wav/.mp3/.ogg/.m4a) via WPF <see cref="MediaPlayer"/>
    /// on a dedicated STA background thread. MediaPlayer's media clock needs a Dispatcher
    /// pump, so the thread runs a Dispatcher that is shut down on MediaEnded/MediaFailed.
    /// The returned task completes true on MediaOpened once Play() has been
    /// called, and false if MediaFailed or an exception happens first
    /// (#490: the start outcome feeds PlaySoundFileAsync's result instead
    /// of counting mere thread dispatch). Open() load failures surface as
    /// MediaFailed during the pump, so Play() is called from MediaOpened
    /// rather than speculatively right after Open().
    /// </summary>
    private Task<bool> PlayWithMediaPlayer(string filePath, float volume)
    {
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            MediaPlayer? player = null;
            try
            {
                player = new MediaPlayer();
                var mediaPlayer = player;

                void Shutdown()
                {
                    try
                    {
                        player?.Close();
                        player?.Dispatcher.InvokeShutdown();
                    }
                    catch
                    {
                        // best-effort cleanup
                    }
                }

                mediaPlayer.MediaEnded += (s, e) => Shutdown();
                mediaPlayer.MediaFailed += (s, e) =>
                {
                    _logger.LogError(e.ErrorException, "Local playback failed for {FilePath}", filePath);
                    started.TrySetResult(false);
                    Shutdown();
                };
                mediaPlayer.MediaOpened += (s, e) =>
                {
                    try
                    {
                        mediaPlayer.Volume = Math.Clamp(volume, 0.0, 1.0);
                        mediaPlayer.Play();
                        started.TrySetResult(true);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error playing local sound: {FilePath}", filePath);
                        started.TrySetResult(false);
                        Shutdown();
                    }
                };

                mediaPlayer.Open(new Uri(filePath));

                Dispatcher.Run(); // Pump until MediaEnded/MediaFailed shuts the dispatcher down
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error playing local sound: {FilePath}", filePath);
                started.TrySetResult(false);
                try
                {
                    player?.Close();
                    player?.Dispatcher.InvokeShutdown();
                }
                catch
                {
                    // best-effort cleanup
                }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        try
        {
            thread.Start();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error starting local sound thread: {FilePath}", filePath);
            return Task.FromResult(false);
        }

        return started.Task;
    }
}

/// <summary>
/// Audio settings stored in database.
/// </summary>
public class AudioSettings
{
    public bool StreamerSoundsEnabled { get; set; } = true;
    public bool StreamSoundsEnabled { get; set; } = true;
    public int MasterVolume { get; set; } = 100; // 0-100
    public int WebSocketPort { get; set; } = 8080;
}
