# Audio Settings

> Choose where event sounds play — locally in the app for you, or through the OBS browser source for your viewers — and set the master volume everything scales from.

## Overview

The Audio Settings page is a small page with an outsized job: it decides **where sounds go**. Two toggles split every event sound into two independent outputs:

- **Streamer Sounds** — play locally inside the Vyral app, so *you* hear them (every supported format — fixed 2026-11-07, see below).
- **Stream Sounds** — push the sound to the OBS browser source, so *viewers* hear it in the stream. This path works: the broadcast is the camelCase shape the page understands and the volume is honored (fixed 2026-08-15 — see [Browser Sources](browser-sources.md)).

Everything else on the page is a master volume slider, a server status panel with a **live** connected-browser-source count, and the browser-source URL panel with OBS setup steps. The browser source rides the **embedded web server**, so its port is whatever [Web Server & ngrok](../settings/web-server-ngrok.md) is configured to use (default 5000) — this page shows a read-only mirror of it. There is no audio device selection, no per-app routing, and no ducking — the page is only about *where* sounds play and *how loud*.

Local playback plays every supported format through WPF `MediaPlayer` (fixed 2026-11-07 — the old Windows `.wav`-only player is gone), and the volume sliders apply to it.

## User Guide

Open **Stream Tools → Audio Settings** in the sidebar (also reachable from the Tools hub card "Audio Settings").

### Sound Output card

- **Streamer Sounds** (toggle, on by default) — "Play sounds locally in the app (you hear them)." When on, every event sound also plays on your desktop through Vyral itself — every supported format (`.wav`/`.mp3`/`.ogg`/`.m4a`) plays locally with volume honored, one short-lived MediaPlayer instance per sound so simultaneous effects overlap.
- **Stream Sounds** (toggle, on by default) — "Send sounds to browser source (viewers hear them)." When on, event sounds are also broadcast over WebSocket to the OBS browser-source page, at the computed volume. See [Browser Sources](browser-sources.md) for the OBS setup.

At least one of the two toggles must be on for any sound to play at all; if both are off, sound playback is skipped entirely (SoundService.cs:302-307).

### Volume card

- **Master Volume** slider, 0–100 in steps of 10, shown as a percentage. This scales *all* event sounds. The final volume of an event sound is `MasterVolume% × per-event volume` — so a 50% master with a 100% event volume plays at half volume.
- The volume saves itself: about 600 ms after the slider settles, the value is persisted into the `AudioSettings` blob (read-modify-write, so the other fields survive). No Save press needed — the next sound played uses the new value because the settings are re-read from the database on every play.

### WebSocket Server card

- **Status / Connected Clients** — shows "Running" with a green dot and a **live** count of connected browser-source pages. The count polls `AudioWebSocketBroadcaster.ConnectedClientCount` every 2 seconds, so you can tell at a glance whether OBS (or any other open copy of the page) is attached.
- **Port** — a **read-only mirror** of the embedded web server's port, labeled "Managed in Web Server settings". The audio-ws endpoint and the browser-source page ride the same Kestrel server as the webhooks, so the port is owned by [Web Server & ngrok](../settings/web-server-ngrok.md) (default 5000). Change it there; a new port reaches the audio side after an app restart.
- **Restart Server** button — real. It stops and restarts the embedded web server (the webhook coordinator), reports success or a port-in-use failure, and refreshes the port mirror and browser-source URL from the port the server actually came up on (which is the port loaded at startup — a port changed in Web Server settings mid-session still needs the restart to be an app restart).

### Browser Source (OBS) card

- Shows the read-only URL `http://localhost:<web-server-port>/audio.html` (port 5000 unless you changed Web Server settings) with a **Copy URL** button (copies to clipboard and confirms with a dialog).
- Lists the four OBS setup steps (add a Browser Source, paste the URL, set 1920x1080, sounds play automatically). The full walkthrough — including prerequisites and troubleshooting — is in [Browser Sources](browser-sources.md).
- **Chat Feed overlay card** (1.1.0 wave 16) — the page also carries the URL for the chat-feed captions browser source (`http://localhost:<web-server-port>/chatfeed.html?count=5`, rebuilt from the same live port) with its own **Copy** button. Params and endpoint contract: [Browser Sources → Chat feed](browser-sources.md#chat-feed-chatfeedhtml).

### Test Sound and Save

- **Test Sound** — plays the *first* file (alphabetically) from your sound library at the current master volume, through the same pipeline as real events: `SoundService.PlaySoundFileAsync` re-reads the persisted `AudioSettings` blob on every play, so the Streamer/Stream output toggles gate the test exactly like real events. The result is honest (#490): the success log line fires only when the sound actually started on an enabled output; otherwise a warning says it did not play (the sound log carries the specific reason). If your library is empty it tells you to upload sounds first on the [Sounds Management](sounds.md) page.
- **Save Settings** — persists the two output toggles and the master volume (read-modify-write so nothing else in the shared blob is clobbered; the volume itself already auto-persisted), plus the port mirror as an informational value, then confirms with a "saved successfully" dialog.

## How It Works (Developer)

All state lives in one `AudioSettings` JSON blob stored under the Configs key `AudioSettings` in the per-profile database. The settings page and the playback engine each read/write that same blob:

- **Load** — `AudioSettingsViewModel.InitializeAsync` deserializes the blob into its observable properties, then resolves the port from `GetWebServerSettingsAsync()` (5000 fallback) to set `WebSocketPort` and `BrowserSourceUrl`, and starts the 2-second client-count polling timer (AudioSettingsViewModel.cs:95-129).
- **Save** — `SaveSettingsAsync` is a read-modify-write of the shared blob (the Sounds page and SoundService defaults share it): only `StreamerSoundsEnabled`, `StreamSoundsEnabled`, and `MasterVolume` are overwritten, plus the port mirror for information (`settings.WebSocketPort = _serverPort` — no runtime reader). It persists via `SetConfigValueAsync("AudioSettings", json)` (AudioSettingsViewModel.cs:140-176).
- **Consume** — `SoundService.GetAudioSettingsAsync` reads the same Configs key *on every play* (SoundService.cs:777-812), so there is no caching and no in-memory sync problem; unsaved UI edits simply have no effect until saved.
- **Client count** — a `DispatcherTimer` polls `AudioWebSocketBroadcaster.ConnectedClientCount` (the Kestrel `/audio-ws` client set) every 2 seconds and updates `ConnectedClients` (AudioSettingsViewModel.cs:217-228). Because the VM is a DI singleton, the timer is created once and disposed only at shutdown — negligible cost, but it ticks even while the page is not visible (KI-32).

Playback decisions in `SoundService.PlaySoundFileAsync` (SoundService.cs:335-443):

- If `StreamerSoundsEnabled` → `PlayLocalSoundAsync` on a background thread → `PlayWithMediaPlayer`: a per-playback WPF `MediaPlayer` on its own short-lived STA thread, every format, volume applied (SoundService.cs:846-952). The full playback still runs on that thread to the end of the sound; only the *start* outcome is awaited by the caller.
- If `StreamSoundsEnabled` → serialize the camelCase play payload (`{"type":"play","sound":...,"volume":0..1}`) and invoke the static `AudioWebSocketBroadcaster.BroadcastAsync` delegate, which the embedded Kestrel server points at all connected `/audio-ws` sockets. See [Browser Sources](browser-sources.md) for the full server side.
- Result (#459, tightened #490): `PlaySoundFileAsync` returns `Task<bool>` — true only when the sound started on at least one enabled output: the local player opened the file and began playing, and/or the browser-source broadcast was dispatched. A local `MediaFailed`/exception (or no start within 5 s) before playback begins counts as not played, instead of the old dispatch-only true; a failure partway through an already-started sound does not retract a true. False also covers an invalid/missing file, both toggles off, and stream-only playback with no broadcaster (it still never throws, so fire-and-forget callers are unchanged). The deck's Sound Play action and the workflow `play_sound` node map false onto their own failure surfaces instead of reporting success, and the Test Sound / preview buttons only log success on a true result (#490).

Volume math (SoundService.cs:317-320): final volume = `MasterVolume / 100f` × per-event volume (itself a 0–1 value read from `EventVolume_<Platform>_<event>`; see [Sounds Management](sounds.md)).

The page has no `IAudioWebSocketServer` dependency anymore — the commented-out field in AudioSettingsViewModel.cs:14 ("No longer needed") marks the transition from the legacy 8080 HttpListener server to Kestrel.

## Files & Code

| File | Role |
|---|---|
| [AudioSettingsViewModel.cs](../../src/VyralBot.UI/ViewModels/AudioSettingsViewModel.cs) | Page logic: load/save the `AudioSettings` blob, mirror the web-server port, live client-count poll, real server restart, test sound, copy URL |
| [AudioSettingsView.xaml](../../src/VyralBot.UI/Views/AudioSettingsView.xaml) | The page: Sound Output toggles, Volume card, WebSocket Server card, Browser Source (OBS) card, Test/Save buttons |
| [SoundService.cs](../../src/VyralBot.Core/Services/Audio/SoundService.cs) | Reads the blob on every play; gates local vs browser output; defines the `AudioSettings` DTO (SoundService.cs:958-964) |
| [ISoundService.cs](../../src/VyralBot.Core/Services/Audio/ISoundService.cs) | Service interface consumed by the page's Test Sound and by event triggers |
| [AudioWebSocketBroadcaster.cs](../../src/VyralBot.Core/Services/Audio/AudioWebSocketBroadcaster.cs) | Static delegate bridging SoundService broadcasts to the Kestrel server's WebSocket clients |
| [WebServerService.cs](../../src/VyralBot.Api/Services/WebServerService.cs) | The embedded Kestrel server (localhost, default port 5000) that serves the browser-source page and `/audio-ws` |

### The settings blob

The DTO is defined alongside SoundService (SoundService.cs:958-964) — note the DTO's port default of 8080, a leftover that never surfaces because the ViewModel always writes the resolved web-server port into it:

```csharp
public class AudioSettings
{
    public bool StreamerSoundsEnabled { get; set; } = true;
    public bool StreamSoundsEnabled { get; set; } = true;
    public int MasterVolume { get; set; } = 100; // 0-100
    public int WebSocketPort { get; set; } = 8080;
}
```

Saved as a read-modify-write (AudioSettingsViewModel.cs:145-156):

```csharp
// AudioSettingsViewModel.cs (excerpt) — only this page's fields are overwritten
var settings = await ReadAudioSettingsAsync();
settings.StreamerSoundsEnabled = StreamerSoundsEnabled;
settings.StreamSoundsEnabled = StreamSoundsEnabled;
settings.MasterVolume = MasterVolume;
settings.WebSocketPort = _serverPort; // informational mirror; no runtime reader
var settingsJson = JsonSerializer.Serialize(settings);
await _dataService.SetConfigValueAsync("AudioSettings", settingsJson);
```

### How the toggles gate playback

```csharp
// SoundService.cs:359-405 (excerpt) — read on every single play
var settings = await GetAudioSettingsAsync();

// Play locally for streamer (start outcome awaited after the broadcast leg, #490)
Task<bool>? localStart = null;
if (settings.StreamerSoundsEnabled)
{
    localStart = PlayLocalSoundAsync(filePath, volume);
}

// Send to browser source for stream
if (settings.StreamSoundsEnabled)
{
    var broadcastVolume = Math.Clamp(float.IsNaN(volume) ? 1f : volume, 0f, 1f);
    var payload = new { type = "play", sound = soundFile, volume = broadcastVolume };
    var json = System.Text.Json.JsonSerializer.Serialize(payload);   // camelCase by construction
    // Snapshot the static slot once (#257): the server stop path clears it.
    var broadcastAsync = AudioWebSocketBroadcaster.BroadcastAsync;
    if (broadcastAsync != null)
    {
        await broadcastAsync(json);
    }
    else
    {
        _logger.LogWarning("No AudioWebSocketBroadcaster available to broadcast audio event");
    }
}
```

### The port mirror

```csharp
// AudioSettingsViewModel.cs:429-440 — the port box is read-only, but the
// property still guards against programmatic drift: the port belongs to the
// embedded web server (Web Server settings), and the browser-source page
// derives its WebSocket and sound URLs from window.location, so it follows
// whatever port serves it.
partial void OnWebSocketPortChanged(int value)
{
    if (value != _serverPort)
    {
        _logger.LogWarning("Audio browser source port is managed by Web Server settings ({Port}). Reverting change ({Value}).", _serverPort, value);
        WebSocketPort = _serverPort;
    }
    BrowserSourceUrl = $"http://localhost:{_serverPort}/audio.html";
}
```

## Data & Settings

| Key | Store | Type | Meaning |
|---|---|---|---|
| `AudioSettings` | Configs table (per-profile SQLite) | JSON string | The whole page's state: `StreamerSoundsEnabled`, `StreamSoundsEnabled` (bool, default true), `MasterVolume` (0–100, default 100), `WebSocketPort` (int; informational mirror of the web-server port — DTO default 8080 never surfaces) |

Related settings that this page depends on but does not own:

- `WebServerSettings` (port, auto-start) — see [Web Server & ngrok](../settings/web-server-ngrok.md).
- `EventSound_<Platform>_<event>` / `EventVolume_<Platform>_<event>` Configs keys — see [Sounds Management](sounds.md).

## Status & Known Issues

Every item below is verified against the current code. See the [known issues ledger](../reference/known-issues.md) for app-wide context.

1. **Stream Sounds (viewer-side) works** — the broadcast is the camelCase `{"type":"play",...}` shape with volume honored. Full analysis in [Browser Sources](browser-sources.md). [known issues ledger](../reference/known-issues.md) (KI-4 resolved)
2. **Local playback supports every format** — fixed 2026-11-07: all formats (`.wav`, `.mp3`, `.ogg`, `.m4a`) play through WPF `MediaPlayer` on a short-lived STA thread, so the volume sliders apply locally too; the old wav-only `System.Media.SoundPlayer` path is gone (SoundService.cs:846-952). [known issues ledger](../reference/known-issues.md)
3. **The port follows Web Server settings** — the audio browser source and `/audio-ws` ride the embedded Kestrel server, so the port is whatever Web Server settings says (default 5000); this page mirrors it read-only, and a mid-session port change takes effect after an app restart (KI-16 resolved). [known issues ledger](../reference/known-issues.md)
4. **"Connected Clients" is live** — a 2-second poll of `AudioWebSocketBroadcaster.ConnectedClientCount` (AudioSettingsViewModel.cs:309-332); you can see whether OBS is attached from this page. [known issues ledger](../reference/known-issues.md)
5. **The client-count timer only stops at shutdown** — the VM is a DI singleton, so its polling timer runs for the whole process lifetime, visible page or not (negligible cost — KI-32). [known issues ledger](../reference/known-issues.md)
6. **"Restart Server" genuinely restarts the server** — it stops/starts the embedded web server via the webhook coordinator, reports the outcome, and refreshes the port mirror + browser-source URL (AudioSettingsViewModel.cs:237-283; KI-16 resolved). [known issues ledger](../reference/known-issues.md)
7. **No device selection, routing, or ducking** — "Audio" here means output destination and volume only; you cannot pick an output device (e.g. a VB-Cable) or duck music. Tracked as KI-50. [known issues ledger](../reference/known-issues.md)
8. **Test Sound depends on library contents** — it plays the alphabetically first file, whatever that is; it is not a dedicated test tone (AudioSettingsViewModel.cs:120-136). [known issues ledger](../reference/known-issues.md)
