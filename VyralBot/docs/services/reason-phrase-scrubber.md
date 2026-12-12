# Reason Phrase Scrubber (shared Core helper)

File: `VyralBot/src/VyralBot.Core/Services/Security/ReasonPhraseScrubber.cs`
(issue #189, follow-up to #178/#161).

## Overview

**Purpose:** scrub a server-supplied HTTP `ReasonPhrase` before it is echoed
into an error message or a log line, so a hostile/buggy server cannot smuggle
credential-like material into node errors, workflow logs or chat (golden rule
4: never log secrets), while the numeric status code and benign phrases
survive untouched.

**Pattern:** static utility (no DI registration; both consumers already
reference Core).

## Methods

| Method | Purpose |
|---|---|
| `Scrub(string? reasonPhrase, int maxLength = DefaultMaxLength)` | Full scrub of one reason phrase (below); `DefaultMaxLength = 128` |
| `ScrubUrlTokens(string text)` | Strip user-info/query/fragment from every `scheme://…` token in free text (also used by `HttpRequestNode.ScrubMessage` for transport-error messages) |

`Scrub` steps, in order:

1. Control chars become spaces; empty/whitespace-only input yields empty.
2. Embedded `scheme://…` URLs lose user-info/query/fragment
   (`ScrubUrlTokens`).
3. A bare `?`/`#` (or percent-encoded `%3F`/`%23`) truncates the rest.
4. Credential-shaped assignments are dropped (below).
5. Whitespace is collapsed, the result trimmed and capped at `maxLength`.

Credential shapes recognised (#189): a sensitive name (`token`, `password`,
`passwd`, `secret`, `api-key`, `auth`, `authorization`, `cookie`, `session`,
`credentials`, `key`, `pass`, …) or an auth scheme (`Bearer`/`Basic`/`OAuth`)
with **any** separator — `=`, `:`, `;`, `,` glued to the value or spaced
around it (`token = …`, `token: …`), the percent-encoded forms (`%3D`,
`%3A`, `%3B`, `%2C`, either hex case, including percent-encoded characters in
the name itself, e.g. `access%5Ftoken`), segment-glued forms
(`token;VALUE`), and quoted values (`token:"…"`, `"token":"…"`). A bare
sensitive word with no separator is **not** dropped (`Token Expired`,
`Key Not Found` pass through), and neither is a benign colon
(`Bad Request: missing field`); only the auth schemes drop their following
spaced value (`Bearer <value>`, `Basic <value>`). The skip also continues
through a scheme that is itself the spaced value of an empty assignment
(`Authorization: Bearer <value>`, `token: Bearer <value>`, #205), so the
scheme's own spaced value is dropped too — while a trailing benign word
after the value survives.

## Callers

| Caller | Echo |
|---|---|
| `HttpRequestNode` (`VyralBot.Workflows/Nodes/HttpNode.cs`, `ScrubReasonPhrase` delegate with `MaxReasonPhraseLength`) | non-2xx node error alongside the numeric status |
| `DiscordService.ValidateTokenAsync` (`VyralBot.Integrations/Discord/DiscordService.cs`) | `HTTP {Status} {Reason}` rejection log warning |

A grep-audit regression test (`ReasonPhraseScrubbing189Tests`) pins every
`.ReasonPhrase` echo in `src/` to a `Scrub…` call on the same line, so a new
raw echo cannot creep in.

## Testing

- `tests/VyralBot.UI.Tests/HttpRequestNodeSecurityTests.cs` — #161 cases plus
  the #189 exotic-separator theory (20 variants) and benign-phrase theory,
  driven through `HttpRequestNode`'s fake-handler seam; asserts the error
  keeps `500` but never the secret marker.
- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing189Tests.cs` — direct helper
  tests (benign unchanged, exotic redacted, null/empty, 128-char cap), the
  Discord call-site pin, and the whole-`src/` audit.
- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing205Tests.cs` — #205 spaced
  auth-scheme value after an empty assignment (`Authorization: Bearer …`,
  `token: Bearer …`) redacted without swallowing a trailing benign word.

Note: this is deliberately distinct from `CrashReport.Scrub`
(`VyralBot.UI/Services/CrashReport.cs`), which redacts secrets from exception
text for crash reports; the reason-phrase helper keeps benign server text
readable because it is surfaced next to a status code in errors/logs.
