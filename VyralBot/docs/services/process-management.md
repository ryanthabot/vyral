# Process Management

## Overview
External process management services. The ProcessManagement directory exists but details should be verified against current implementation.

## Source Files

### ProcessManagement Directory
- **Path:** `src/VyralBot.Core/Services/ProcessManagement/`

## Note
This service area may contain utilities for managing external processes (e.g., ngrok tunnel). Check the directory for current files.

The ngrok tunnel agent (`NgrokService`, VyralBot.Api) is started through
`IProcessManager.StartProcessAsync` and killed via `KillProcessAsync`, so it is
tracked and covered by the shutdown kill-all. The short-lived
`ngrok version` install probe goes through the manager too: both pipes are
drained from spawn, the exit wait is bounded at 5 s, and a hung probe is
killed through the manager instead of leaking a tracked child. The tunnel's
redirected stdout/stderr are drained by background pumps for the life of the
tunnel (Debug-level logging only) — an undrained pipe fills its OS buffer
and blocks the ngrok agent mid-stream.
