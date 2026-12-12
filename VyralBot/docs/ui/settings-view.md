# Settings View

## Overview
XAML view for application settings with profile management, platform configuration, web server settings, and variables management.

## Source Files
- **XAML:** `src/VyralBot.UI/Views/SettingsView.xaml`
- **Code-behind:** `src/VyralBot.UI/Views/SettingsView.xaml.cs`
- **DataContext:** `SettingsViewModel`

## Features
- Category sidebar (Profile, Platforms, etc.)
- Profile CRUD (create, switch, delete)
- PIN entry dialogs
- Platform connection grid — honest availability (issue #97): Facebook/Rumble/TikTok are disabled "Coming Soon" cards; Discord routes to Discord Bots and OBS to the embedded OBS page (both live); Twitch/YouTube route to the Connections page; Kick opens its real settings page. Connected flags come from live `PlatformConnectionService.IsPlatformConnected`, not the DB row.
- Web server settings (via WebServerSettingsViewModel)
- Variables management (via VariablesViewModel)
- Notifications panel: master toggles for event messages in chat (`Notifications.ShowEventsInChat`), event sounds (`Notifications.EventSoundsEnabled`), do-not-disturb/focus mode (`Notifications.DoNotDisturb`, mutes event sounds + overlay alerts), and a Preview Notification button — see `docs/features/settings-system.md`
- Stream FX panel: lights provider (Hue/Webhook — provider **None** is the lights kill switch: it blocks every path when saved and stops a running Hue flash, restoring the lights)) with bridge Discover/Pair, flash defaults incl. the streamer-editable flash cooldown (s) and power debounce (ms) guardrail fields, Stream Deck action links, and the `!flashlights`/`!lightson`/`!lightsoff`/`!streamdeck` command reference (the test-flash button is exempt from the live-stream/selection gates — see the Device guardrails section in `docs/services/stream-effects-lights.md`) (qualified in the panel as Discord mod channels only — Twitch/Kick/YouTube chat replies that the command runs only in Discord mod channels) — see `docs/services/stream-effects-lights.md`. The Hue app key and webhook bearer token are masked PasswordBoxes driven from code-behind (`HueAppKeyBox_PasswordChanged`, `WebhookTokenBox_PasswordChanged`), like the PIN boxes.

## All Files
| File | Description |
|------|-------------|
| `src/VyralBot.UI/Views/SettingsView.xaml` | Settings view XAML |
| `src/VyralBot.UI/Views/SettingsView.xaml.cs` | Code-behind |
