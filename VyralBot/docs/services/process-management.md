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
`ngrok version` install probe is implemented once in **`NgrokVersionProbe`**
(`src/VyralBot.Core/Services/ProcessManagement/NgrokVersionProbe.cs`) and
shared by all three call sites — `NgrokService`, `WebServerSettingsViewModel`
and `NgrokSetupWizardViewModel` (issue #152 consolidation; do not re-add
per-site copies). It goes through the same manager (async probe: stdout/stderr
reads start before a bounded 5 s wait, a hung probe is killed via the manager,
and the post-exit drain polls stdout-buffer progress once the process has
exited — stopping when stable after observed growth (issue #224's short
grace), but extending while the buffer is still growing or nothing has been
captured yet up to a 3 s hard cap, so a version line delayed by thread-pool
starvation is not missed and a silent or continuously growing pipe still
terminates at the cap (pinned by issue #339)
(issue #315) — so a pipe held open by a grandchild cannot stretch the probe
to ~7 s; a hung probe still
gets the full 5 s exit budget, is killed via the manager, and owes its 2 s
teardown observation) — no process in `NgrokService` bypasses `IProcessManager`.
The tunnel's stdout/stderr are drained by background pumps for the life of
the process (Debug-level logging only); an undrained pipe fills, ngrok
blocks on write, and the tunnel silently stalls mid-stream while still
reporting connected.
