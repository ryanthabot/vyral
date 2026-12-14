# Command Marketplace & Sharecodes

## What it is

Community sharing of flow-editor commands. GitHub (`ryanthabot/vyral` by
default) is the read-only store; a BotGhost webhook relay holds the GitHub
write token, so the app never stores repository credentials.

- **Share (export):** flow editor ▸ EXPORT ▸ online code (`VYRAL-XXXXXXXXXX`
  sharecode, copied to clipboard, published via BotGhost), offline code
  (`VYRAL1-…` self-contained gzip+base64 paste) or classic `.flow.json` file.
- **Browse/import:** Commands page ▸ MARKETPLACE overlay (listing grouped by
  category, search, thumbs up/down, IMPORT per row) or IMPORT CODE (paste
  sharecode / offline code / URL, or pick a `.flow.json` file).
- **Import semantics:** an import loads the flow into the editor as a fresh
  working copy — nothing is persisted until the user presses SAVE. "Uninstall"
  is therefore just deleting the resulting workflow on the Commands page;
  there is no separate installed-state tracking. Imports always arrive
  **disabled**: the document's `enabled` flag is stripped on import (in the
  `ParseDocument` sanitizer and again in `TryImportSnapshot`), so the
  streamer must review the flow and enable it deliberately before saving.
  Opening the streamer's own saved workflow, draft restore and undo are
  unaffected and keep their stored `Enabled` value.

## Key files

| Piece | Location |
|---|---|
| Service + settings + share docs | `src/VyralBot.UI/Services/MarketplaceService.cs` |
| Portable `.flow.json` (de)serializer | `src/VyralBot.UI/Services/FlowSnapshotService.cs` |
| Listing VM | `src/VyralBot.UI/ViewModels/MarketplaceViewModel.cs` |
| Listing view (overlay in CommandsView) | `src/VyralBot.UI/Views/MarketplaceView.xaml(.cs)` |
| Export chooser / paste box / share form | `Views/ExportCodeDialog`, `Views/ImportCodeDialog`, `Views/ShareCommandDialog` |
| Tests | `tests/VyralBot.UI.Tests/MarketplaceServiceTests.cs`, `MarketplaceCappedReadTests.cs` (download ceilings #449; escaping cap + single-deadline bounds #493) |

## What a share contains

The whole editor snapshot via `FlowSnapshotService.BuildDocument`: trigger
(type, command name/prefix, platform filter `platforms`, mod tier
`minimumTier`), options (cooldown / permission / channel restriction /
DM-only / guild-only / NSFW), typed parameters, all nodes (blockType,
position, full config — the ~35 block parameter sets) and the `connections`
array. Per-install data is intentionally NOT shared: `BotId` scope, usage
counters (`UsageCount`/`LastUsedAt`) and workflow ids are re-created on import.

## Import safety (wave 4 hardening)

All import surfaces (offline code, online sharecode, file) funnel through
`FlowSnapshotService.ParseDocument`, which now sanitizes every document:

- **Always disabled:** the document's `enabled` flag is forced to `false` —
  an imported flow is an inert draft until the streamer reviews and enables
  it deliberately.
- **Fresh identity (issue #85):** the document's top-level `id` is discarded
  and replaced with a new GUID-N (in the sanitizer and again in
  `TryImportSnapshot`), so an import can never overwrite an existing workflow
  row on SAVE, tamper Discord component children via the `vyralwf:{id}:`
  prefix, or steer the autosave draft path outside the drafts folder. As
  defense in depth, `FlowEditorViewModel.DraftPathFor` flattens any
  separator/rooted characters in an id to `_` and verifies the resolved path
  stays directly inside `FlowDrafts` before it writes, reads or deletes a
  draft (plain GUID/`unsaved` ids keep their historic `{id}.json` name).
  Covered by `ImportedWorkflowIdTraversalTests`.
- **Node-type whitelist:** only palette blocks (`BlockCatalog`) plus the
  legacy/canvas types `switch`, `loop_after`, `loop_body`, `comparison_case`,
  `comparison_else`, `menu_start`, `button_start` survive; unknown types are
  dropped and their dangling routing refs (next/true/false/error/cases,
  entry/error-handler pins) cleared. An imported flow can never inject a node
  type this build cannot render or execute.
- **Ceilings:** ≤ `MaxImportNodes` (500) nodes or the document is rejected;
  ≤ 100 options / 100 parameters / 64 config keys per node / 100k chars per
  config value (clamped); node ids ≤ 256 chars, duplicates dropped.
- **Offline codes:** input capped at 4 MB text and decompression is bounded
  (gzip bombs fail instead of expanding into memory).
- **Share documents:** `SchemaVersion` > current (1) or a > 4 MB flow payload
  is refused.
- **Download ceilings (issues #449/#493):** command/rating files are read
  through a capped stream read (`MaxDownloadBytes` = 25,048,576 bytes —
  sized for the worst-case transport of a largest-legitimate document: a
  4M-char flow at 6 bytes/char worst-case `\uXXXX` escaping = 24,000,000
  bytes + 1 MiB wrapper allowance) and the GitHub contents listing /
  rating-SHA responses through `MaxListingBytes` (8 MiB); an over-ceiling
  body stops being read at the cap and is treated as unreadable (entry
  skipped / stale listing kept), never buffered whole first — the decoded
  4M-char flow ceiling still applies after the read, so hostile documents
  stay bounded at both layers. Every marketplace request runs under ONE
  linked deadline CTS created before the send and covering send + body read
  (30 s, issue #493 — before, a fresh body-read window restarted after the
  headers and stacked to ~2× the bound). The BotGhost error body is likewise
  read bounded (16 KB → 4k chars, under the request deadline with a 5 s
  sub-bound) before it reaches the log.
- **Errors:** UI messages come from `MarketplaceService.DescribeImportError`
  (offline / timeout / generic) — raw exception text is never surfaced;
  details go to the log only.

## Export fidelity (wave 4)

`BuildDocument` now round-trips every snapshot field: top-level `description`
and `enabled`, trigger `platforms` (wave 2) and `minimumTier`, positions,
full node configs and all routing. `enabled` is exported faithfully but
stripped on import (see Import safety) — the flag describes the author's
copy, not execution authority for the importer. Covered by
`FlowSnapshotRoundTripFidelityTests`, `FlowSnapshotServiceTests` and
`ImportedWorkflowEnabledTests`.

## Store robustness

- `HttpClient`: static, 30 s timeout, `UserAgent: VyralBot-Marketplace`; each
  request additionally runs under one linked 30 s deadline CTS covering the
  send and the body read together (issue #493).
- Listing is cached 10 minutes (`MarketplaceService.ListAsync`) — reopening
  the marketplace overlay does not refetch; REFRESH re-reads.
- `ListAsync` never throws: it returns `MarketplaceListing(Entries, Error)`
  so the UI distinguishes an empty store from offline/rate-limited
  (HTTP 403/429 shows "rate-limited, cached commands shown" + retry hint;
  network failures keep stale cache). The listing view shows a retry banner
  via `MarketplaceViewModel.HasLoadError`.
- Per-entry fetch failures are skipped and logged (warning), never fatal.

## Secrets

The BotGhost API key is stored per profile (`Configs: Marketplace.ApiKey`,
plain config key today) and masked in a `PasswordBox` —
`MarketplaceView.xaml.cs` syncs it manually (PasswordBox is not bindable) and
re-seeds the box whenever the settings object is reloaded. Webhook URLs and
the key are never logged.
