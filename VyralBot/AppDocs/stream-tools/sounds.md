# Sounds Management

> Upload a library of sound files and map each of the seventeen supported events across Kick, Twitch, YouTube and Discord to a sound, with its own volume — the page where "what plays when someone follows" is decided.

## Overview

Sounds Management is two panels side by side:

- **Sound Library** (left) — upload sound files, preview them, delete them, and (since 1.1.0) assign each one a **global hotkey** that fires it from anywhere — including while a game has focus. Files live in the **current profile's `sounds` folder** (migrated there automatically from the old app-global location), and the embedded server serves them to OBS at `/sounds/<file>`.
- **Event Sound Assignments** (right) — a fixed table of seventeen platform events (Kick, Twitch, YouTube, Discord). For each one you can assign a sound from your library, set a per-event volume, and test it.

The page only manages the *mappings*. The actual "when" is elsewhere: sounds fire from the chat event handlers in [ChatViewModel](#files--code) when a real (or [tested](../chat-features/event-testing.md)) follow/sub/raid/cheer/host/redemption arrives. Where the sound physically plays — locally for you, in the browser source for viewers — is controlled by the two toggles on [Audio Settings](audio.md).

Two things to know before uploading:

- **The app ships with no sounds.** Nothing is bundled; a startup check only logs an Information message for each missing default like `follow.wav` (SoundService.cs). Upload your own.
- **Volume now applies to every format, `.wav` included.** All supported formats (`.wav`, `.mp3`, `.ogg`, `.m4a`) play locally through WPF `MediaPlayer` — which honors master and per-event volume. (Older builds used the Windows `.wav`-only `SoundPlayer`, which had no volume API and made wav event sounds ignore the sliders; that path is gone. Each playback runs on its own short-lived STA thread with its own MediaPlayer instance, so simultaneous sounds still overlap.)

## User Guide

Open **Stream Tools → Sounds Management** in the sidebar (also the "Sounds" card on the Tools hub).

### Where your files live (and the automatic migration)

Uploaded sounds are stored in **`<profile data folder>\sounds`** — the profile is the app's user-data boundary, so sounds survive alongside the profile's database and travel with profile exports. On first run after the change, SoundService performs a **one-time best-effort migration**: files from the legacy app-global sounds folder are copied into the profile folder (never overwritten, originals never deleted), and once the profile folder has any sound file it is authoritative — later launches don't re-migrate. The web server serves `/sounds/*` from the current profile's folder first (resolved per request, so switching profiles mid-stream repoints browser sources at the new profile's library with no server restart — issue #528), with the legacy app-global location kept as a fallback.

### Uploading sounds

1. Click **Upload Sound** under the Sound Library list.
2. Pick a file — the dialog accepts `.wav`, `.mp3`, `.ogg`, and `.m4a`.
3. The file is copied into the profile's sounds folder and appears in the list. If a file with the same name already exists, the new copy is renamed with a suffix (`sound_1.wav`, `sound_2.wav`, ...) rather than overwriting it.

You can also **drag and drop** audio files straight onto the Sound Library list (multiple at once) — each file goes through the same copy-and-rename path as the picker; files with unsupported extensions are skipped.

To hear a file, select it in the list and click **Play Selected**. To remove one, select it and click **Delete Selected** — after a confirmation, the file is deleted **and any event assignments that used it are cleared automatically** (the affected events go back to "No sound assigned").

### Master Volume (page header)

The page header carries its own **Master Volume** slider (0–100%) — the *same* value the [Audio Settings](audio.md) page edits and `SoundService` applies: a global multiplier on top of every per-event volume, so moving it here retunes everything at once without a page switch. It persists debounced on drag-release (no save button), applies to the page's previews and **Test** buttons as well as real events, and reloads with the page.

### Assigning sounds to events

The right panel lists the seventeen supported events:

| Event row | Platform | Event type |
|---|---|---|
| Kick - Follow | Kick | follow |
| Kick - Subscribe | Kick | subscribe |
| Kick - Gift Sub | Kick | giftsub |
| Kick - Host | Kick | host |
| Kick - Kicks Gifted | Kick | kicks_gifted |
| Kick - Reward Redeemed | Kick | redemption |
| Twitch - Follow | Twitch | follow |
| Twitch - Subscribe | Twitch | subscribe |
| Twitch - Re-sub | Twitch | resub |
| Twitch - Gift Sub | Twitch | giftsub |
| Twitch - Raid | Twitch | raid |
| Twitch - Cheer | Twitch | cheer |
| Twitch - Reward Redeemed | Twitch | redemption |
| YouTube - Super Chat | YouTube | cheer |
| YouTube - Membership | YouTube | membership |
| Discord - Member Joined | Discord | follow |
| Discord - Server Boost | Discord | subscribe |

To assign:

1. Select the sound you want in the **Sound Library** list (this is the "selected sound" all assignments use).
2. On the event's row, click **Assign**. The sound file name appears in the row's Sound File column.
3. To remove an assignment, click **Unassign** on that row.
4. To hear it with that event's volume, click the row's **Test** button.

Assignments save to the database immediately — there is no Save button on this page.

### Per-event volume

Each row has a **Volume** slider from 0% to 100% (steps of 10%). The final loudness of an event sound is this slider times the **Master Volume** from [Audio Settings](audio.md) — e.g. 100% event volume with 50% master plays at half volume — and since the MediaPlayer rework it applies to **every format including `.wav`**, both locally and in the browser source (the broadcast carries the final clamped 0..1 loudness). Slider changes save immediately, like assignments, and the saved value applies to real events as well as the **Test** button.

### Global hotkeys (fire sounds from anywhere)

Each Sound Library row has a **Set Hotkey** button in its Hotkey column. A hotkey is an OS-global keyboard shortcut (Win32 `RegisterHotKey`) that plays that sound **no matter which app has focus — including a fullscreen game**:

1. Click **Set Hotkey** on the sound's row. The button becomes "Press combo...".
2. Press a key combination — one or more modifiers (**Ctrl, Alt, Shift, Win**) plus exactly one key (e.g. `Ctrl+Alt+1`). `Esc` cancels.
3. The button now shows the gesture (e.g. "Ctrl+Alt+1"). A small ✕ button next to it clears the assignment.

Ground rules, also shown in the banner at the top of the page:

- **At most 10 hotkeys** at once; assigning an 11th is rejected with a message.
- **One gesture per sound, one sound per gesture** — assigning a combo another sound already uses is rejected and names the conflict.
- Hotkeys are OS-global: avoid combos your game or Windows already owns (Alt+Tab, Win+G, …).
- Registration is per-session on the main window; assignments persist as the `Sounds.Hotkeys` config key (JSON `{ "file name": "Ctrl+Alt+1" }`) and are re-registered on startup and every profile switch. Deleting a sound releases its slot automatically.
- A fired hotkey plays through the normal pipeline — master volume, both output toggles, browser source included — with no auto-repeat while held.

### What plays where

- **You hear it** when the Streamer Sounds toggle is on — in any supported format (`.wav`, `.mp3`, `.ogg`, `.m4a`).
- **Viewers hear it** through the OBS browser source when the Stream Sounds toggle is on — same formats, volume honored (the broadcast is the camelCase shape the page understands). See [Browser Sources](browser-sources.md).
- If both toggles are off, nothing plays even with assignments configured.

YouTube and Discord events are first-class rows here now (Super Chat plays the YouTube `cheer` key, memberships the `membership` key; Discord member joins the `follow` key, boosts the `subscribe` key) — only TikTok has no rows (identity only, no chat integration). On-demand playback also exists two ways: **global hotkeys** (below — one keypress from any app) and, since 1.1.0, the workflow **Play Sound** block (`play_sound`), which plays any file in this library by name at a chosen volume from a command, timer or event flow ([Automation](../chat-features/automation.md)). Event-row sounds trigger from the seventeen events above and from this page's test buttons.

### Song Requests

The bottom of the page carries a collapsible **Song Requests** card (collapsed by default — expand it only when you use song requests). It manages the chat-driven song queue viewers fill with `!sr <YouTube link>`:

- **Queue list** — title (the bare video id until the player resolves it), requester, platform and duration, with a NOW PLAYING highlight on the current song. It refreshes every 3 seconds, so songs viewers requested (and the player's automatic advances) appear on their own.
- **Skip / Clear Queue** — Skip ends the current song (the player picks the next one up within 5 seconds); Clear empties the queue after a confirmation. Mods can do the same from chat with `!srskip` / `!srclear`.
- **OBS Browser Source** — the URL to paste into an OBS Browser source (`http://localhost:<port>/songplayer.html?volume=N`) with a Copy button. The player page plays each song's audio, auto-advances when a video ends, skips videos that cannot be played, and reports real titles/durations back so the queue shows them.
- **Limits** — *Volume* (0-100, baked into the URL — browser sources cannot receive keyboard input), *Max per user* and *Max queue total* (the caps `!sr` enforces when viewers request songs).

The queue is per-profile (it lives in the profile's database), so switching profiles switches queues.

## How It Works (Developer)

### Storage: files plus config keys

Uploaded files are copied into the **current profile's sounds directory** — `ProfileService.GetProfileDataPath(profile)/sounds` — chosen at SoundService construction (a profile-less first run keeps the legacy app-global location). A one-time `MigrateLegacySounds` copies app-global files in (no overwrites, originals kept, never re-run once the profile folder has a file). The Kestrel server maps `/sounds` to that directory first, with the static wwwroot provider as the fallback for files left in the legacy path.

Mappings are not an entity; they are 34 Configs rows using two key patterns:

- `EventSound_<Platform>_<eventType>` → the assigned file name (empty string = unassigned)
- `EventVolume_<Platform>_<eventType>` → the slider value

`SoundsViewModel.LoadEventMappingsAsync` builds the fixed seventeen-row table by reading those keys; every Assign/Unassign/slider change writes one key immediately.

### Playback flow, end to end

```
platform event → EventBus → ChatViewModel handler (e.g. OnKickFollowAsync)
  → SoundService.PlayEventSoundAsync(eventType, platform)
      reads AudioSettings blob  → skip if both output toggles off
      reads EventSound_<platform>_<eventType> → skip if unmapped
      volume = MasterVolume/100 × EventVolume_<platform>_<eventType>   (invariant-parse + clamp)
  → PlaySoundFileAsync(soundFile, volume)
      StreamerSoundsEnabled → PlayLocalSoundAsync → PlayWithMediaPlayer (ALL formats, volume applied,
                              one short-lived STA thread + MediaPlayer per playback so sounds overlap;
                              the caller awaits only the start outcome — opened + playing, #490)
      StreamSoundsEnabled  → serialize camelCase {"type":"play","sound":...,"volume":0..1}
                             → AudioWebSocketBroadcaster.BroadcastAsync
                             → Kestrel /audio-ws → OBS browser source (see browser-sources.md)
```

The trigger call sites sit inside the same event handlers that produce the chat announcement, the [visual alert](visual-alerts.md), the currency bonus, and the auto-reply — see [Event Reactions](../chat/event-reactions.md). They include the redemption handlers (Kick `OnKickKicksGiftedAsync` / `OnKickRewardRedeemedAsync` for `kicks_gifted` / `redemption`, Twitch `OnTwitchChannelPointsRedeemAsync` for `redemption`), the YouTube handlers (Super Chat → `cheer`, membership → `membership`), and the Discord member handlers (join → `follow`, boost → `subscribe`). You can fire any of them on demand from the [Event Testing](../chat-features/event-testing.md) page, which publishes synthetic events onto the real [event bus](../architecture/event-bus.md).

### Uploads and de-duplication

`SoundService.UploadSoundAsync` validates the extension (.wav/.mp3/.ogg/.m4a), then copies the file into the sounds folder, renaming on collision (SoundService.cs:190-249):

Every name that reaches the file system — upload, delete, play, exists — goes through the central `ResolveSoundPath`, which accepts plain file names only (rejects empty/rooted names, any `/` or `\` separator, `:` volume separators and `.`/`..`) and verifies the resolved full path stays inside the sounds directory. This matters because names can come from imported workflow content (a `play_sound` block's variable-substituted `SoundName`): previously `../` traversal or a rooted path escaped the library entirely. Each API keeps its existing failure mode for a rejected name — upload throws `ArgumentException`, delete/exists return `false`, play logs, reports not-played (`false`), and does not broadcast. The resolver also rejects pure dot/space aliases (`...`, `.. `, `. `) that path normalisation collapses onto the sounds directory itself, and any existing symlink/junction entry in the library whose final link target lies outside it (chains, relative and dangling links, and targets passing through intermediate directory links all resolved component-wise) — so a planted link cannot make any caller follow it out; links ending inside and plain non-existent names (new uploads) keep resolving as before. During upload de-duplication, a suffix candidate whose existing entry is such an escaping link resolves to `null` and is skipped as unusable (bounded at 100 attempts, then `ArgumentException` for the requested name) (#106).

```csharp
// If file exists, append number to avoid overwrite
if (File.Exists(destPath))
{
    var requestedFileName = fileName;
    var nameWithoutExt = Path.GetFileNameWithoutExtension(fileName);
    var extension = Path.GetExtension(fileName);
    var foundCandidate = false;
    // Bounded (MaxDedupeAttempts = 100). A candidate that resolves to null
    // (e.g. a planted escaping symlink/junction at that name, #106) is
    // skipped as unusable; if no candidate resolves, upload throws
    // ArgumentException for the requested name.
    for (var counter = 1; counter <= MaxDedupeAttempts; counter++)
    {
        var candidateFileName = $"{nameWithoutExt}_{counter}{extension}";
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
```

`DeleteSoundAsync` only removes the file; the *ViewModel* is what walks the event table and clears any `EventSound_` key that referenced the deleted file (SoundsViewModel.cs:191-197).

### Default sounds: checked, not shipped

At profile load, `MainViewModel` calls `SoundService.InitializeDefaultSoundsAsync()` (MainViewModel.cs:233), which merely checks for five conventional file names and logs an Information message for each missing one (SoundService.cs:456-481):

```csharp
var defaultSounds = new Dictionary<string, string>
{
    { "follow.wav",     "Default follow sound" },
    { "subscribe.wav",  "Default subscribe sound" },
    { "raid.wav",       "Default raid sound" },
    { "cheer.wav",      "Default cheer sound" },
    { "giftsub.wav",    "Default gift sub sound" }
};
// ... only logs (at Information level) "⚠️ Default sound missing" — nothing is created or downloaded
```

No audio files ship with the app; nothing is ever auto-assigned. If you want those names to mean something, upload files with those names and assign them yourself.

## Files & Code

| File | Role |
|---|---|
| [SoundsViewModel.cs](../../src/VyralBot.UI/ViewModels/SoundsViewModel.cs) | Page logic: library list, upload/delete/preview, hotkey capture per row, the fixed 17-event mapping table, assign/unassign, per-event volume saves |
| [SoundsView.xaml](../../src/VyralBot.UI/Views/SoundsView.xaml) | The two-panel layout: Sound Library (list + Upload/Play/Delete buttons, Hotkey column, capture banner) and the Event Sound Assignments DataGrid |
| [GlobalHotkeyService.cs](../../src/VyralBot.UI/Services/Hotkey/GlobalHotkeyService.cs) | Global soundboard hotkeys (KI-55): Win32 `RegisterHotKey` slots on the main window, WM_HOTKEY dispatch → playback, `Sounds.Hotkeys` persistence, conflict + 10-slot limits. `HotkeyGesture` (same file) is the pure parse/format layer. |
| [SoundService.cs](../../src/VyralBot.Core/Services/Audio/SoundService.cs) | Per-profile sounds directory + one-time legacy migration, file storage (upload/delete/list), `PlayEventSoundAsync` / `PlaySoundFileAsync` pipeline (MediaPlayer local playback), config-key lookups, default-sound check |
| [ISoundService.cs](../../src/VyralBot.Core/Services/Audio/ISoundService.cs) | Service interface used by the page and by ChatViewModel (incl. `GetSoundsDirectory`) |
| ~~IAudioWebSocketServer.cs~~ | Deleted with the legacy 8080 server — broadcasts now use an inline camelCase payload from SoundService (see [Browser Sources](browser-sources.md)) |
| [AudioWebSocketBroadcaster.cs](../../src/VyralBot.Core/Services/Audio/AudioWebSocketBroadcaster.cs) | Static delegate carrying broadcasts from SoundService to the Kestrel server's WebSocket clients |
| [WebServerService.cs](../../src/VyralBot.Api/Services/WebServerService.cs) | Kestrel server that serves `/sounds/*` from the profile sounds directory (wwwroot fallback) and hosts `/audio-ws` |
| [ChatViewModel.cs](../../src/VyralBot.UI/ViewModels/ChatViewModel.cs) | The seventeen event handlers that actually trigger sounds at runtime |
| [MainViewModel.cs](../../src/VyralBot.UI/ViewModels/MainViewModel.cs) | Calls `InitializeDefaultSoundsAsync()` at profile load |

### The fixed event list

```csharp
// SoundsViewModel.LoadEventMappingsAsync — the mapping table is hard-coded, not extensible
var eventTypes = new[]
{
    ("Kick",   "follow",      "Follow"),
    ("Kick",   "subscribe",   "Subscribe"),
    ("Kick",   "giftsub",     "Gift Sub"),
    ("Kick",   "host",        "Host"),
    ("Kick",   "kicks_gifted","Kicks Gifted"),
    ("Kick",   "redemption",  "Reward Redeemed"),
    ("Twitch", "follow",      "Follow"),
    ("Twitch", "subscribe",   "Subscribe"),
    ("Twitch", "resub",       "Re-sub"),
    ("Twitch", "giftsub",     "Gift Sub"),
    ("Twitch", "raid",        "Raid"),
    ("Twitch", "cheer",       "Cheer"),
    ("Twitch", "redemption",  "Reward Redeemed"),
    ("YouTube","cheer",       "Super Chat"),
    ("YouTube","membership",  "Membership"),
    ("Discord","follow",      "Member Joined"),
    ("Discord","subscribe",   "Server Boost")
};
```

### The event-play pipeline

```csharp
// SoundService.cs:279-328 (excerpt)
public async Task PlayEventSoundAsync(string eventType, string platform)
{
    var settings = await GetAudioSettingsAsync();
    if (!settings.StreamerSoundsEnabled && !settings.StreamSoundsEnabled)
        return;                                          // both outputs off → silence

    var soundFile = await GetEventSoundFileAsync(eventType, platform);
    if (string.IsNullOrEmpty(soundFile))
        return;                                          // nothing mapped → silence

    var volume = settings.MasterVolume / 100f;           // master × per-event
    var eventVolume = await GetEventVolumeAsync(eventType, platform);
    volume *= eventVolume;

    await PlaySoundFileAsync(soundFile, volume);         // local MediaPlayer + WS broadcast
}
```

## Data & Settings

| Key | Store | Example | Meaning |
|---|---|---|---|
| `EventSound_Kick_follow` | Configs (per-profile SQLite) | `horn.wav` | Sound file played on a Kick follow |
| `EventSound_Twitch_raid` | Configs | `raid_horn.wav` | Sound file played on a Twitch raid |
| `EventVolume_Kick_follow` | Configs | `0.70` | Per-event volume written by the slider |
| `EventVolume_Twitch_cheer` | Configs | `1.00` | Same pattern for every event row |

The full key set is those two patterns across the seventeen `<Platform>_<eventType>` combinations in the mapping table above (34 keys total). Related settings owned elsewhere: the `AudioSettings` blob ([Audio Settings](audio.md)) and `WebServerSettings` ([Web Server & ngrok](../settings/web-server-ngrok.md)). Sound files themselves live on disk in the current profile's `sounds` folder (legacy app-global location served as fallback), not in the database.

## Status & Known Issues

Every item below is verified against the current code. See the [known issues ledger](../reference/known-issues.md) for app-wide context.

1. **No sounds are bundled** — a fresh install has an empty library, and `InitializeDefaultSoundsAsync` only logs Information messages for missing conventional files (SoundService.cs). Nothing plays until you upload and assign. [known issues ledger](../reference/known-issues.md)
2. **Viewer-side playback works** — the broadcast is camelCase `{"type":"play","sound":...,"volume":0..1}` and the page honors the volume field. [known issues ledger](../reference/known-issues.md) (KI-4 resolved)
3. **Local playback honors volume for every format** — fixed 2026-11-07: all formats (wav included) play through WPF `MediaPlayer` per playback on its own STA thread; the old `System.Media.SoundPlayer` wav path (which ignored volume and left non-wav files silent locally) is gone.
4. **Per-event volume applies to real events** — `GetEventVolumeAsync` parses the saved invariant string with `double.TryParse` (normalizing legacy whole-percent rows and clamping to 0..1), so the slider is honored everywhere, not just Test.
5. **Kick, Twitch, YouTube and Discord event rows exist; TikTok does not** — the YouTube Super Chat/membership and Discord member-join/boost rows are assignable from this page, matching their wired `PlayEventSoundAsync` call sites; TikTok has no rows (identity only — KI-56). On-demand playback is fully covered: **global hotkeys** fire any library sound from any app (incl. games, KI-55 resolved 1.1.0), the **Test** buttons preview event rows, and the `play_sound` workflow block plays library files from any command/timer/event flow. [known issues ledger](../reference/known-issues.md)
6. **Delete clears assignments but not volumes** — deleting a file nulls out `EventSound_` keys that referenced it (SoundsViewModel.cs:191-197), while the orphaned `EventVolume_` keys are left behind (harmless, but they persist). [known issues ledger](../reference/known-issues.md)
7. **Sound triggers depend on the wider event pipeline** — Twitch events arrive once EventSub is connected (it is, after the 2026-08-15 auth fix — see [Twitch](../platforms/twitch.md)). [known issues ledger](../reference/known-issues.md)
8. **No output-device selection** — local playback always uses the system default output device; there is no picker or per-device routing for the streamer-side feed (KI-50 in the [known issues ledger](../reference/known-issues.md)).
