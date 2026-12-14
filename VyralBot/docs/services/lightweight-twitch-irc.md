# Lightweight Twitch IRC Client

## Overview
Custom WebSocket-based Twitch IRC client. Replaces TwitchLib.Client for lower overhead. Handles IRC protocol parsing, badge extraction, and keep-alive.

## Source Files

### LightweightTwitchIrc
- **File:** `src/VyralBot.Integrations/Twitch/LightweightTwitchIrc.cs` (~377 lines)
- **Namespace:** `VyralBot.Integrations.Twitch`
- **Class:** `sealed class LightweightTwitchIrc : IDisposable`
- **Constructor:** `ILogger<LightweightTwitchIrc>`

### WebSocket Connection
- Uses `System.Net.WebSockets.ClientWebSocket`
- Connects to `wss://irc-ws.chat.twitch.tv:443`

### Public Properties
- `string Username` — authenticated username
- `string Channel` — joined channel
- `bool IsConnected` — WebSocket connection state

### Public Events
- `MessageReceived` — fires with `TwitchMessageEventArgs` (Username, Message, Channel, IsModerator, IsSubscriber, IsVip, IsBroadcaster, Badges dictionary)
- `Connected` — fires on successful IRC connection
- `Disconnected` — fires on WebSocket close
- `AuthenticationFailed` — fires on NOTICE login failure

### Public Methods
- `ConnectAsync(string username, string oauthToken, string channel)` — sends PASS, NICK, CAP REQ (twitch.tv/tags, twitch.tv/commands), JOIN, then starts read + keepalive tasks
- `SendMessageAsync(string message)` — sends PRIVMSG to joined channel. **Throws
  `InvalidOperationException`** when not connected, when the socket is no longer
  open by send time, or when the WebSocket send faults (wrapped, inner preserved)
  — #458: a message that never left the socket is never reported as sent. The
  internal raw send (`SendRawAsync`) rechecks socket state and throws the same
  way; only the keep-alive PING and PONG reply use the best-effort wrapper
  (`SendRawBestEffortAsync`, logs and swallows) so a failed protocol send can
  never kill the keep-alive/receive loops. The connect handshake
  (PASS/NICK/CAP/JOIN) uses the throwing path, so a socket dying mid-auth fails
  the connect instead of silently skipping JOIN. All sends (chat, PING, PONG,
  handshake) are additionally **serialized** on a per-socket gate (`_sendGate`,
  #492) — a WebSocket allows only one outstanding send, and chat/PING/PONG
  senders run on independent paths — and a queued send rechecks socket
  openness after acquiring the gate, so one that waited on a dying socket
  fails honestly at the recheck instead of being written to it.
- `Disconnect()` — cancels background tasks, disposes
- `Dispose()` — closes WebSocket gracefully (CloseOutputAsync)

### Internal Implementation
- `ReadMessagesAsync()` — continuous read loop using `ArrayPool<byte>` for buffer management
- `ProcessIrcMessage(string)` — parses IRC message format, extracts tags (badges, display-name, mod, subscriber, etc.), handles PRIVMSG, PING (sends PONG), NOTICE
- `KeepAliveAsync()` — sends PING every 60 seconds to maintain connection (best-effort send, #458)
- `SendRawAsync(string)` — throwing raw send (serialized on `_sendGate`, rechecks socket state before and after acquiring the gate, propagates faults)
- `SendRawBestEffortAsync(string)` — best-effort raw send for PING/PONG only (logs a warning and swallows)

### TwitchMessageEventArgs
- `string Username`
- `string Message`
- `string Channel`
- `bool IsModerator`
- `bool IsSubscriber`
- `bool IsVip`
- `bool IsBroadcaster`
- `Dictionary<string, string> Badges`

## All Files
| File | Description |
|------|-------------|
| `src/VyralBot.Integrations/Twitch/LightweightTwitchIrc.cs` | WebSocket IRC client (377 lines) |
