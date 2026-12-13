# Discord DM Predicates

## Overview
Single shared helper for the Discord DM checks that used to be duplicated
(in three diverged shapes) across `ChatViewModel`'s handler blocks. Extracted
in issue #258 (tech-debt-9) as a surgical change — `ChatViewModel.cs` itself
was not rewritten. Each call-site context keeps its exact pre-extraction
semantics; the differences are deliberate and pinned by
`tests/VyralBot.UI.Tests/DiscordDmPredicateTests.cs`. Do not "simplify" the
contexts into one another.

## Source File
- **File:** `src/VyralBot.UI/Services/DiscordDmPredicates.cs`
- **Namespace:** `VyralBot.UI.Services`
- **Type:** `internal static class DiscordDmPredicates` (visible to tests via
  the UI project's `InternalsVisibleTo`)

## Predicates by call-site context

| Method | Used by | Semantics (preserved verbatim) |
|---|---|---|
| `IsDiscordDmMessage(ChatMessageReceivedEvent, string?)` | `ChatViewModel.OnChatMessageReceivedAsync` | `resolvedDmChannelId != null \|\| (Platform == "Discord" && Channel == "DirectMessage")` — cross-platform event, so the platform leg matters; no guild leg (that event type has no `GuildName`). |
| `IsDiscordDm(DiscordChatMessageEvent)` | `ChatViewModel.OnDiscordChatMessageReceivedAsync` (computed once, reused for remember-origin, the auto-mod skip and DM-conversation routing) | `Channel == "DirectMessage" \|\| string.IsNullOrEmpty(GuildName)` — Discord by construction, so no platform leg; the guild-name leg is a DM fallback. |
| `HasGuildId(DiscordChatMessageEvent)` | `ChatViewModel.TryHandleStreamEffectCommandAsync` guild-only gate | `!string.IsNullOrEmpty(GuildId)` — identity-based guild presence. Deliberately **not** `!IsDiscordDm(...)`: a message with a guild id but an empty guild name passes here while `IsDiscordDm` calls it a DM. |

## Notes
- All channel/platform comparisons are ordinal case-insensitive with **no
  trimming**, exactly as the previous inline copies behaved. (A whitespace-only
  guild name / guild id does not count as empty — `IsNullOrEmpty`, not
  `IsNullOrWhiteSpace`.)
- The `"DirectMessage"` channel-name literal now lives only in this helper.
  `DiscordService` assigns that stable name to DM channels (and to unnamed
  channels) when publishing both event shapes.
- `WorkflowTriggerService` has its own trimming `IsDirectMessageChannel`
  check for workflow DM/guild scoping; different event shape and semantics,
  intentionally out of scope for the #258 extraction.
