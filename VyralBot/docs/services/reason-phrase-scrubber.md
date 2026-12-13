# Reason Phrase Scrubber (shared Core helper)

File: `VyralBot/src/VyralBot.Core/Services/Security/ReasonPhraseScrubber.cs`
(issue #189, follow-up to #178/#161; percent-encoded-space separators
added by issue #204).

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

Issue #204 adds the percent-encoded-space forms (`%20`/`%09`) as separators
of the same kind: glued inside one token (`token%20…`, `Bearer%20…`),
repeated or mixed (`token%20%20…`, `token%09%20…`), or standing alone
between the name/scheme and a spaced value (`token %20 …`,
`Bearer %20…`). A literal space after a bare sensitive word stays benign
(`Token Expired` passes), but the encoded form glued in one token is an
assignment shape, so `token%20…` is dropped whole; percent-encoded spaces
between non-sensitive words (`Bad%20Request`) are left untouched. Encoded
spaces around a bare auth scheme in the #205 empty-assignment skip
(`Authorization: %20Bearer …`, `Authorization:Bearer%20 …`) are stripped
the same way, so the scheme still continues the skip to its own value.

## Callers

| Caller | Echo |
|---|---|
| `HttpRequestNode` (`VyralBot.Workflows/Nodes/HttpNode.cs`, `ScrubReasonPhrase` delegate with `MaxReasonPhraseLength`) | non-2xx node error alongside the numeric status |
| `DiscordService.ValidateTokenAsync` (`VyralBot.Integrations/Discord/DiscordService.cs`) | `HTTP {Status} {Reason}` rejection log warning |
| `HueLightsClient.SanitizeBridgeDescription` (`VyralBot.Integrations/Lights/HueLightsClient.cs`, issue #216) | Hue error-in-200 bridge description surfaced in flash/power failure strings (transport failures there use a generic reason instead — see `stream-effects-lights.md`) |

A grep-audit regression test (`ReasonPhraseScrubbing189Tests`) pins every
`.ReasonPhrase` echo in `src/` to a `Scrub…` call on the same line, so a new
raw echo cannot creep in.

## Testing

- `tests/VyralBot.UI.Tests/HttpRequestNodeSecurityTests.cs` — #161 cases plus
  the #189 exotic-separator theory (28 variants, including the #205
  spaced-scheme and #204 percent-encoded-space cases) and benign-phrase theory,
  driven through `HttpRequestNode`'s fake-handler seam; asserts the error
  keeps `500` but never the secret marker.
- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing189Tests.cs` — direct helper
  tests (benign unchanged, exotic redacted, null/empty, 128-char cap), the
  Discord call-site pin, and the whole-`src/` audit.
- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing205Tests.cs` — #205 spaced
  auth-scheme value after an empty assignment (`Authorization: Bearer …`,
  `token: Bearer …`) redacted without swallowing a trailing benign word.
- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing204Tests.cs` — #204 direct
  helper tests: every glued/repeated/spaced `%20`/`%09` credential variant
  redacted, benign phrases (literal-space and non-sensitive encoded-space)
  unchanged.

Note: this is deliberately distinct from `CrashReport.Scrub`
(`VyralBot.UI/Services/CrashReport.cs`), which redacts secrets from exception
text for crash reports; the reason-phrase helper keeps benign server text
readable because it is surfaced next to a status code in errors/logs.
