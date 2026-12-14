# Reason Phrase Scrubber (shared Core helper)

File: `VyralBot/src/VyralBot.Core/Services/Security/ReasonPhraseScrubber.cs`
(issue #189, follow-up to #178/#161; percent-encoded-space separators
added by issue #204; `%0B`/`%0C` and double-encoded separators added by
issue #234; repeated separator runs and triple-encoded separators added
by issue #250; quadruple-encoded separators and the pinned
quintuple-and-beyond accepted-risk bound added by issue #307; glued
separator runs added by issue #328, continuation shapes fixed and pinned
by issue #339; compound bare-tail names added by issue #344; shared
lights failure-text scrubbing built on it by issues
#216/#249; source-audit bypass hardening — raw-string holes and
whitespace-split member access — by issue #293; all-separators segment
scan added by issue #308; bounded repeated decoding of encoded
letters inside sensitive names/auth schemes added by issue #350;
run-adjacent bare tails and word-boundary sensitive-key matching
added by issue #362; prefix-glued lowercase credential names pinned
as the accepted-risk bound by issue #370; Unicode-whitespace,
multi-encoded `?`/`#`/`@` delimiters and `\uXXXX` escapes added by
issue #369; quadruple-encoded backslash (`%5C`) letter budget
corrected by issue #383; continuation re-arm narrowed to run/wrapped
shapes by issue #372 and extended to bare sensitive key names and
non-final bare-tail segments by issue #432; the plain-glued-segment
junk over-skip bound of that rule pinned as accepted risk by
issue #452; bare-userinfo delimiter picks the last '@' so an encoded
'@' inside the password cannot leak it, issue #431).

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
3. A bare `?`/`#` (or percent-encoded `%3F`/`%23`, laddered to quadruple encoding per issue #369) truncates the rest.
4. Credential-shaped assignments are dropped (below).
5. Whitespace is collapsed, the result trimmed and capped at `maxLength`.

Credential shapes recognised (#189): a sensitive name (`token`, `password`,
`passwd`, `secret`, `api-key`, `auth`, `authorization`, `cookie`, `session`,
`credentials`, `key`, `pass`, …) or an auth scheme (`Bearer`/`Basic`/`OAuth`)
with **any** separator — `=`, `:`, `;`, `,` glued to the value or spaced
around it (`token = …`, `token: …`), the percent-encoded forms (`%3D`,
`%3A`, `%3B`, `%2C`, either hex case, including percent-encoded characters in
the name itself, e.g. `access%5Ftoken`), their double-encoded forms
(`%253D`, `%253A`, `%253B`, `%252C`, #234), triple-encoded forms
(`%25253D`, `%25253A`, `%25253B`, `%25252C`, #250) and quadruple-encoded
forms (`%2525253D`, `%2525253A`, `%2525253B`, `%2525252C`, #307),
segment-glued forms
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

Issue #234 extends the encoded-whitespace set with `%0B` (vertical tab) and
`%0C` (form feed) as separators of the same kind, and recognises one extra
level of percent-decoding for separator detection: the double-encoded
forms (`%2520`/`%2509`/`%250B`/`%250C` for whitespace, `%253D`/`%253A`/
`%253B`/`%252C` for punctuation) delimit, stand alone, lead a value, and
wrap a bare auth scheme exactly like their single-encoded forms. Encoded
separators between non-sensitive words (`Bad%0BRequest`, `Bad%2520Request`)
are left unchanged.

Issue #250 extends the bound by one more level — two extra re-encoding
layers in total — and treats repeated separator runs as one separator. The
triple-encoded forms (`%252520`/`%252509`/`%25250B`/`%25250C` for
whitespace, `%25253D`/`%25253A`/`%25253B`/`%25252C` for punctuation)
delimit, stand alone, lead a
value, and wrap a bare auth scheme like their single-/double-encoded
forms. A repeated standalone separator run (`token %3D%3D …`,
`token %253D%253D …`, mixed single-/double-/triple-encoded or literal,
after a bare sensitive key, after an auth scheme, or in the #205
empty-assignment skip continuation) is one separator, so the spaced value
after it is dropped. The decode step stays bounded (recognised escape
lengths are 3, 5 or 7 chars; there is no decode loop), so quadruple-encoded
forms stayed untouched at that point, and encoded separators between
non-sensitive words (`Bad%252520Request`, `Bad%3D%3DRequest`) are left
unchanged.

Issue #307 extends the bound one further level — three extra
re-encoding layers in total, recognised escape lengths 3, 5, 7 or 9
chars — after a held review finding that the sensitive-key
quadruple-encoded shapes (`token%2525253D…`, `token%25252520…`,
`Bearer%25252520…`) leaked their value with the bound documented only
in a code comment. The quadruple-encoded forms
(`%25252520`/`%25252509`/`%2525250B`/`%2525250C` for whitespace,
`%2525253D`/`%2525253A`/`%2525253B`/`%2525252C` for punctuation) now
delimit (segment splitting), stand alone as one repeated/mixed
separator run, lead a spaced value, and wrap a bare auth scheme exactly
like their shorter-encoded forms, at every recognition site. The new
cap is quintuple-encoded-and-beyond (`%25252525XX`): still bounded by
construction with no decode loop, so those forms stay untouched even
next to a sensitive key — an accepted-risk bound now pinned from both
sides in tests (quadruple redacted, quintuple pass-through asserted),
so extending or shrinking the bound signals in the test suite instead
of silently changing security behaviour. Encoded separators between
non-sensitive words at any depth (`Bad%25252520Request`,
`Bad%2525252520Request`) are still left unchanged.

Issue #328 closes the glued form of that run: a separator run attached to
the sensitive name itself (`token== …`, `token:= …`, `token:: …`,
`token%3D%3D …`, mixed literal/encoded runs, and runs spanning a segment
delimiter such as `token;== …`) is one separator. Finding the assignment
consumes the whole run, so a run-only remainder — or a run before a bare
auth scheme (`token==Bearer …`) — still arms the skip of the spaced value
(#205 shapes preserved), and a separator-run or separator-wrapped-scheme
segment at the end of a multi-segment token (`token;== …`,
`token;==Bearer …`) does the same. A run before a glued value
(`token==SECRET`, `Bearer:SECRET`) drops only that token: the following
benign word is never over-skipped. Runs between non-sensitive words
(`Bad==Request`, `foo;== bar`) are left unchanged.

Issue #308: every assignment separator in a segment is scanned, not just
the earliest. The key for each separator is the name run immediately
before it, and the first sensitive assignment wins — an earlier
non-sensitive separator (`foo:` in `foo:token=…`, `error:` in
`{"error":"token=…"}`) no longer abandons the segment. Sensitivity is the
union of that preceding-run key and the leading-run key of the whole
prefix, so a sensitive name broken by a quote/dot before a second name
run (`token."foo"=…`) still counts (review of the #308 PR). A bare
sensitive key or auth scheme glued after a non-sensitive separator
(`foo:token <value>`, `foo:Bearer <value>`) likewise drops the token and
its spaced value, as does a glued separator-run assignment value
(`token== <value>`, `foo:token%3D%3D <value>`), which counts as empty.
Non-sensitive assignments stay untouched
(`foo:bar=baz`, `Bad Request: missing field`).

Issue #350: letters inside the sensitive name / auth scheme itself are
percent-decoded up to the same quadruple bound as the separators
before recognition — bounded to four passes of the single-pass
decode, recognition-only. Double-encoded key letters that previously
leaked (`t%256Fken=…`, `tok%2565n=…`, `secr%2565t=…`, `%2574oken=…`,
`api%255Fkey=…`, and their triple/quadruple spellings) now redact at
every key-extraction site (preceding-run key, leading-run key, bare
tail, multi-segment/bare key), and auth-scheme letters are decoded
before comparison at every scheme site, so even single-encoded
schemes (`Bear%65r <value>`, `%42earer`, `B%61sic`, `OA%75th`) and
their empty-assignment continuations (`token: Bear%65r <value>`,
`Authorization: Bear%65r <value>`) drop the spaced credential — in
`Scrub` and, by delegation, in `LightsFailureSanitizer.ScrubDescription`.
Because decoding is recognition-only and never builds output, benign
text that merely contains encoded text (`Bad%256FRequest`) and
quadruple-encoded separators between non-sensitive words stay
byte-identical, and quintuple-encoded name/scheme letters stay past
the bounded quadruple cap (accepted risk, pinned from both sides in
`ReasonPhraseScrubbing350Tests`).

Issue #339 pins the continuation shapes probed during the #328 review and
closes the two remaining leak sites of the same family: a multi-segment
credential token consumed as an empty assignment's spaced value
(`Authorization: token;== …`, `token: token;==Bearer …`) or glued after a
bare sensitive key (`token :token;== …`, `token =token;==Bearer …`) still
expects its own spaced value when it ends in a separator run or a wrapped
bare scheme, so the skip continues through it exactly as through a bare
scheme — while a glued value inside that token (`Authorization:
token==SECRET trailing`) does not re-arm the skip, so the following benign
word survives.

Issue #344: the bare-tail check also recognises a compound sensitive name
as the trailing segment after a non-sensitive separator —
`foo:access_token <value>`, `a:b:client_secret <value>`, delimited
(`access-token`, `access.token`), camelCase (`accessToken`) and
percent-encoded-name (`access%5Ftoken`) forms, with single- through
quadruple-encoded separators before the tail and encoded-whitespace
separators after it, plus the spaced-separator / spaced-auth-scheme
continuations (`foo:access_token : <value>`, `foo:access_token Bearer
<value>`). Non-sensitive trailing words stay untouched
(`foo:access denied`), and glued values never over-skip (`Bearer:SECRET
…`, `token;==SECRET … trailing`).

Issue #362 completes that family and tightens the matching behind it.
(1) A sensitive tail immediately after a separator run — no space —
scrubs its spaced value (`foo==access_token <value>`, `foo:=…`,
`foo%3D%3D…`, `foo;==access_token <value>`, `foo==accessToken`, glued
`accesstoken`) when the tail's trailing word segment is itself
sensitive, including through the empty-assignment and spaced-key
continuations (`Authorization: foo==access_token <value>`,
`token :foo==access_token <value>`); the same trailing-segment rule
applies to a later multi-segment segment already after a dropped
sensitive segment (`access_token;SECRET… trailing` keeps the following
benign word, while the first sensitive segment keeps the original
behaviour, `foo;password_hint <value>`). A run tail that is a glued
value (`token;==SECRET… trailing`, #328) still never over-skips.
(2) Sensitive-key matching is word/segment-boundary aware at every
recognition site (preceding-run key, leading-run union, bare tail,
multi-segment bare key, bare key token) instead of substring-contains:
keys are split into pieces on `_`/`-`/`.` and camelCase/digit
transitions, and a key is sensitive when the pieces joined are exactly
a canonical name (`auth`, `authorization`, `key`, …), a piece is a
strong stem or `apikey` (or two pieces join to `apikey`), or a piece
carries a strong stem as a glued suffix (`accesstoken`, `mysecret`).
Tokenizer-like benign stems therefore stay untouched — `foo:tokenizer
failed`, `foo:auth-tokenize failed`, `tokenizer=…`, `auth-tokenize=…`,
`secretary=…` — pinned both ways against `access_token` /
`accessToken` / `auth_token`, which still scrub.

Issue #370 pins the residual bound of that matcher, raised in the
independent review of #362/#363: a sensitive stem used as a
**prefix** of a single lowercase piece, with letters glued after it
and no piece boundary on either side of the stem, stays past the
bound at every recognition site (assignment key, bare tail,
run-adjacent tail, multi-segment bare key, spaced bare key) — so
`tokenvalue=…`, `tokens=…`, `tokenvalues=…`, `secretvalue=…`,
`passwordvalue=…`, `apikeyvalue=…`, `secretkey=…`, `authvalue=…`,
`keyvalue=…` and `accesstokenvalue=…` pass through unchanged. This
is an accepted-risk decision, not an oversight: the scrubber is a
name-list defence-in-depth for canonical credential names (a hostile
or buggy server can spell a value under any invented name, so no
finite name list closes that shape), and distinguishing
`tokenvalue`/`tokens` from the benign `tokenizer`/`secretary`
shapes pinned in #362 would need an arbitrary glued-suffix
allow-list (`value`, `s`, …) that the next spelling (`tokenid`, …)
defeats anyway. The bound still covers the spellings real
credential parameters use: the stem
as a whole piece after a delimiter/camelCase/digit boundary
(`token_value=…`, `tokenValue=…`, `token-value=…`, `token.value=…`,
`token123=…`, `secret_value=…`, `api_key_value=…`) and a strong stem
glued as a suffix (`accesstoken=…`, `mysecret=…`) both scrub, with
trailing benign words preserved. Both sides are pinned in
`ReasonPhraseScrubbing370Tests`, so tightening (or loosening) the
bound signals there instead of changing silently; the #362
tokenizer pins remain the benign side of the same boundary.

Issue #369: Unicode whitespace is now a token separator in the bare scan.
NBSP (U+00A0) normalises to a plain space before tokenising, so benign
phrases keep their words space-normalised (`Token<NBSP>Expired` →
`Token Expired`) while `Bearer<NBSP>…` drops its spaced value exactly
like the ASCII-space form. Other Unicode whitespace glued inside a
token (U+2003 em space, U+202F, U+3000, …) is a segment separator like
`%20`, and its percent-encoded UTF-8 forms (`%C2%A0` for NBSP,
`%E2%80%83`-style for U+2003, each byte re-encoded to the same
quadruple bound) delimit identically; benign glued-Unicode phrases
between non-sensitive words are normalised to single spaces, not
dropped. The bare `?`/`#` delimiter search and the `'@'` userinfo
searches (URL authority and bare `user:pass@`) ladder to the same
quadruple percent-encoding as `:` (`%253F`, `%2525253F`, `%2523`,
`%40`…`%25252540`), so `https://example.com/path%253F…` truncates and
`user:SECRET%40host` keeps only `host`. Literal `\uXXXX` escapes
(either hex case, including percent-encoded-backslash `%5CuXXXX` forms
to the same bound) are recognised for the separators `=`, `:`, `;`,
`,` and whitespace at every separator site (segment splitting,
standalone runs, leading-separator stripping, bare-scheme wrapping,
assignment search) and — through the bounded recognition decode
(at most four percent passes plus unicode passes within five
operations total, issue #383 — see below) — for letters inside
sensitive names/schemes (`Bear\u0065r …`, `tok\u0065n …`,
`foo:\u0074oken …`, `api\u005Fkey=`), including the spaced-value form
of a `\u`-escaped bare key. Quintuple-and-beyond encoding stays past
the accepted-risk bound (#354), pinned from both sides in
`ReasonPhraseScrubbing369Tests`.

Issue #383 corrects the decode-budget accounting for
backslash-escaped letters. A `\uXXXX`-escaped letter whose backslash
is itself percent-encoded needs one percent pass per encoding layer
plus the final unicode pass, so the quadruple form
(`tok%2525255Cu0065n=…`, `Bear%2525255Cu0065r …`) needs four percent
passes and a fifth, unicode, operation — beyond a shared
four-operation budget, which recognised every lesser form (plain
`\uXXXX`, `%5CuXXXX`, `%255CuXXXX`, `%25255CuXXXX`) but leaked the
quadruple form. The bounded recognition decode therefore budgets
the two kinds separately: at most four percent passes (the #307
quadruple bound, unchanged for straight percent-encoded letters)
plus unicode passes within five operations total, with no unbounded
decode loop. Quadruple-encoded backslash letters now redact at
every key/scheme recognition site (glued assignment, segment, bare
tail, bare key with separator, auth scheme spaced and `#205`
continuations, and the deliberately-obfuscated bare-key spaced
form, whose following token is its value exactly like the plain
`\uXXXX` spelling), in `Scrub` and by delegation in
`LightsFailureSanitizer.ScrubDescription`, with trailing benign
words preserved and glued-value counterexamples never over-skipping
the following word. Quintuple-encoded backslashes
(`%252525255CuXXXX`, five percent passes plus the unicode pass)
stay past the accepted-risk bound unchanged — pinned from both
sides in `ReasonPhraseScrubbing383Tests`, so shrinking the percent
budget below four or extending it to five signals there. Decoding
stays recognition-only: benign text that merely contains escaped
text (`Bad%2525255Cu0065Request`) stays byte-identical.

Issue #372 narrows the #339/#345 continuation re-arm to its
run/wrapped-scheme rationale: a credential token consumed as an empty
assignment's spaced value (or glued after a bare sensitive key) re-arms
the skip only when its last segment still expects a spaced value
because it ends in a separator run or a wrapped bare scheme, ends in
an empty/bare-scheme assignment value, or carries a sensitive tail
glued after a multi-unit run (`foo==access_token`, #362) — judged by
`ExpectsSpacedValueAfterConsumedToken` at all three re-arm sites (the
empty-assignment continuation, the spaced-key glued-value site, and
the `\u`-escaped bare-key site). A consumed
bare-tail token (`Authorization: foo:access_token expired`) or one
ending in a trailing segment delimiter (`Authorization: token;
expired`) no longer re-arms, so the benign following word survives;
run/wrapped continuations (`Authorization: token;== …`,
`Authorization: token;==Bearer …`, `Authorization: foo==access_token
…`) still drop the real credential and keep the trailing word. The
initial arm for a standalone token is unchanged
(`foo:access_token <value>` still drops its spaced value, #344/#362).
Accepted perf bound: recognition decoding remains the bounded decode
(at most four percent passes plus unicode passes within five
operations total, #383, each pass shrinking escapes or stopping) — a bounded linear multiplier, never a
recursive blowup; no pathological input is known, so this is documented
accepted rather than further pinned.

Issue #432 extends that re-arm narrowly where the consumed token
itself expects a spaced value, at all three re-arm sites (judged by
`ExpectsSpacedValueAfterConsumedToken`): a bare/compound sensitive key
name with no glued value consumed as an assignment's spaced value
(`Authorization: token <value>`, `token: access_token <value>`,
`token: apitoken <value>`, `Bearer token <value>`) re-arms — the
trailing-word-segment rule (#362) applies, so a consumed value that
merely starts with a sensitive piece (`SECRET…`) does not chain the
skip onto the following word — and a single-separator bare sensitive
tail (`Authorization: foo:access_token <value>`) re-arms provided the
segment carries no sensitive assignment with a glued value
(`foo:access_token=SECRET` never arms through its tail). Standalone,
a bare-tail segment followed only by benign junk segments
(`foo:access_token;bar <value>`, `foo:access_token;bar: <value>`)
arms its spaced-value skip even when it is not the last non-empty
segment; an assignment-bearing following segment with a glued value
(`foo:access_token;bar=baz …`) is not junk and never arms via the
bare-tail segment. Glued values never arm, and the #372
trailing-delimiter pin (`Authorization: token; expired` keeps
"expired") stays green; the #372 bare-tail consumed pins
(`Authorization: foo:access_token expired` and its spaced-key /
\u-escaped counterparts) now drop the following word, per the #432
acceptance carve-out for consumed tokens that are themselves a
sensitive key name.

Issue #431: bare-userinfo stripping (`StripBareUserInfo`) picks the
LAST '@' form (literal or `%40`…`%25252540`) as the delimiter,
mirroring `LastEncodedAt` in the URL form, instead of the earliest.
Previously an encoded '@' inside the password won over the real
delimiter — `user:%40CRED@host` (password `%40CRED`) scrubbed to
`CRED@host`, leaking the full password — and the same applied to the
`%2540`/`%252540`/`%25252540` rungs and to encoded delimiters after
an encoded-'@' password prefix. The colon guard is unchanged, so
benign encoded-'@' words with no userinfo colon (`Bad%40Request`,
`user%40host`) still pass through byte-identical. The
`ScrubDescription` path delegates to `Scrub`, so it is pinned by the
same cases.

Issue #452 pins the over-skip bound of the #432 junk rule as accepted
risk (low severity; no behaviour change). A **plain** glued segment
after a bare-sensitive tail (`foo:access_token;hunter2 trailing`) is
junk by the same suffix scan, so the following benign word is dropped
fail-closed even when the glued segment was the credential value. A
plain segment cannot be distinguished from attacker-inserted junk
hiding a spaced credential (`foo:access_token;bar <value>`, #432) —
any shape rule over the glued segment (digit-containing, length,
dictionary word) is evadable by the server controlling the phrase —
so the bound is pinned from both sides in
`ReasonPhraseScrubbing452Tests`: the same glued segment drops a
benign following word, and redacts a spaced secret following it while
keeping the word after the secret, at the standalone site and both
consumed-token re-arm sites. Value-less junk (empty, separator-run,
empty-value assignment `bar:`) is junk under every reading, and the
glued-value counterexamples (`Bearer:SECRET …`,
`foo:access_token;SECRET… trailing`, `foo:access_token;bar=baz …`)
keep their benign words — mirroring the #307/#370 accepted-risk pin
pattern, so tightening or loosening the bound signals in tests.

## Callers

| Caller | Echo |
|---|---|
| `HttpRequestNode` (`VyralBot.Workflows/Nodes/HttpNode.cs`, `ScrubReasonPhrase` delegate with `MaxReasonPhraseLength`) | non-2xx node error alongside the numeric status |
| `DiscordService.ValidateTokenAsync` (`VyralBot.Integrations/Discord/DiscordService.cs`) | `HTTP {Status} {Reason}` rejection log warning |
| `HueLightsClient.SanitizeBridgeDescription` (`VyralBot.Integrations/Lights/HueLightsClient.cs`, issue #216) | Hue error-in-200 bridge description surfaced in flash/power failure strings (transport failures there use a generic reason instead — see `stream-effects-lights.md`); delegates to the shared `LightsFailureSanitizer.ScrubDescription` (#249) |
| `LightsFailureSanitizer.ScrubDescription` (`VyralBot.Integrations/Lights/LightsFailureSanitizer.cs`, issues #216/#249) | Shared lights failure-text scrubber: `Scrub` plus dropping any remaining URL/path-shaped token. Used by the Hue bridge description above, `WebhookLightsClient` non-2xx body descriptions (transport failures there use a generic reason + numeric status, mirroring Hue), and `LightsServiceAdapter` unexpected-throw text (scrub-preserved, benign text unchanged) — see `stream-effects-lights.md` |

A source-audit regression test (`ReasonPhraseScrubbing189Tests`) pins every
`.ReasonPhrase` echo in `src/` to a `Scrub(` / `ScrubReasonPhrase(` call whose
argument parentheses actually contain the `.ReasonPhrase` expression
(strengthened in issue #225: comments/strings are stripped, each occurrence
is checked individually over the whole file, so formatting — extra lines, a
comment mentioning "Scrub", or `Scrub(other) + response.ReasonPhrase` — can
no longer smuggle a raw echo past the pin, and a multi-line `Scrub(…)` wrap
passes). Indirect shapes (assign the phrase to a local, scrub the local) are
flagged on purpose. The scrubber's own definition file is excluded.

Issue #293 closes two remaining bypasses of that audit, both verified
absent from `src/` when pinned (audit-only change; no call site needed
scrubbing). Whitespace-split member access (`response . ReasonPhrase`,
split by spaces/tabs/newlines or a stripped comment around the dot) is
normalised for detection — a dot followed by any whitespace run before
`ReasonPhrase` counts, and a scrub qualification may likewise be split
around its dots — while argument containment is unchanged. Raw-string
interpolation holes are kept as code like regular-string holes: with
`n` `$` prefixes a hole opens/closes on `n` braces (a shorter brace run
is literal text; the last `n` braces of a longer opening run open the
hole, and the first `n` closing braces at hole depth close it, matching
the compiler's legal shapes), so
`$"""…{response.ReasonPhrase}…"""` and `$$"""…{{…}}…"""` echoes are seen
while literal raw text mentioning the property is not.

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
- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing234Tests.cs` — #234 direct
  helper tests: every glued/repeated/mixed/spaced `%0B`/`%0C` and
  double-encoded (`%2520`-style, plus `%253D`-style punctuation) credential
  variant redacted (including the #205 empty-assignment continuation and
  trailing-word preservation), benign phrases unchanged.
- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing225Tests.cs` — #225 audit
  regression tests over in-memory snippets: multi-line raw echoes,
  `Scrub(other) + response.ReasonPhrase`, scrub mentions in comments/strings,
  interpolation-hole echoes and `ScrubUrlTokens(`-only wraps are flagged;
  multi-line/single-line `Scrub(…)` wraps, the `ScrubReasonPhrase` delegate,
  interpolation-hole wraps, comment/string mentions and the scrubber
  definition shape are accepted.
- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing293Tests.cs` — #293 audit
  regression tests: raw-string interpolation-hole echoes (`$`/`$$`/`$$$`,
  nested braces, multi-line and four-quote raw strings, raw/regular holes
  nested in each other) and whitespace-split `. ReasonPhrase` echoes
  (spaces/tabs/newlines/comment-split, in code and in holes) are flagged;
  wrapped echoes in those shapes, literal mentions in non-interpolated or
  short-brace-run raw text, and comment/string mentions are accepted.
- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing250Tests.cs` — #250 direct
  helper tests: repeated standalone encoded punctuation runs
  (`token %3D%3D …`, `token %253D%253D …`, mixed runs, after a bare key /
  auth scheme / in the #205 continuation) and triple-encoded separators
  (`%252520`-style whitespace, `%25253D`-style punctuation; glued, spaced,
  standalone, leading, #205 continuation) redacted with trailing-word
  preservation; benign repeated/triple-encoded and quadruple-encoded
  phrases between non-sensitive words unchanged.
- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing307Tests.cs` — #307 direct
  helper tests: quadruple-encoded separators (`%25252520`-style
  whitespace incl. `%0B`/`%0C`, `%2525253D`-style punctuation incl.
  `;`/`,`) glued to a sensitive key / auth scheme, standalone and
  leading, repeated/mixed runs, and the #205 continuation redacted with
  trailing-word preservation (started as the reproduction probe: all
  cases leaked before the fix); quintuple-encoded-and-beyond forms
  pinned as the accepted-risk bound — pass-through asserted unchanged
  (sensitive-key and benign) with the bounded-decode rationale recorded
  in the test, so any future bound change signals here.
- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing328Tests.cs` — #328 direct
  helper tests: glued separator runs (`token== …`, `token:= …`) and mixed
  literal/encoded runs with spaced or glued values redacted, runs spanning
  segment delimiters (`token;== …`) redacted, trailing benign words
  preserved (including the glued-value counterexample `Bearer:SECRET …`),
  benign phrases unchanged, plus the webhook plain-text body fallback
  shape driven through `WebhookLightsClient`. Issue #339 extends the same
  file with the probed continuation shapes: multi-segment runs
  (`token;;== …`, `token;==;== …`, `token&== …`, encoded delimiters/runs),
  separator-wrapped scheme segments (`token;==Bearer== …`,
  `token;Bearer== …`, spaced-key `token ==Bearer …`), the empty-assignment
  and spaced-key continuations that leaked before the #339 fix, and their
  glued-value counterexamples.
- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing308Tests.cs` — #308 direct
  helper tests: a sensitive key behind an earlier non-sensitive separator
  (`foo:token=…`, `a=b&token=…`, encoded and quoted/JSON-ish variants,
  bare-tail spaced values, leading-sensitive broken-name shapes such as
  `token."foo"=…`, and glued separator-run values such as `token== …`)
  redacted with trailing-word preservation,
  benign phrases unchanged, plus the webhook plain-text fallback path
  (a >4096-char JSON error body truncated to invalid JSON) driven through
  `WebhookLightsClient`.
- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing350Tests.cs` — #350 direct
  helper tests: double-/triple-/quadruple-encoded letters inside
  sensitive key names (`t%256Fken=…`, `%2574oken=…`, `api%255Fkey=…`
  and spellings) redacted at the glued-assignment, segment, bare-key
  and bare-tail sites, and single-/double-/quadruple-encoded auth
  scheme letters (`Bear%65r …`, `%42earer`, `B%61sic`, `OA%75th`) —
  including the `token:`/`Authorization:` continuations and the
  `ScrubDescription` delegation — redacted with trailing-word
  preservation and the glued-value counterexample (`Bear%65r:…`
  keeps the following benign word); benign encoded text and
  quintuple-encoded name/scheme letters pinned unchanged (the
  bounded quadruple cap, mirroring #307's separator bound).
- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing344Tests.cs` — #344 direct
  helper tests: compound bare-tail names (`foo:access_token <value>`,
  multi-separator and segment-delimited compounds, delimited/camelCase/
  encoded-name forms, encoded separators before the tail, encoded
  whitespace after it, spaced-separator and spaced-auth-scheme
  continuations, quoted/JSON-ish variants) redacted with trailing-word
  preservation, glued-value counterexamples (`Bearer:SECRET …`,
  `token;==SECRET …`) never over-skipping the following benign word,
  benign phrases unchanged, plus the webhook plain-text body fallback
  shape driven through `WebhookLightsClient`.
- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing362Tests.cs` — #362 direct
  helper tests: run-adjacent bare tails (`foo==access_token <value>`,
  mixed literal/encoded runs, segment-delimited runs, camelCase/glued/
  encoded-name tails, empty-assignment and spaced-key continuations)
  redacted with trailing-word preservation (including the #328 glued
  counterexamples and the multi-segment glued-value shape), tokenizer-like
  benign stems pinned unchanged at every recognition site (`foo:tokenizer
  failed`, `foo:auth-tokenize failed`, `tokenizer=…`, `auth-tokenize=…`,
  `secretary=…`, bare-key and multi-segment forms) against the sensitive
  `access_token`/`accessToken`/`auth_token` counterparts, plus the webhook
  plain-text body fallback shape driven through `WebhookLightsClient`.
- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing370Tests.cs` — #370 direct
  helper tests pinning the prefix-glued lowercase accepted-risk bound:
  single-piece prefix-glued names (`tokenvalue=…`, `tokens=…`,
  `secretvalue=…`, `accesstokenvalue=…`, …) asserted unchanged at the
  assignment, colon, bare-tail, run-adjacent, multi-segment and spaced
  bare-key sites, against boundary counterparts (`tokenValue=…`,
  `token_value=…`, `token123=…`, glued-suffix `accesstoken=…`, …)
  redacted with trailing-word preservation. A neutral marker
  (`ZZMARKER370`) is used throughout so the value side cannot trigger
  scrubbing itself.
- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing369Tests.cs` — #369 direct
  helper tests: Unicode-whitespace credentials (`Bearer<NBSP/EM/NARROW
  NBSP/IDEOGRAPHIC>…`, `token<EM>…`, `Bearer%C2%A0…` incl.
  double-/quadruple-encoded UTF-8) redacted with trailing-word
  preservation, benign Unicode phrases normalised not dropped
  (`Token<NBSP>Expired` → `Token Expired`); double-/triple-/quadruple-
  encoded `?`/`#` delimiters truncating in URLs and bare text and
  encoded `@` (`%40`…quadruple) acting as userinfo delimiter in URLs
  and bare `user:…@…` tokens; `\uXXXX` separator escapes
  (`token\u003D…`, `token\u003A…`, `token\u003B…`, `Bearer\u0020…`,
  `Authorization\u003ABearer\u0020…`, `%5CuXXXX` variants, either hex
  case) and `\uXXXX`-escaped letters in bare keys/schemes/tails
  (`Bear\u0065r …`, `tok\u0065n …`, `foo:\u0074oken …`) redacted in
  `Scrub` and `ScrubDescription`, glued-value counterexamples keeping
  the following benign word; benign `\u`/encoded text and
  quintuple-encoded forms pinned unchanged (the bounded quadruple cap).
- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing383Tests.cs` — #383
  direct helper tests: quadruple-encoded backslash letters
  (`%2525255CuXXXX`) inside sensitive key names and auth schemes
  (`tok%2525255Cu0065n=…`, `api%2525255Cu005Fkey=…`,
  `Bear%2525255Cu0065r …`, `%2525255Cu0042earer`, #205 continuations,
  bare-tail and bare-spaced-key forms) redacted in `Scrub` and
  `ScrubDescription` with trailing-word preservation and glued-value
  counterexamples, lesser `%5C`-u forms as controls, and
  quintuple-encoded backslash forms pinned unchanged (the corrected
  budget: at most four percent passes plus the unicode pass within
  five operations total, mirroring the #307 bound).
- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing431Tests.cs` — #431
  regression tests: an encoded '@' (`%40`…`%25252540`) inside the bare
  password before the real delimiter no longer leaks the password in
  `Scrub` or `ScrubDescription` (host suffix and trailing benign words
  kept), sole encoded/literal delimiters as controls, and benign
  encoded-'@' words with no userinfo colon pinned unchanged.
- `tests/VyralBot.UI.Tests/StreamEffectFollowUp249Tests.cs` — #249 lights
  tests driven through the webhook handler seam and the adapter's throwing
  client fake (credential-bearing transport/status/body/reason-phrase
  material scrubbed, benign descriptions and adapter throws unchanged),
  plus a statement-level audit that every exception-message echo under
  `Integrations/Lights/` sits in a scrubbed statement.

- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing432Tests.cs` — #432 direct
  helper tests: a consumed bare/compound sensitive key name
  (`Authorization: token <value>`, `token: access_token <value>`,
  `token: apitoken <value>`, `Bearer token <value>`, consumed
  `foo:access_token` tails) re-arms at all three re-arm sites, and a
  non-final bare-tail segment followed only by benign junk segments
  (`foo:access_token;bar <value>`, `foo:access_token;bar: <value>`)
  arms its spaced-value skip, in `Scrub` and `ScrubDescription`;
  glued-value counterexamples, the trailing-delimiter pin, and the
  assignment-bearing following-segment guard
  (`foo:access_token;bar=baz …`) stay green.
- `tests/VyralBot.UI.Tests/ReasonPhraseScrubbing452Tests.cs` — #452
  bound pin (started as the reproduction probe: the benign-word
  expectations failed before the pin): a plain glued segment after a
  bare-sensitive tail (`foo:access_token;hunter2 trailing`, `&hunter2`,
  `;bar;baz`, consumed `Authorization:`/spaced-key forms) drops the
  following word fail-closed, while the same segment with a spaced
  secret after it (`;hunter2 SECRET… trailing`, `;bar SECRET…`,
  empty-value `;bar: SECRET…`) redacts the secret and keeps the
  trailing word; glued-value counterexamples and the `;bar=baz` guard
  stay green. No behaviour change — the pin records the accepted-risk
  bound so any future tightening/loosening signals here.
- `tests/VyralBot.UI.Tests/Issue372LateResidualsTests.cs` — #372 direct
  helper tests: the narrowed re-arm keeps the benign word after a
  consumed trailing-delimiter token at all three re-arm sites (including the `\u`-escaped bare-key site, review round)
  (`Authorization: token; expired`, spaced-key glued forms; the
  consumed bare-tail pins now drop the following word per #432 — see
  `ReasonPhraseScrubbing432Tests`), while
  run/wrapped-scheme continuations still redact only the credential;
  the same file pins the WebServer pending-disposal reap, the
  FlowEditor sub-persist dirty clear + deterministic Command row
  identity, and the webhook drip-fed error-body deadline under the
  shared effect lock.

Note: this is deliberately distinct from `CrashReport.Scrub`
(`VyralBot.UI/Services/CrashReport.cs`), which redacts secrets from exception
text for crash reports; the reason-phrase helper keeps benign server text
readable because it is surfaced next to a status code in errors/logs.
