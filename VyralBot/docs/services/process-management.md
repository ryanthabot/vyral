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
`ngrok version` install probe goes through the same manager (async probe:
stdout/stderr reads start before a bounded 5 s wait, a hung probe is killed
via the manager, and the post-exit drain is bounded by the same deadline so
a pipe held open by a grandchild cannot hang it) — no process in
`NgrokService` bypasses `IProcessManager`.
The tunnel's stdout/stderr are drained by background pumps for the life of
the process (Debug-level logging only); an undrained pipe fills, ngrok
blocks on write, and the tunnel silently stalls mid-stream while still
reporting connected.
