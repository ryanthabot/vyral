using System.Text;

namespace VyralBot.Core.Services.Security;

/// <summary>
/// Scrubs a server-supplied HTTP reason phrase before it is echoed into an
/// error message or a log line (issues #161/#189). A hostile or buggy server
/// controls the phrase, so it must never be able to smuggle credential-like
/// material into node errors, workflow logs or chat output.
///
/// Scrubbing, in order: control chars become spaces; any embedded
/// "scheme://…" URL loses its user-info/query/fragment (see
/// <see cref="ScrubUrlTokens"/>); a bare query/fragment ("?token=…", "#…",
/// including the percent-encoded forms "%3F"/"%23") truncates the rest;
/// credential-shaped assignments are dropped (see below); whitespace is
/// collapsed; the result is trimmed and capped at
/// <paramref name="maxLength"/> chars. Empty/whitespace-only input yields
/// empty, and benign phrases ("Not Found", "Token Expired",
/// "Bad Request: missing field") pass through unchanged.
///
/// Credential shapes recognised (issue #189 — the original #161 pass only
/// recognised "token=…"): a sensitive name (token, password, secret,
/// api-key, authorization, … or an auth scheme — Bearer/Basic/OAuth) with
/// any separator — "=", ":", ";" or "," glued to the value or spaced around
/// it ("token = …", "token: …"), the percent-encoded forms of those
/// separators ("%3D", "%3A", "%3B", "%2C", either hex case), and quoted
/// values ("token:\"…\"", "\"token\":\"…\""). A bare sensitive word with no
/// separator ("Token Expired") is NOT dropped — only the auth schemes are,
/// together with the value that follows them ("Bearer …", "Basic …"), and
/// the skip continues through a scheme that is itself the spaced value of
/// an empty assignment ("Authorization: Bearer …", "token: Bearer …",
/// issue #205), so the scheme's own spaced value is dropped too.
/// Issue #204 adds the percent-encoded-space forms ("%20"/"%09", glued,
/// repeated, or standalone between the name/scheme and its value) as
/// separators of the same kind ("token%20…", "Bearer%20…"): a literal
/// space between a bare sensitive word and a following word stays benign,
/// but the encoded form glued inside one token is an assignment shape.
/// Issue #234 extends the encoded-whitespace set with "%0B" (vertical tab)
/// and "%0C" (form feed), and recognises one extra level of
/// percent-decoding for separator detection ("token%2520…",
/// "token%250B…", "token%253D…"). Issue #250 extends that bound by one
/// more level — two extra re-encoding layers in total, so recognised
/// escape lengths were 3, 5 or 7 characters ("token%252520…",
/// "token%25253D…"). Issue #307 extends it one level further — three
/// extra re-encoding layers in total, recognised escape lengths are
/// 3, 5, 7 or 9 characters ("token%25252520…", "token%2525253D…") —
/// still bounded by construction with no decode loop, so
/// quintuple-encoded-and-beyond forms ("%25252525XX") never match and
/// stay untouched; that new cap is the accepted-risk bound pinned from
/// both sides in ReasonPhraseScrubbing307Tests (quadruple sensitive-key
/// forms redacted above; quintuple forms — sensitive-key and benign —
/// asserted unchanged there), so any future change to the bound signals
/// in tests instead of silently extending or shrinking it. A repeated
/// separator run ("token %3D%3D …", "token %253D%253D …", mixed
/// single-/double-/triple-/quadruple-encoded, or literal) is one
/// separator run, so the spaced value after it is dropped like the value
/// after a single separator.
/// Issue #328: a separator run glued to the sensitive name itself is one
/// separator too ("token== …", "token:= …", "token%3D%3D …",
/// "token;== …"): finding an assignment consumes the whole run, so a
/// run-only remainder (or a run before a bare auth scheme) still arms the
/// skip of the spaced value ("Authorization: Bearer …" shapes from #205
/// preserved), while a run before a glued value ("token==SECRET",
/// "Bearer:SECRET") drops only that token and never the following word.
/// Issue #308: every assignment separator in a segment is scanned, not
/// just the earliest — a sensitive key anywhere in the segment
/// ("foo:token=…", "a=b&amp;c:token=…", "{\"error\":\"token=…\"}") triggers
/// scrubbing of its value, so an earlier non-sensitive separator
/// ("foo:", "error:") must not abandon the segment. A bare sensitive
/// key / auth scheme glued after a non-sensitive separator
/// ("foo:token &lt;value&gt;", "foo:Bearer &lt;value&gt;") likewise drops the
/// token and its spaced value. Sensitivity for a separator is the union
/// of the preceding-run key and the leading-run key, so a sensitive name
/// broken by a quote/dot before a second name run still counts.
/// Issue #350: letters inside the sensitive name / auth scheme itself
/// are percent-decoded up to the same quadruple bound before
/// recognition ("t%256Fken=…", "api%255Fkey=…", "Bear%65r …",
/// "token: Bear%65r …") — bounded to four decode passes, recognition
/// only, so benign encoded text stays untouched and quintuple-encoded
/// name/scheme letters stay past the accepted-risk bound (pinned in
/// ReasonPhraseScrubbing350Tests). Issue #383 completes the budget
/// accounting for \uXXXX-escaped letters: the bounded decode now
/// allows at most four percent passes (the #307 quadruple bound,
/// unchanged) plus unicode passes within five operations total, so
/// a letter whose backslash is quadruple-encoded
/// ("tok%2525255Cu0065n=…", "Bear%2525255Cu0065r …", incl. the #205
/// continuations and the deliberately-obfuscated bare-key spaced
/// form) is recognised within the same quadruple percent bound,
/// while quintuple-encoded backslashes ("%252525255CuXXXX") stay
/// past the accepted-risk bound — pinned from both sides in
/// ReasonPhraseScrubbing383Tests.
/// Issue #339 pins the probed continuation shapes of that fix: a
/// multi-segment credential token consumed as an empty assignment's spaced
/// value ("Authorization: token;== …", "token: token;==Bearer …") or after a
/// bare sensitive key ("token :token;== …") still expects its own spaced
/// value when it ends in a separator run or a wrapped bare scheme, so the
/// skip continues through it exactly as it does through a bare scheme.
/// Issue #372 narrows the #339/#345 re-arm: when a credential token is
/// consumed as an empty assignment's spaced value (or glued after a bare
/// sensitive key), the skip re-arms ONLY when that token still expects
/// its own spaced value for a run/wrapped-scheme reason — its last
/// segment is a separator run, a bare or separator-wrapped auth scheme,
/// an assignment ending in an empty/bare-scheme value, or a sensitive
/// tail glued after a multi-unit run (#362's "foo==access_token"). A
/// consumed token whose expectation is merely a bare sensitive tail
/// ("foo:access_token") or a trailing segment delimiter ("token;") is
/// already the complete credential value, so the following benign word
/// survives ("Authorization: foo:access_token expired",
/// "Authorization: token; expired" keep "expired") instead of being
/// over-scrubbed by re-arming on any skipValueToken. Accepted perf bound
/// (#372): name/scheme recognition decoding is at most four linear
/// passes per check over the token being recognised (each pass either
/// shrinks %-escapes or stops), with a bounded number of checks per
/// token/segment — a linear multiplier (≤4× per decode site), never a
/// recursive or exponential blowup, so no further pinning is warranted
/// absent a demonstrated pathological input.
/// Issue #432 extends the #372 re-arm narrowly where the consumed token
/// itself expects a spaced value: a bare/compound sensitive key name
/// with no glued value consumed as an assignment's spaced value
/// ("Authorization: token <value>", "token: access_token <value>",
/// "Bearer token <value>") re-arms through
/// <see cref="ExpectsSpacedValueAfterConsumedToken"/> at all three
/// re-arm sites, as does a single-separator bare sensitive tail
/// ("foo:access_token <value>") with no sensitive glued assignment in
/// the segment; and a standalone bare-tail segment followed only by
/// benign junk segments ("foo:access_token;bar <value>",
/// "foo:access_token;bar: <value>") arms its spaced-value skip even
/// when it is not the last non-empty segment. Glued values never arm
/// ("token=SECRET", "Bearer:SECRET", "foo:access_token=SECRET",
/// "foo:access_token;bar=baz …"), and the #372 trailing-delimiter pin
/// ("Authorization: token; expired" keeps "expired") stays green.
/// Issue #452 pins the over-skip bound of that junk rule: a PLAIN glued
/// segment after a bare-sensitive tail ("foo:access_token;hunter2 …")
/// is junk by the same scan, so the following word is dropped
/// fail-closed even when the glued segment was the credential value
/// and the following word benign ("…;hunter2 trailing" loses
/// "trailing"). A plain segment is indistinguishable from
/// attacker-inserted junk hiding a spaced credential
/// ("foo:access_token;bar <value>", #432) — any shape rule over the
/// glued segment is evadable by the server controlling the phrase —
/// so the fail-closed over-skip of one benign word is the accepted
/// bound, pinned from both sides in ReasonPhraseScrubbing452Tests
/// (same glued segment: benign following word dropped, spaced secret
/// redacted with the word after it kept), mirroring #307/#370.
/// Issue #344: the bare-tail check also recognises a compound sensitive
/// name as the trailing segment after a non-sensitive separator
/// ("foo:access_token &lt;value&gt;", "a:b:client_secret &lt;value&gt;", delimited /
/// camelCase / encoded forms), as does its spaced-separator and
/// spaced-auth-scheme continuation. Issue #362 completes that family:
/// a sensitive tail immediately after a separator run ("foo==access_token
/// &lt;value&gt;", "foo;==access_token &lt;value&gt;") scrubs its spaced value when
/// the tail's trailing word segment is itself sensitive, while a glued
/// value after a run ("token;==SECRET… trailing", #328) never over-skips
/// — the same trailing-segment rule then applies to a later
/// multi-segment segment already after a dropped sensitive segment
/// ("access_token;SECRET… trailing"); and sensitive-key matching is
/// now word/segment-boundary aware at every recognition site instead
/// of substring-contains, so tokenizer-like
/// benign stems ("foo:tokenizer failed", "auth-tokenize=…", "secretary=…")
/// do not trigger scrubbing while delimited/camelCase/glued-suffix
/// credential names ("access_token", "accessToken", "accesstoken",
/// "auth_token") still do. Issue #370 pins the residual bound of
/// that matcher as accepted risk: a sensitive stem glued as the
/// prefix of a single lowercase piece, with no piece boundary after
/// it ("tokenvalue=…", "tokens=…", "secretvalue=…",
/// "accesstokenvalue=…"), stays untouched at every recognition
/// site, while the boundary spellings above (delimited, camelCase,
/// letter↔digit, glued suffix) still scrub — pinned from both
/// sides in ReasonPhraseScrubbing370Tests, so any future tightening
/// of the bound signals in tests. Distinguishing those prefix-glued
/// names from the benign "tokenizer"/"secretary" stems would need
/// an arbitrary glued-suffix allow-list over an unbounded space
/// of invented names; the scrubber is a
/// canonical-name defence-in-depth, not a general secret detector.
/// Issue #369: Unicode whitespace is a token separator in the bare scan —
/// NBSP (U+00A0) normalises to a plain space ("Token&lt;NBSP&gt;Expired" →
/// "Token Expired", words kept; "Bearer&lt;NBSP&gt;…" drops its spaced value as
/// a scheme), while other Unicode whitespace glued inside a token and its
/// percent-encoded UTF-8 forms ("%C2%A0", U+2000–U+200A/U+202F/… at the
/// same quadruple bound) are segment separators like "%20". The ?/#
/// delimiter and '@' userinfo searches ladder to the same quadruple
/// encoding as ':' ("%253F", "%2525253F", "%40"…), and literal
/// \uXXXX escapes (either hex case, incl. percent-encoded-backslash
/// "%5CuXXXX" forms to the same bound) are recognised for the
/// separators =, :, ;, ',' and whitespace and — via the bounded
/// recognition decode — for letters inside sensitive names/schemes.
/// Quintuple-and-beyond stays past the accepted-risk bound (#354).
///
/// Shared by <c>HttpRequestNode</c> (workflow error branch) and
/// <c>DiscordService.ValidateTokenAsync</c> (rejection log warning) so every
/// <c>ReasonPhrase</c> echo gets exactly the same treatment. Callers must
/// never log or surface the raw phrase.
/// </summary>
public static class ReasonPhraseScrubber
{
    /// <summary>Default cap for a scrubbed phrase (standard phrases are far shorter).</summary>
    public const int DefaultMaxLength = 128;

    /// <summary>Scrubs one server-supplied reason phrase; see class remarks.</summary>
    public static string Scrub(string? reasonPhrase, int maxLength = DefaultMaxLength)
    {
        if (string.IsNullOrWhiteSpace(reasonPhrase))
            return string.Empty;

        var cleaned = new StringBuilder(reasonPhrase.Length);
        foreach (var c in reasonPhrase)
            cleaned.Append(char.IsControl(c) ? ' ' : c);

        var text = ScrubUrlTokens(cleaned.ToString());

        int cut = text.IndexOfAny(new[] { '?', '#' });
        int encodedCut = IndexOfEncodedDelimiter(text);
        if (encodedCut >= 0 && (cut < 0 || encodedCut < cut))
            cut = encodedCut;
        if (cut >= 0)
            text = text[..cut];

        text = ScrubBareCredentials(text).Trim();
        int cap = Math.Max(0, maxLength);
        if (text.Length > cap)
            text = text[..cap].TrimEnd();
        return text;
    }

    /// <summary>
    /// Removes user-info/query/fragment from every "scheme://…" token in
    /// free text (typically an exception message that may embed a URL).
    /// Non-URL text is left untouched.
    /// </summary>
    public static string ScrubUrlTokens(string text)
    {
        if (!text.Contains("://", StringComparison.Ordinal))
            return text;

        var builder = new StringBuilder(text.Length);
        int i = 0;
        while (i < text.Length)
        {
            int scheme = text.IndexOf("://", i, StringComparison.Ordinal);
            if (scheme < 0)
            {
                builder.Append(text, i, text.Length - i);
                break;
            }

            int tokenStart = scheme;
            while (tokenStart > i && !IsTokenBoundary(text[tokenStart - 1]))
                tokenStart--;
            builder.Append(text, i, tokenStart - i);
            int authorityStart = scheme + 3;
            int tokenEnd = authorityStart;
            while (tokenEnd < text.Length && !IsTokenBoundary(text[tokenEnd]))
                tokenEnd++;

            builder.Append(RedactUrlToken(text[tokenStart..tokenEnd]));
            i = tokenEnd;
        }

        return builder.ToString();
    }

    /// <summary>
    /// Earliest index of a '?'/'#' delimiter at any rung of the
    /// quadruple percent-encoding ladder (issue #369: "%3F"/"%23",
    /// "%253F"/"%2523", "%25253F"/"%252523", "%2525253F"/"%25252523"),
    /// the same bound ':' uses in <see cref="StripBareUserInfo"/>;
    /// quintuple-and-beyond forms never match.
    /// </summary>
    private static int IndexOfEncodedDelimiter(string text)
    {
        var best = -1;
        foreach (var form in new[]
                 {
                     "%3F", "%253F", "%25253F", "%2525253F",
                     "%23", "%2523", "%252523", "%25252523",
                 })
        {
            int at = text.IndexOf(form, StringComparison.OrdinalIgnoreCase);
            if (at >= 0 && (best < 0 || at < best))
                best = at;
        }

        return best;
    }

    /// <summary>Last encoded-'@' form (issue #369) starting in [start, authorityEnd).</summary>
    private static (int Index, int Length) LastEncodedAt(string text, int start, int authorityEnd)
    {
        var best = (-1, 0);
        int count = authorityEnd - start;
        if (count <= 0)
            return best;
        foreach (var (form, length) in new[]
                 {
                     ("@", 1), ("%40", 3), ("%2540", 5), ("%252540", 7), ("%25252540", 9),
                 })
        {
            int at = text.LastIndexOf(form, authorityEnd - 1, count, StringComparison.OrdinalIgnoreCase);
            if (at >= start && at > best.Item1)
                best = (at, length);
        }

        return best;
    }

    // Note: '[' and ']' are deliberately NOT boundaries — a bracketed IPv6
    // authority ("https://[::1]/…?token=") must stay inside the token so its
    // query is scrubbed too.
    private static bool IsTokenBoundary(char c)
        => char.IsWhiteSpace(c) || c is '"' or '\'' or '(' or ')' or '<' or '>' or ',' or ';';

    /// <summary>Strips user-info, query and fragment from one "scheme://…" token.</summary>
    private static string RedactUrlToken(string token)
    {
        int cut = token.IndexOfAny(new[] { '?', '#' });
        int encodedCut = IndexOfEncodedDelimiter(token);
        if (encodedCut >= 0 && (cut < 0 || encodedCut < cut))
            cut = encodedCut;
        var text = cut >= 0 ? token[..cut] : token;

        int start = text.IndexOf("://", StringComparison.Ordinal) + 3;
        int slash = text.IndexOf('/', start);
        int authorityEnd = slash >= 0 ? slash : text.Length;
        // Encoded '@' ("%40" up to quadruple, issue #369) is a userinfo
        // delimiter exactly like the literal '@'.
        var (at, atLength) = LastEncodedAt(text, start, authorityEnd);
        return at >= start ? text[..start] + text[(at + atLength)..] : text;
    }

    private static string ScrubBareCredentials(string text)
    {
        // Issue #369: NBSP (U+00A0) is an ordinary word separator here —
        // normalise it to a plain space before tokenising, so benign
        // phrases keep their words ("Token<NBSP>Expired" → "Token
        // Expired") while a scheme's spaced value is still dropped
        // ("Bearer<NBSP>…" behaves exactly like "Bearer …"). Other
        // Unicode whitespace glued inside a token is a segment
        // separator (see SegmentDelimiterLengthAt / EncodedWhitespaceLengthAt).
        var tokens = text.Replace('\u00A0', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var builder = new StringBuilder(text.Length);
        var skipNext = false;

        for (var i = 0; i < tokens.Length; i++)
        {
            var rawToken = tokens[i];

            if (skipNext)
            {
                skipNext = false;
                // A standalone separator between the credential name/scheme
                // and its spaced value ("Bearer : <value>") belongs to the
                // same assignment: consume it and keep skipping the value.
                // Likewise an auth scheme consumed as an empty assignment's
                // value ("Authorization: Bearer <value>", "token: Bearer
                // <value>", issue #205) still expects its own spaced value,
                // so keep skipping through it to the real credential. A
                // multi-segment credential token consumed as that value
                // ("Authorization: token;== <value>", "token: token;==Bearer
                // <value>", issue #339) does the same when its last segment
                // still expects a spaced value (separator run or wrapped
                // scheme at the end); a glued value ("token==SECRET") does
                // not re-arm, so the following benign word survives.
                // Issue #372: the re-arm is narrowed to exactly those
                // run/wrapped-scheme expectations
                // (ExpectsSpacedValueAfterConsumedToken) — NOT any
                // skipValueToken; a consumed token whose only expectation
                // is a trailing segment delimiter ("Authorization:
                // token; expired") is already the complete value, so the
                // benign word after it survives. Issue #432 extends the
                // predicate to a consumed bare/compound sensitive key
                // name ("Authorization: token <value>") and a
                // single-separator bare sensitive tail
                // ("Authorization: foo:access_token <value>"), never to
                // glued values.
                if (IsStandaloneSeparator(rawToken) || IsBareAuthSchemeToken(rawToken) ||
                    ExpectsSpacedValueAfterConsumedToken(rawToken))
                    skipNext = true;
                continue;
            }

            // Spaced separator after a bare sensitive key: "token = <value>",
            // "token : <value>", "token =<value>". The key alone is benign
            // ("Token Expired"), so it is only dropped when a separator
            // token follows it.
            if (IsBareSensitiveKeyToken(rawToken) && i + 1 < tokens.Length)
            {
                var next = tokens[i + 1];
                if (IsStandaloneSeparator(next))
                {
                    i++; // consume the separator token
                    skipNext = true; // the value is the token after it
                    continue;
                }

                if (TryStripLeadingSeparator(next, out var gluedValue))
                {
                    i++; // consume the separator+value token
                    // Empty remainder, a bare auth scheme ("token :Bearer
                    // <value>"), or a credential still expecting its spaced
                    // value ("token :token;== <value>", issue #339,
                    // narrowed by issue #372 to
                    // ExpectsSpacedValueAfterConsumedToken, extended by
                    // issue #432 to bare sensitive key names and bare
                    // sensitive tails) means the credential is the
                    // following token. A trailing-delimiter glued value
                    // ("token :token; expired") or a glued value does
                    // not re-arm, so the benign word after it survives.
                    skipNext = TrimWrappers(gluedValue).Length == 0 ||
                               IsBareAuthSchemeToken(gluedValue) ||
                               ExpectsSpacedValueAfterConsumedToken(gluedValue);
                    continue;
                }

                // Issue #369: a bare sensitive key whose letters are
                // \uXXXX-escaped ("tok\u0065n <value>", incl. the
                // quadruple-encoded backslash form
                // "tok%2525255Cu0065n <value>", issue #383) is
                // deliberately obfuscated — unlike the plain benign
                // word in "Token Expired" — so the following spaced
                // token is its value. A consumed bare scheme /
                // credential still expecting its own spaced value
                // re-arms the skip (#205/#339 continuations) — narrowed
                // to the same condition as the other re-arm sites
                // (issue #372 review round, extended by issue #432 to
                // bare sensitive key names and bare sensitive tails):
                // a trailing-delimiter ("tok\u0065n token; expired") or
                // glued-value consumed token does not re-arm, so the
                // benign word after it survives.
                if (HasUnicodeEscapeLetter(rawToken))
                {
                    i++; // consume the spaced value token
                    skipNext = IsBareAuthSchemeToken(next) ||
                               ExpectsSpacedValueAfterConsumedToken(next);
                    continue;
                }
            }

            if (IsCredentialToken(rawToken, out var skipValueToken))
            {
                skipNext = skipValueToken;
                continue;
            }

            // Benign tokens survive whole; glued Unicode whitespace
            // inside one is normalised to single spaces (issue #369:
            // "Bad<EM SPACE>Request" → "Bad Request", words kept). A
            // token that is only such whitespace contributes nothing.
            var cleaned = NormalizeUnicodeWhitespace(StripBareUserInfo(rawToken));
            if (cleaned.Length == 0)
                continue;
            if (builder.Length > 0)
                builder.Append(' ');
            builder.Append(cleaned);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Collapses runs of Unicode whitespace (other than the plain space
    /// tokens are already split on) to single spaces and trims them —
    /// benign glued-Unicode phrases are normalised, never dropped (#369).
    /// </summary>
    private static string NormalizeUnicodeWhitespace(string text)
    {
        if (text.Length == 0)
            return text;
        var builder = new StringBuilder(text.Length);
        var inRun = false;
        foreach (var c in text)
        {
            if (c != ' ' && char.IsWhiteSpace(c))
            {
                if (!inRun && builder.Length > 0)
                    builder.Append(' ');
                inRun = true;
            }
            else
            {
                builder.Append(c);
                inRun = false;
            }
        }

        return builder.ToString().TrimEnd(' ');
    }

    /// <summary>
    /// True when the token contains a \uXXXX escape for a letter/digit/
    /// '_'-style key character, directly or after up to four percent
    /// passes revealing one ("tok\u0065n", "tok%5Cu0065n",
    /// "tok%2525255Cu0065n", issues #369/#383) — the same bounded
    /// budget as <see cref="DecodeEscapesBounded"/>: at most four
    /// percent passes (the #307 quadruple bound), with the unicode
    /// check applied at every stage including once after the fourth
    /// percent pass, so a quadruple-encoded backslash is covered
    /// within the same quadruple percent bound, while a
    /// quintuple-encoded backslash ("%252525255Cu0065") stays past
    /// the bound.
    /// </summary>
    private static bool HasUnicodeEscapeLetter(string token)
    {
        var stage = token;
        for (var pass = 0; pass <= 4; pass++)
        {
            if (DecodeUnicodeEscapes(stage) != stage)
                return true;
            if (pass == 4 || !stage.Contains('%'))
                return false;
            var next = DecodePercentEscapes(stage);
            if (next == stage)
                return false;
            stage = next;
        }

        return false;
    }

    /// <summary>
    /// True when the token is credential-shaped and must be dropped whole:
    /// a sensitive assignment in any segment ("token:…", "token%3D…",
    /// "\"token\":\"…\""), a bare auth scheme ("Bearer", "Basic:…",
    /// "Authorization:Bearer"), or a bare sensitive key glued to its value
    /// by a segment delimiter ("token;…", "token,…", "token%20…",
    /// "Bearer%20…"). When the credential
    /// value is not inside the token (empty assignment value, or an auth
    /// scheme as the value), <paramref name="skipValueToken"/> asks the
    /// caller to also drop the following spaced token.
    /// </summary>
    private static bool IsCredentialToken(string token, out bool skipValueToken)
    {
        skipValueToken = false;
        var segments = SplitSegments(token);

        int lastNonEmpty = -1;
        for (var s = 0; s < segments.Count; s++)
        {
            if (TrimWrappers(segments[s]).Length > 0)
                lastNonEmpty = s;
        }

        var drop = false;
        // Issue #432 suffix-junk cache, computed lazily on the first
        // non-final bare-tail segment so plain tokens pay nothing.
        bool[]? followingAllJunk = null;
        for (var s = 0; s < segments.Count; s++)
        {
            var core = TrimWrappers(segments[s]);
            if (core.Length == 0)
                continue;

            if (IsAuthScheme(DecodeEscapesBounded(core)))
            {
                drop = true;
                if (s == lastNonEmpty)
                    skipValueToken = true; // "Bearer <value>" spaced form
                continue;
            }

            // Separator-run segment after a dropped sensitive segment
            // ("token;== <value>", "Bearer;== <value>", issue #328): the
            // run is the assignment separator, so when it is the last
            // non-empty segment the credential is the following spaced
            // token. Only arms the skip once the token is already being
            // dropped, so benign runs ("foo;== bar") stay untouched.
            if (IsSeparatorRun(core))
            {
                if (drop && s == lastNonEmpty)
                    skipValueToken = true;
                continue;
            }

            // Separator-wrapped bare auth scheme segment ("token;==Bearer
            // <value>", "token;Bearer== <value>", issue #328): same as a
            // bare scheme segment — it still expects its spaced value. A
            // scheme with a glued value ("Bearer:SECRET") is not bare and
            // falls through to the assignment check below, so the token
            // after it is never over-skipped.
            if (IsBareAuthSchemeToken(segments[s]))
            {
                drop = true;
                if (s == lastNonEmpty)
                    skipValueToken = true;
                continue;
            }

            // Issue #308: TryFindAssignment scans EVERY separator in the
            // segment and returns the first sensitive assignment, so a
            // non-sensitive earliest separator ("foo:token=…") no longer
            // abandons the segment. When no sensitive assignment exists,
            // fall through to the bare-tail check below.
            var hasAssignment = TryFindAssignment(segments[s], out var key, out var value);
            if (hasAssignment && IsSensitiveKey(key))
            {
                drop = true;
                if (s == lastNonEmpty)
                {
                    var valueCore = TrimWrappers(value);
                    // A glued separator-run remainder ("token== <value>",
                    // "token%3D%3D <value>") is an empty value after the
                    // one separator run (#250), so the spaced token that
                    // follows is the credential, like "token= <value>".
                    if (valueCore.Length == 0 || IsStandaloneSeparator(value) || IsBareAuthSchemeToken(value))
                        skipValueToken = true; // value is the next token
                }
                continue;
            }

            // Bare sensitive key / auth scheme glued after an assignment
            // separator in the same segment (issue #308): the value is
            // spaced in the following token when this segment is the last
            // non-empty one ("foo:token <value>", "foo:Bearer <value>"),
            // mirroring the multi-segment bare-key handling below.
            // Issue #432: a non-final bare-tail segment also arms the skip
            // when every following non-empty segment is benign junk
            // ("foo:access_token;bar <value>", "foo:access_token;bar:
            // <value>") — trailing junk must not move the sensitive tail
            // out of last position to hide its spaced value. An
            // assignment-bearing following segment with a glued value
            // ("foo:access_token;bar=baz …") is not junk and never arms
            // via this segment (the #372 glued-value guard).
            if (HasBareSensitiveTail(segments[s]))
            {
                drop = true;
                if (s == lastNonEmpty ||
                    (followingAllJunk ??= FollowingAllJunkBySegment(segments))[s])
                    skipValueToken = true;
                continue;
            }

            // Bare sensitive key in a multi-segment token: the value is
            // glued in a following segment ("token;VALUE"), or — when the
            // key is the last non-empty segment ("token; VALUE") — spaced.
            // Only when the segment has no assignment separator at all
            // (the pre-#308 shape): a segment with a non-sensitive
            // assignment ("==SECRET…" in "token;==SECRET…") is a glued
            // value, not a bare key expecting a spaced one, so the
            // following benign word must not be over-skipped (#328).
            // Issue #362: a later segment after an already-dropped
            // sensitive segment is in value position, so it arms the
            // spaced-value skip only when its trailing word segment is
            // itself sensitive ("token;access_token <value>"); a glued
            // value segment that merely starts with a sensitive piece
            // ("access_token;SECRET… trailing") is the first segment's
            // value in this token, not a new bare key. The first
            // sensitive segment ("foo;password_hint <value>") keeps the
            // original any-piece behaviour.
            if (!hasAssignment && segments.Count > 1)
            {
                var bareKey = ExtractKey(segments[s]);
                if (IsSensitiveKey(bareKey))
                {
                    var alreadyDropped = drop;
                    drop = true;
                    if (s == lastNonEmpty &&
                        (!alreadyDropped || HasTrailingSensitiveSegment(bareKey)))
                        skipValueToken = true;
                }
            }
        }

        return drop;
    }

    /// <summary>
    /// True when a credential token that was CONSUMED as another
    /// assignment's spaced/glued value still expects its own spaced value
    /// — the narrow re-arm condition of issue #372, extended by issue
    /// #432. Qualifications are judged on the token's segments:
    /// <list type="bullet">
    /// <item>the token itself is a bare/compound sensitive key name with
    /// no glued value ("token", "access_token", "apitoken"), judged by
    /// <see cref="IsBareSensitiveKeyToken"/> — a single segment with no
    /// assignment separator, so a trailing-delimiter token ("token;")
    /// never qualifies (issue #432);</item>
    /// <item>the last non-empty segment is a separator run ("token;=="),
    /// or a bare /
    /// separator-wrapped auth scheme ("token;==Bearer", "token;Bearer==",
    /// "Bearer");</item>
    /// <item>the last segment is an assignment whose value is a bare auth
    /// scheme ("token==Bearer", "foo:Bearer": the scheme's spaced value
    /// is the credential) or whose sensitive key's value is empty after
    /// its separator run ("token==": the spaced token is the value);</item>
    /// <item>the last segment's tail after its last separator is a bare
    /// auth scheme ("a:b:Bearer");</item>
    /// <item>the segment carries a sensitive bare tail glued after a
    /// multi-unit separator run ("foo==access_token", and the
    /// "==access_token" segment of "token;==access_token", issue #362),
    /// or — issue #432 — a bare sensitive tail after a single separator
    /// ("foo:access_token"), including a non-final such segment followed
    /// only by benign junk segments ("foo:access_token;bar"), provided
    /// the segment carries no sensitive assignment with a glued value.</item>
    /// </list>
    /// A trailing segment delimiter ("token;") and glued values
    /// ("token=SECRET", "Bearer:SECRET", "foo:access_token=SECRET") do
    /// NOT qualify: as a consumed value they are already complete, so the
    /// following benign word survives (#372, preserved by #432). Apart
    /// from the bare-key-name check (which is by definition not a
    /// credential token on its own), the token must still be
    /// credential-shaped overall (<see cref="IsCredentialToken"/>), so a
    /// benign run tail ("foo;==") never arms a skip. This predicate is
    /// used ONLY at the three re-arm sites in
    /// <see cref="ScrubBareCredentials"/> (the empty-assignment skip
    /// continuation, the spaced-key glued-value site, and the
    /// \u-escaped bare-key site, issue #372 review round); the initial arm for a
    /// standalone token keeps the broader <c>skipValueToken</c> semantics
    /// ("foo:access_token &lt;value&gt;" as a standalone token still drops
    /// its spaced value, #344/#362).
    /// </summary>
    private static bool ExpectsSpacedValueAfterConsumedToken(string token)
    {
        // Issue #432: the consumed token is itself a bare/compound
        // sensitive key name with no glued value ("Authorization: token
        // <value>", "token: access_token <value>", "Bearer token
        // <value>"). A bare key alone is not a credential token, so this
        // check precedes the credential-shape gate; a trailing segment
        // delimiter ("token;") is multi-segment and never qualifies.
        // The trailing-word-segment rule (#362) applies here too, so a
        // consumed value that merely starts with a sensitive piece
        // ("SECRET…") does not chain the skip onto the following word.
        if (IsBareSensitiveKeyToken(token) &&
            HasTrailingSensitiveSegment(ExtractKey(token)))
            return true;

        if (!IsCredentialToken(token, out _))
            return false;

        var segments = SplitSegments(token);
        string? lastSegment = null;
        var lastNonEmpty = -1;
        for (var s = 0; s < segments.Count; s++)
        {
            if (TrimWrappers(segments[s]).Length > 0)
            {
                lastSegment = segments[s];
                lastNonEmpty = s;
            }
        }

        if (lastSegment == null)
            return false;

        if (IsSeparatorRun(TrimWrappers(lastSegment)) ||
            IsBareAuthSchemeToken(lastSegment))
            return true;

        if (TryFindAssignment(lastSegment, out var key, out var value))
        {
            if (IsBareAuthSchemeToken(value))
                return true;
            if (IsSensitiveKey(key) && TrimWrappers(value).Length == 0)
                return true;
        }

        var separators = FindAssignmentSeparators(lastSegment);
        if (separators.Count > 0)
        {
            var (tailIndex, tailLength) = separators[^1];
            var tail = TrimWrappers(lastSegment[(tailIndex + tailLength)..]);
            if (tail.Length > 0 && IsAuthScheme(DecodeEscapesBounded(tail)))
                return true;
        }

        if (HasBareSensitiveTail(lastSegment) && HasAdjacentSeparators(lastSegment))
            return true;

        // Issue #432: a bare sensitive tail after a single separator
        // ("foo:access_token") also expects its spaced value when the
        // token was consumed ("Authorization: foo:access_token
        // <value>"), as does a non-final such segment followed only by
        // benign junk segments ("foo:access_token;bar <value>"). A
        // segment carrying a sensitive assignment with a glued value
        // ("foo:access_token=SECRET") never qualifies through its tail:
        // the value is already inside the token (#372 glued guard).
        bool[]? followingAllJunk = null;
        for (var s = 0; s < segments.Count; s++)
        {
            if (TrimWrappers(segments[s]).Length == 0)
                continue;
            if (!HasBareSensitiveTail(segments[s]))
                continue;
            if (TryFindAssignment(segments[s], out var tailKey, out var tailValue) &&
                IsSensitiveKey(tailKey) &&
                TrimWrappers(tailValue).Length > 0 &&
                !IsBareAuthSchemeToken(tailValue))
                continue;
            if (s == lastNonEmpty ||
                (followingAllJunk ??= FollowingAllJunkBySegment(segments))[s])
                return true;
        }

        return false;
    }

    /// <summary>
    /// For each segment index, whether every following segment is benign
    /// junk (issue #432): an empty or separator-run segment, a plain
    /// non-sensitive word ("bar"), or a non-sensitive assignment with an
    /// empty value ("bar:"). Issue #452 pins the plain-word case as the
    /// fail-closed accepted bound: a plain segment ("hunter2") may be
    /// the glued credential value, but it is indistinguishable from
    /// junk hiding a spaced credential, so the following word is
    /// dropped too (see class remarks).
    /// An assignment-bearing segment with a glued
    /// value ("bar=baz"), a sensitive assignment, a bare sensitive key,
    /// or a bare auth scheme is not junk — its own handling decides any
    /// skip, so a bare-tail segment never arms through it. Computed as
    /// one reverse suffix scan (each segment judged once), keeping the
    /// recognition work a bounded linear multiplier per token.
    /// </summary>
    private static bool[] FollowingAllJunkBySegment(List<string> segments)
    {
        var result = new bool[segments.Count];
        var suffixAllJunk = true;
        for (var s = segments.Count - 1; s >= 0; s--)
        {
            result[s] = suffixAllJunk;
            if (!IsBenignJunkSegment(segments[s]))
                suffixAllJunk = false;
        }

        return result;
    }

    private static bool IsBenignJunkSegment(string segment)
    {
        var core = TrimWrappers(segment);
        if (core.Length == 0)
            return true;
        if (IsSeparatorRun(core))
            return true;
        if (IsAuthScheme(DecodeEscapesBounded(core)))
            return false;
        if (TryFindAssignment(segment, out var key, out var value))
        {
            if (IsSensitiveKey(key))
                return false;
            // Assignment-bearing with a glued value ("bar=baz") is not
            // junk; an empty-value non-sensitive assignment ("bar:") is.
            return TrimWrappers(value).Length == 0;
        }

        // Plain non-sensitive word: junk (#432), pinned fail-closed
        // even though it may be a glued value ("hunter2", #452).
        return !IsSensitiveKey(ExtractKey(segment));
    }

    /// <summary>
    /// True when a segment contains two assignment separators directly
    /// adjacent to each other (a multi-unit separator run glued inside
    /// the segment, literal or encoded: "foo==…", "foo%3D%3D…", "==…").
    /// Used by the issue #372 run-adjacent-tail re-arm check; a single
    /// separator ("foo:access_token") is not a run.
    /// </summary>
    private static bool HasAdjacentSeparators(string segment)
    {
        var separators = FindAssignmentSeparators(segment);
        for (var i = 1; i < separators.Count; i++)
        {
            // Adjacent (touching) or overlapping separator occurrences:
            // the second starts no later than the first one's end.
            if (separators[i].Index <= separators[i - 1].Index + separators[i - 1].Length)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Splits a token on the segment delimiters ';', '&amp;' and ',' (and
    /// their percent-encoded forms "%3B"/"%26"/"%2C"), plus the
    /// percent-encoded whitespace "%20"/"%09" (issue #204) and
    /// "%0B"/"%0C" (issue #234 — glued inside one token they separate a
    /// credential name/scheme from its value: "token%20…", "Bearer%20…",
    /// "token%0B…"). Double-encoded forms ("%2520", "%250B", "%253B", …,
    /// one extra decode level, #234), triple-encoded forms ("%252520",
    /// "%25250B", "%25253B", …, two extra decode levels, #250) and
    /// quadruple-encoded forms ("%25252520", "%2525250B", "%2525253B", …,
    /// three extra decode levels, #307) delimit the same way. A trailing
    /// delimiter yields a trailing empty segment, which callers treat via
    /// the last non-empty segment ("token; VALUE" vs "token;VALUE",
    /// "token%20 VALUE" likewise).
    /// </summary>
    private static List<string> SplitSegments(string token)
    {
        var segments = new List<string>();
        var start = 0;
        var i = 0;
        while (i < token.Length)
        {
            int delimiterLength = SegmentDelimiterLengthAt(token, i);
            if (delimiterLength == 0)
            {
                i++;
                continue;
            }

            segments.Add(token[start..i]);
            i += delimiterLength;
            start = i;
        }

        segments.Add(token[start..]);
        return segments;
    }

    private static int SegmentDelimiterLengthAt(string text, int index)
    {
        if (text[index] is ';' or '&' or ',')
            return 1;
        // Glued Unicode whitespace inside a token is a segment delimiter
        // like "%20" (issue #369; NBSP is normalised to a plain space in
        // ScrubBareCredentials before tokenising, so it never reaches here).
        if (text[index] != ' ' && char.IsWhiteSpace(text[index]))
            return 1;
        // \uXXXX escapes for ';'/'&'/',', and for whitespace, delimit the
        // same way (issue #369), incl. percent-encoded-backslash forms.
        int unicodeLength = UnicodeEscapeLengthAt(text, index, out var decoded);
        if (unicodeLength > 0 && (decoded is ';' or '&' or ',' || char.IsWhiteSpace(decoded)))
            return unicodeLength;
        if (text[index] != '%')
            return 0;
        int length = EncodedEscapeLengthAt(text, index, "3B");
        if (length == 0)
            length = EncodedEscapeLengthAt(text, index, "26");
        if (length == 0)
            length = EncodedEscapeLengthAt(text, index, "2C");
        return length != 0 ? length : EncodedWhitespaceLengthAt(text, index);
    }

    /// <summary>
    /// Length of the percent-escape for <paramref name="code"/> at
    /// <paramref name="index"/>: 3 for the single-encoded "%XX" form, 5 for
    /// the double-encoded "%25XX" form (one extra decode level, issue
    /// #234), 7 for the triple-encoded "%2525XX" form (two extra decode
    /// levels, issue #250), 9 for the quadruple-encoded "%252525XX" form
    /// (three extra decode levels, issue #307), else 0. Bounded by
    /// construction — no decode loop, so quintuple-encoded-and-beyond
    /// forms ("%25252525XX") never match.
    /// </summary>
    private static int EncodedEscapeLengthAt(string text, int index, string code)
    {
        if (index + 8 < text.Length && text[index] == '%' &&
            text.AsSpan(index + 1, 2).Equals("25", StringComparison.OrdinalIgnoreCase) &&
            text.AsSpan(index + 3, 2).Equals("25", StringComparison.OrdinalIgnoreCase) &&
            text.AsSpan(index + 5, 2).Equals("25", StringComparison.OrdinalIgnoreCase) &&
            text.AsSpan(index + 7, 2).Equals(code, StringComparison.OrdinalIgnoreCase))
            return 9;
        if (index + 6 < text.Length && text[index] == '%' &&
            text.AsSpan(index + 1, 2).Equals("25", StringComparison.OrdinalIgnoreCase) &&
            text.AsSpan(index + 3, 2).Equals("25", StringComparison.OrdinalIgnoreCase) &&
            text.AsSpan(index + 5, 2).Equals(code, StringComparison.OrdinalIgnoreCase))
            return 7;
        if (index + 4 < text.Length && text[index] == '%' &&
            text.AsSpan(index + 1, 2).Equals("25", StringComparison.OrdinalIgnoreCase) &&
            text.AsSpan(index + 3, 2).Equals(code, StringComparison.OrdinalIgnoreCase))
            return 5;
        if (index + 2 < text.Length && text[index] == '%' &&
            text.AsSpan(index + 1, 2).Equals(code, StringComparison.OrdinalIgnoreCase))
            return 3;
        return 0;
    }

    /// <summary>
    /// Length (3, 5, 7 or 9) of an encoded assignment/segment punctuation
    /// separator ("=", ":", ";", ",") at <paramref name="index"/>, single-,
    /// double-, triple- or quadruple-encoded (#307); 0 when there is none.
    /// </summary>
    private static int EncodedPunctuationSeparatorLengthAt(string text, int index)
    {
        int length = EncodedEscapeLengthAt(text, index, "3D");
        if (length == 0)
            length = EncodedEscapeLengthAt(text, index, "3A");
        if (length == 0)
            length = EncodedEscapeLengthAt(text, index, "3B");
        if (length == 0)
            length = EncodedEscapeLengthAt(text, index, "2C");
        if (length == 0)
        {
            // \uXXXX separator escapes (issue #369), incl. the
            // percent-encoded-backslash "%5CuXXXX" ladder forms.
            int unicodeLength = UnicodeEscapeLengthAt(text, index, out var decoded);
            if (unicodeLength > 0 && decoded is '=' or ':' or ';' or ',')
                length = unicodeLength;
        }

        return length;
    }

    /// <summary>
    /// Length of a \uXXXX escape at <paramref name="index"/> decoding to
    /// <paramref name="decoded"/> (issue #369): 6 for the literal
    /// "\uXXXX" form (either hex case, 'u'/'U'), or 8/10/12/14 for the
    /// percent-encoded-backslash forms ("%5CuXXXX", "%255CuXXXX",
    /// "%25255CuXXXX", "%2525255CuXXXX" — the same quadruple bound as
    /// the percent ladder); 0 when there is none or the hex is invalid.
    /// Quintuple-and-beyond backslash encodings never match.
    /// </summary>
    private static int UnicodeEscapeLengthAt(string text, int index, out char decoded)
    {
        decoded = '\0';
        if (index + 5 < text.Length && text[index] == '\\' &&
            (text[index + 1] is 'u' or 'U') &&
            Uri.IsHexDigit(text[index + 2]) && Uri.IsHexDigit(text[index + 3]) &&
            Uri.IsHexDigit(text[index + 4]) && Uri.IsHexDigit(text[index + 5]))
        {
            decoded = (char)Convert.ToInt32(text.Substring(index + 2, 4), 16);
            return 6;
        }

        if (text[index] != '%')
            return 0;
        // Percent-encoded backslash: "%" + "25"×extra + "5C", then "uXXXX".
        for (int extra = 3; extra >= 0; extra--)
        {
            int length = 3 + 2 * extra + 5;
            if (index + length > text.Length)
                continue;
            var ok = true;
            for (int k = 0; k < extra && ok; k++)
                ok = text[index + 1 + 2 * k] == '2' && text[index + 2 + 2 * k] == '5';
            if (!ok)
                continue;
            int slash = index + 1 + 2 * extra;
            if (text[slash] != '5' || text[slash + 1] is not ('C' or 'c') ||
                text[slash + 2] is not ('u' or 'U') ||
                !Uri.IsHexDigit(text[slash + 3]) || !Uri.IsHexDigit(text[slash + 4]) ||
                !Uri.IsHexDigit(text[slash + 5]) || !Uri.IsHexDigit(text[slash + 6]))
                continue;
            decoded = (char)Convert.ToInt32(text.Substring(slash + 3, 4), 16);
            return length;
        }

        return 0;
    }

    /// <summary>
    /// Length of a percent-encoded UTF-8 Unicode-whitespace sequence at
    /// <paramref name="index"/> (issue #369): "%C2%A0" (NBSP), "%C2%85"
    /// (NEL) and the "%E2%80%80"-style U+2000–U+200A/U+2028/U+2029/U+202F,
    /// "%E2%81%9F" (U+205F), "%E3%80%80" (U+3000) and "%E1%9A%80" (U+1680)
    /// forms, each byte re-encoded to the same quadruple bound
    /// ("%25C2%25A0" … "%252525C2%252525A0"); 0 otherwise. Recognition
    /// only — benign encoded text is never rewritten.
    /// </summary>
    private static int EncodedUtf8WhitespaceLengthAt(string text, int index)
    {
        // UTF-8 byte sequences decoding (as chars) to Unicode whitespace.
        ReadOnlySpan<string> sequences =
        [
            "C285", "C2A0",
            "E19A80",
            "E28080", "E28081", "E28082", "E28083", "E28084", "E28085",
            "E28086", "E28087", "E28088", "E28089", "E2808A", "E280A8",
            "E280A9", "E280AF", "E2819F", "E38080",
        ];
        for (int extra = 3; extra >= 0; extra--)
        {
            foreach (var sequence in sequences)
            {
                int byteCount = sequence.Length / 2;
                int perByte = 3 + 2 * extra;
                int length = byteCount * perByte;
                if (index + length > text.Length)
                    continue;
                var ok = true;
                for (int b = 0; b < byteCount && ok; b++)
                {
                    int at = index + b * perByte;
                    if (text[at] != '%')
                        ok = false;
                    for (int k = 0; k < extra && ok; k++)
                        ok = text[at + 1 + 2 * k] == '2' && text[at + 2 + 2 * k] == '5';
                    if (!ok)
                        break;
                    int codeAt = at + 1 + 2 * extra;
                    ok = text.AsSpan(codeAt, 2).Equals(sequence.AsSpan(2 * b, 2), StringComparison.OrdinalIgnoreCase);
                }

                if (ok)
                    return length;
            }
        }

        return 0;
    }

    /// <summary>
    /// Length (3, 5, 7 or 9) of an encoded-whitespace escape at
    /// <paramref name="index"/>: "%20" (space), "%09" (tab), "%0B"
    /// (vertical tab) or "%0C" (form feed), or the double-encoded "%2520"
    /// / "%2509" / "%250B" / "%250C" forms (issues #204/#234), the
    /// triple-encoded "%252520"-style forms (issue #250) and the
    /// quadruple-encoded "%25252520"-style forms (issue #307); else 0.
    /// </summary>
    private static int EncodedWhitespaceLengthAt(string text, int index)
    {
        // Literal glued Unicode whitespace (issue #369) and \uXXXX
        // escapes decoding to whitespace ("\u0020", "\u0009", "\u00A0",
        // "\u2003", …), incl. percent-encoded-backslash forms.
        if (text[index] != ' ' && char.IsWhiteSpace(text[index]))
            return 1;
        int unicodeLength = UnicodeEscapeLengthAt(text, index, out var decoded);
        if (unicodeLength > 0 && char.IsWhiteSpace(decoded))
            return unicodeLength;
        int utf8Length = EncodedUtf8WhitespaceLengthAt(text, index);
        if (utf8Length > 0)
            return utf8Length;
        if (index + 8 < text.Length && text[index] == '%' &&
            text.AsSpan(index + 1, 2).Equals("25", StringComparison.OrdinalIgnoreCase) &&
            text.AsSpan(index + 3, 2).Equals("25", StringComparison.OrdinalIgnoreCase) &&
            text.AsSpan(index + 5, 2).Equals("25", StringComparison.OrdinalIgnoreCase) &&
            IsEncodedWhitespaceCode(text[index + 7], text[index + 8]))
            return 9;
        if (index + 6 < text.Length && text[index] == '%' &&
            text.AsSpan(index + 1, 2).Equals("25", StringComparison.OrdinalIgnoreCase) &&
            text.AsSpan(index + 3, 2).Equals("25", StringComparison.OrdinalIgnoreCase) &&
            IsEncodedWhitespaceCode(text[index + 5], text[index + 6]))
            return 7;
        if (index + 4 < text.Length && text[index] == '%' &&
            text.AsSpan(index + 1, 2).Equals("25", StringComparison.OrdinalIgnoreCase) &&
            IsEncodedWhitespaceCode(text[index + 3], text[index + 4]))
            return 5;
        if (index + 2 < text.Length && text[index] == '%' &&
            IsEncodedWhitespaceCode(text[index + 1], text[index + 2]))
            return 3;
        return 0;
    }

    private static bool IsEncodedWhitespaceCode(char hi, char lo)
        => (hi == '2' && lo == '0') ||
           (hi == '0' && (lo == '9' || lo is 'B' or 'b' or 'C' or 'c'));

    /// <summary>
    /// True when the whole text is one separator run (issue #250): one or
    /// more separator units — literal "=", ":", ";" or ",", or an encoded
    /// punctuation/whitespace escape (single-, double-, triple- or
    /// quadruple-encoded, #307, mixed freely) — and nothing else. A run is one separator, so
    /// "token %3D%3D …" drops its spaced value like "token %3D …" does.
    /// </summary>
    private static bool IsSeparatorRun(string text)
    {
        if (text.Length == 0)
            return false;
        for (int i = 0; i < text.Length;)
        {
            if (text[i] is '=' or ':' or ';' or ',')
            {
                i++;
                continue;
            }

            int length = EncodedPunctuationSeparatorLengthAt(text, i);
            if (length == 0)
                length = EncodedWhitespaceLengthAt(text, i);
            if (length == 0)
                return false;
            i += length;
        }

        return true;
    }

    /// <summary>
    /// Finds an assignment separator in a segment — '=' or ':' literally,
    /// or "%3D"/"%3A" percent-encoded (either hex case, the double-encoded
    /// "%253D"/"%253A" forms, issue #234, the triple-encoded
    /// "%25253D"/"%25253A" forms, issue #250, or the quadruple-encoded
    /// "%2525253D"/"%2525253A" forms, issue #307) — and returns the
    /// (percent-decoded, boundary-preserving) key before it and the raw
    /// value after it. Issue #308:
    /// EVERY separator in the segment is scanned (in order, keyed by the
    /// run immediately preceding each separator) and the first sensitive
    /// assignment wins; when no assignment is sensitive the earliest
    /// separator is returned as before, so callers that only test for the
    /// presence of an assignment keep their earlier behaviour. A separator
    /// is sensitive when EITHER key is sensitive (union, review of #320):
    /// the run immediately preceding it ("foo:token=…" → "token") OR the
    /// old leading-run key of the whole prefix (e.g. a sensitive name
    /// broken by a quote/dot before a second name run: the leading run
    /// is the sensitive one). Keying solely by the preceding run
    /// regressed those leading-sensitive shapes. Issue #328: a repeated
    /// separator run after the chosen separator is consumed whole
    /// ("token==…", "token:=…", "token%3D%3D…"), so a run-only remainder
    /// reports an empty value (the credential is the following spaced
    /// token) and a run before a bare auth scheme reports the scheme
    /// itself, while a run before a glued value reports that value.
    /// </summary>
    private static bool TryFindAssignment(string segment, out string key, out string value)
    {
        var separators = FindAssignmentSeparators(segment);
        if (separators.Count == 0)
        {
            key = string.Empty;
            value = string.Empty;
            return false;
        }

        foreach (var (index, length) in separators)
        {
            var precedingKey = ExtractPrecedingKey(segment, index);
            if (IsSensitiveKey(precedingKey))
            {
                key = precedingKey;
                value = segment[ConsumeSeparatorRun(segment, index + length)..];
                return true;
            }

            // Union with the pre-#308 leading-run key: a sensitive name
            // broken by a quote/dot before a second name run (its
            // preceding run is the second name) is still sensitive.
            var leadingKey = ExtractKey(segment[..index]);
            if (IsSensitiveKey(leadingKey))
            {
                key = leadingKey;
                value = segment[ConsumeSeparatorRun(segment, index + length)..];
                return true;
            }
        }

        var (firstIndex, firstLength) = separators[0];
        key = ExtractKey(segment[..firstIndex]);
        value = segment[ConsumeSeparatorRun(segment, firstIndex + firstLength)..];
        return true;
    }

    /// <summary>
    /// End index of the separator run starting at <paramref name="index"/>
    /// (issue #328): literal "=", ":", ";" or "," units plus their
    /// single-/double-/triple-/quadruple-encoded (#307) punctuation and
    /// encoded-whitespace forms, mixed freely — the same units <see cref="IsSeparatorRun"/>
    /// recognises. Returns <paramref name="index"/> unchanged when no
    /// separator starts there.
    /// </summary>
    private static int ConsumeSeparatorRun(string text, int index)
    {
        int end = index;
        while (end < text.Length)
        {
            if (text[end] is '=' or ':' or ';' or ',')
            {
                end++;
                continue;
            }

            int length = EncodedPunctuationSeparatorLengthAt(text, end);
            if (length == 0)
                length = EncodedWhitespaceLengthAt(text, end);
            if (length == 0)
                break;
            end += length;
        }

        return end;
    }

    /// <summary>
    /// Every assignment separator occurrence in a segment ('=' / ':' and
    /// their single-, double-, triple- and quadruple-encoded forms
    /// (issue #307), either hex case), in ascending index order. Bounded
    /// by construction, like the rest of the separator recognition:
    /// quintuple-encoded-and-beyond forms never match.
    /// </summary>
    private static List<(int Index, int Length)> FindAssignmentSeparators(string segment)
    {
        var separators = new List<(int Index, int Length)>();
        for (var i = 0; i < segment.Length; i++)
        {
            if (segment[i] is '=' or ':')
                separators.Add((i, 1));
        }

        void AddAll(string encoded, int length)
        {
            int at = 0;
            while ((at = segment.IndexOf(encoded, at, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                separators.Add((at, length));
                at += length;
            }
        }

        AddAll("%3D", 3);
        AddAll("%3A", 3);
        AddAll("%253D", 5);
        AddAll("%253A", 5);
        AddAll("%25253D", 7);
        AddAll("%25253A", 7);
        AddAll("%2525253D", 9);
        AddAll("%2525253A", 9);
        // \uXXXX separator escapes (issue #369), either hex case, incl.
        // the percent-encoded-backslash ladder to the same bound.
        AddAll("\\u003D", 6);
        AddAll("\\u003A", 6);
        AddAll("%5Cu003D", 8);
        AddAll("%5Cu003A", 8);
        AddAll("%255Cu003D", 10);
        AddAll("%255Cu003A", 10);
        AddAll("%25255Cu003D", 12);
        AddAll("%25255Cu003A", 12);
        AddAll("%2525255Cu003D", 14);
        AddAll("%2525255Cu003A", 14);
        separators.Sort((a, b) => a.Index != b.Index ? a.Index.CompareTo(b.Index) : b.Length.CompareTo(a.Length));
        return separators;
    }

    /// <summary>
    /// Key immediately preceding a separator at <paramref name="index"/>:
    /// percent-decoded (bounded, #350), the last
    /// letter/digit/'_'/'-'/'.' run before the separator taken verbatim —
    /// case and delimiters preserved so <see cref="IsSensitiveKey"/> can
    /// apply word/segment boundaries (issue #362: "foo:token=" → "token",
    /// "\"error\":\"token" → "token", "access%5Ftoken=" → "access_token").
    /// Taking the run before the separator (rather than from the segment
    /// start) is what lets a later sensitive key be recognised behind an
    /// earlier non-sensitive separator (issue #308).
    /// </summary>
    private static string ExtractPrecedingKey(string segment, int index)
    {
        var decoded = DecodeEscapesBounded(segment[..index]);
        int end = decoded.Length;
        while (end > 0 &&
               !(char.IsLetterOrDigit(decoded[end - 1]) || decoded[end - 1] is '_' or '-' or '.'))
            end--;
        if (end == 0)
            return string.Empty;

        int start = end;
        while (start > 0 &&
               (char.IsLetterOrDigit(decoded[start - 1]) || decoded[start - 1] is '_' or '-' or '.'))
            start--;

        return decoded[start..end];
    }

    /// <summary>
    /// True when a segment ends (after its last assignment separator) in a
    /// bare sensitive key or auth scheme with no glued value —
    /// "foo:token", "foo:Bearer", "{\"error\":\"token\"" (issue #308).
    /// The caller drops the token and, for the last non-empty segment,
    /// the following spaced token, mirroring the multi-segment bare-key
    /// handling ("token; &lt;value&gt;"). A segment with no assignment
    /// separator, or whose tail is a non-sensitive word
    /// ("Bad Request:" / "foo:bar"), is false.
    /// Issue #344: the tail may be a compound sensitive name — the
    /// sensitive key as a whole word segment of the tail
    /// ("foo:access_token", "a:b:client_secret", "foo:accessToken",
    /// "foo:access%5Ftoken") — recognised with the same boundary-aware
    /// sensitivity as the assignment scan (<see cref="IsSensitiveKey"/>),
    /// so a compound tail triggers the spaced-value scrub exactly like
    /// an exact canonical name, while tokenizer-like stems
    /// ("foo:tokenizer", "foo:auth-tokenize", issue #362) do not.
    /// Issue #362: a tail glued immediately after a multi-unit separator
    /// run ("foo==access_token", "foo;==access_token", encoded runs
    /// likewise) is the trailing segment after that run — it arms the
    /// spaced-value skip only when its trailing word segment is itself
    /// sensitive (or it is a bare auth scheme, which still expects its
    /// spaced value). The #328 glued-value counterexample is preserved:
    /// a run tail that is a value in this token ("==SECRET…" in
    /// "token;==SECRET… trailing", whose last word segment is not a
    /// sensitive key) never over-skips the following benign word.
    /// </summary>
    private static bool HasBareSensitiveTail(string segment)
    {
        var separators = FindAssignmentSeparators(segment);
        if (separators.Count == 0)
            return false;

        var (index, length) = separators[^1];
        var tail = TrimWrappers(segment[(index + length)..]);
        if (tail.Length == 0)
            return false;

        var decodedTail = DecodeEscapesBounded(tail);
        foreach (var c in decodedTail)
        {
            if (!(char.IsLetterOrDigit(c) || c is '_' or '-' or '.'))
                return false;
        }

        if (IsAuthScheme(decodedTail))
            return true;

        // A tail immediately after a multi-unit separator run is glued
        // to the run: only a sensitive trailing word segment (issue
        // #362) qualifies there, never a glued value (#328).
        foreach (var (otherIndex, otherLength) in separators)
        {
            if (otherIndex + otherLength == index || otherIndex == index + length)
                return HasTrailingSensitiveSegment(decodedTail);
        }

        return IsSensitiveKey(decodedTail);
    }

    /// <summary>
    /// True when the trailing word segment of a (decoded) bare tail is
    /// itself a sensitive key name (issue #362): the last
    /// letter-containing piece is a strong stem ("access_token" →
    /// "token", "accessToken" → "token"), an "api_key"-style pair
    /// ("api" + "key"), a glued strong suffix ("accesstoken"), or the
    /// whole tail is an exact sensitive name ("auth", "key"). A glued
    /// value tail ("SECRET_REASON_362" → last piece "reason") is false,
    /// so the word after it is never over-skipped (#328).
    /// </summary>
    private static bool HasTrailingSensitiveSegment(string decodedTail)
    {
        var pieces = SplitKeyPieces(decodedTail);
        if (pieces.Count == 0)
            return false;

        if (string.Concat(pieces) is "auth" or "authorization" or "cookie" or "session"
                or "credentials" or "credential" or "key" or "pass"
                or "bearer" or "basic" or "oauth")
            return true;

        int last = pieces.Count - 1;
        while (last > 0 && !ContainsLetter(pieces[last]))
            last--;
        var lastPiece = pieces[last];
        if (lastPiece is "token" or "password" or "passwd" or "secret" or "apikey")
            return true;
        if (HasStrongSuffix(lastPiece))
            return true;
        return last > 0 && pieces[last - 1] + lastPiece == "apikey";
    }

    private static bool ContainsLetter(string piece)
    {
        foreach (var c in piece)
        {
            if (char.IsLetter(c))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Credential-name key: percent-decoded (bounded, #350), leading
    /// wrapper punctuation skipped, the leading
    /// letter/digit/'_'/'-'/'.' run taken verbatim — case and
    /// delimiters preserved so <see cref="IsSensitiveKey"/> can apply
    /// word/segment boundaries (issue #362: "api_key" stays "api_key",
    /// "\"token\"" → "token", "access%5Ftoken" → "access_token").
    /// </summary>
    private static string ExtractKey(string text)
    {
        var decoded = DecodeEscapesBounded(text);
        int start = 0;
        while (start < decoded.Length &&
               !(char.IsLetterOrDigit(decoded[start]) || decoded[start] is '_' or '-' or '.'))
            start++;
        if (start >= decoded.Length)
            return string.Empty;

        int end = start;
        while (end < decoded.Length &&
               (char.IsLetterOrDigit(decoded[end]) || decoded[end] is '_' or '-' or '.'))
            end++;

        return decoded[start..end];
    }

    /// <summary>
    /// True when a credential-name key is sensitive, judged on word
    /// boundaries rather than substrings (issue #362). The key is split
    /// into pieces on '_', '-', '.' and camelCase/digit transitions
    /// (<see cref="SplitKeyPieces"/>, lowercased), and is sensitive when:
    /// the pieces joined are exactly a canonical name ("auth",
    /// "authorization", "cookie", "session", "credentials", "credential",
    /// "key", "pass", "bearer", "basic", "oauth"); any piece is a strong
    /// stem ("token", "password", "passwd", "secret") or "apikey", or
    /// two consecutive pieces join to "apikey" ("api_key", "APIKey"); or
    /// a piece carries a strong stem as a glued suffix ("accesstoken",
    /// "mysecret", "myapikey"). A stem that is only a prefix with
    /// letters glued after it carries no boundary and does not count:
    /// "tokenizer" / "auth-tokenize" (tokenize ✗, and "auth" is not the
    /// whole key) and "secretary" stay benign, while delimited or
    /// camelCase compounds ("access_token", "accessToken",
    /// "client_secret", "auth_token", "password_hint") still scrub.
    /// Issue #370: a stem glued as the prefix of a single lowercase
    /// piece likewise carries no boundary and stays benign here
    /// ("tokenvalue", "tokens", "secretvalue", "accesstokenvalue")
    /// — the pinned accepted-risk bound (ReasonPhraseScrubbing370Tests);
    /// the glued-suffix spellings ("accesstoken") remain sensitive
    /// via <see cref="HasStrongSuffix"/>.
    /// </summary>
    private static bool IsSensitiveKey(string key)
    {
        if (key.Length == 0)
            return false;

        var pieces = SplitKeyPieces(key);
        if (pieces.Count == 0)
            return false;

        if (string.Concat(pieces) is "auth" or "authorization" or "cookie" or "session"
                or "credentials" or "credential" or "key" or "pass"
                or "bearer" or "basic" or "oauth")
            return true;

        for (var i = 0; i < pieces.Count; i++)
        {
            var piece = pieces[i];
            if (piece is "token" or "password" or "passwd" or "secret" or "apikey")
                return true;
            if (HasStrongSuffix(piece))
                return true;
            if (i + 1 < pieces.Count && piece + pieces[i + 1] == "apikey")
                return true;
        }

        return false;
    }

    /// <summary>
    /// True when a single (already lowercased) piece ends with a strong
    /// sensitive stem and has a non-empty prefix glued before it
    /// ("accesstoken", "mysecret", "myapikey" — the glued-lowercase
    /// compound spellings, issue #362). A stem used as a prefix with
    /// letters after it ("tokenizer", "secretary") is not a suffix and
    /// stays benign.
    /// </summary>
    private static bool HasStrongSuffix(string piece)
        => (piece.Length > "token".Length && piece.EndsWith("token", StringComparison.Ordinal)) ||
           (piece.Length > "password".Length && piece.EndsWith("password", StringComparison.Ordinal)) ||
           (piece.Length > "passwd".Length && piece.EndsWith("passwd", StringComparison.Ordinal)) ||
           (piece.Length > "secret".Length && piece.EndsWith("secret", StringComparison.Ordinal)) ||
           (piece.Length > "apikey".Length && piece.EndsWith("apikey", StringComparison.Ordinal));

    /// <summary>
    /// Splits a credential-name key into lowercased word pieces
    /// (issue #362): boundaries are '_', '-', '.' (and any other
    /// non-alphanumeric char), camelCase transitions (lower/digit →
    /// upper, and acronym → word as in "APIKey" → "api", "key"), and
    /// letter ↔ digit transitions ("token123" → "token", "123").
    /// </summary>
    private static List<string> SplitKeyPieces(string key)
    {
        var pieces = new List<string>();
        var current = new StringBuilder();

        void Flush()
        {
            if (current.Length > 0)
            {
                pieces.Add(current.ToString().ToLowerInvariant());
                current.Clear();
            }
        }

        for (var i = 0; i < key.Length; i++)
        {
            var c = key[i];
            if (!char.IsLetterOrDigit(c))
            {
                Flush();
                continue;
            }

            if (current.Length > 0)
            {
                var prev = key[i - 1];
                bool boundary =
                    ((char.IsLower(prev) || char.IsDigit(prev)) && char.IsUpper(c)) ||
                    (char.IsUpper(prev) && char.IsUpper(c) && i + 1 < key.Length && char.IsLower(key[i + 1])) ||
                    (char.IsLetter(prev) && char.IsDigit(c)) ||
                    (char.IsDigit(prev) && char.IsLetter(c));
                if (boundary)
                    Flush();
            }

            current.Append(c);
        }

        Flush();
        return pieces;
    }

    /// <summary>Auth schemes whose following value is a credential.</summary>
    private static bool IsAuthScheme(string core)
        => string.Equals(core, "Bearer", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(core, "Basic", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(core, "OAuth", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when the token is just an auth scheme, optionally wrapped in
    /// punctuation or carrying trailing assignment separators ("Bearer:",
    /// "Bearer%3A") but no glued value — so the credential is the following
    /// spaced token ("Bearer &lt;value&gt;"). A scheme with a glued value
    /// ("Bearer:&lt;value&gt;") is false: that token already holds the
    /// credential and nothing after it belongs to the assignment.
    /// Percent-encoded spaces around the scheme ("%20Bearer",
    /// "Bearer%20", issue #204; "%0B"/"%0C" and the double-encoded
    /// "%2520"-style forms, issue #234) are stripped the same way, so a
    /// scheme value spelled with an encoded separator still continues the
    /// skip to its own value. Leading separator runs of any encoded
    /// punctuation/whitespace or literal separators ("%25253DBearer",
    /// issue #250) are stripped the same way. Percent-encoded letters
    /// inside the scheme itself are decoded (bounded, issue #350)
    /// before the comparison, so "Bear%65r" / "%42earer" continue the
    /// skip exactly like the plain scheme.
    /// </summary>
    private static bool IsBareAuthSchemeToken(string token)
    {
        var core = TrimWrappers(token);
        while (core.Length > 0)
        {
            core = TrimWrappers(core);
            if (core.Length == 0)
                break;
            int leading = EncodedPunctuationSeparatorLengthAt(core, 0);
            if (leading == 0)
                leading = EncodedWhitespaceLengthAt(core, 0);
            if (leading > 0)
            {
                core = core[leading..];
                continue;
            }

            if (core[0] is '=' or ':' or ';' or ',')
            {
                core = core[1..];
                continue;
            }

            break;
        }
        while (core.Length > 0)
        {
            int trailing = TrailingEncodedSeparatorLength(core);
            if (trailing > 0)
            {
                core = TrimWrappers(core[..^trailing]);
                continue;
            }

            if (core[^1] is '=' or ':' or ';' or ',')
            {
                core = TrimWrappers(core[..^1]);
                continue;
            }

            break;
        }

        return IsAuthScheme(DecodeEscapesBounded(core));
    }

    /// <summary>
    /// Length of the encoded separator (punctuation or whitespace,
    /// single- through quadruple-encoded, #307; \uXXXX and UTF-8
    /// Unicode-whitespace forms, #369) a string ends with; 0 if none.
    /// Tries suffix lengths longest-first (up to the longest possible
    /// unit, 27) and requires an exact unit match at that position.
    /// </summary>
    private static int TrailingEncodedSeparatorLength(string core)
    {
        for (int length = Math.Min(core.Length, 27); length >= 1; length--)
        {
            int at = core.Length - length;
            if (EncodedPunctuationSeparatorLengthAt(core, at) == length ||
                EncodedWhitespaceLengthAt(core, at) == length)
                return length;
        }

        return 0;
    }

    /// <summary>
    /// True for a single-segment token that is just a sensitive name with no
    /// separator ("token", "\"token\"") — the benign-looking form that only
    /// becomes an assignment when a separator token follows it.
    /// </summary>
    private static bool IsBareSensitiveKeyToken(string token)
    {
        var segments = SplitSegments(token);
        if (segments.Count != 1)
            return false;
        if (TryFindAssignment(segments[0], out _, out _))
            return false;
        var key = ExtractKey(segments[0]);
        return key.Length > 0 && IsSensitiveKey(key);
    }

    // True when the token (after wrapper punctuation) is exactly one
    // separator run — a single separator, or a repeated/mixed run treated
    // as one separator ("==", "%3D%3D", "%253D%253D", "%3D%253D", …,
    // issue #250; encoded-whitespace runs likewise, issues #204/#234).
    private static bool IsStandaloneSeparator(string token)
        => IsSeparatorRun(TrimWrappers(token));

    /// <summary>
    /// When a token starts (after wrapper punctuation) with an assignment
    /// separator, returns the remainder after that separator. A repeated
    /// separator run is consumed whole ("token %3D%3D&lt;value&gt;",
    /// "token %20%20&lt;value&gt;", "token %25253D&lt;value&gt;": issue #250, as
    /// for encoded-whitespace runs in #204/#234), so a run-only token
    /// reports an empty remainder (value is the next token) and a run
    /// before a bare auth scheme reports the scheme itself.
    /// </summary>
    private static bool TryStripLeadingSeparator(string token, out string remainder)
    {
        remainder = string.Empty;
        int start = 0;
        while (start < token.Length &&
               token[start] is '"' or '\'' or '(' or '<' or '[' or '{')
            start++;
        if (start >= token.Length)
            return false;

        int end = start;
        while (end < token.Length)
        {
            if (token[end] is '=' or ':' or ';' or ',')
            {
                end++;
                continue;
            }

            int length = EncodedPunctuationSeparatorLengthAt(token, end);
            if (length == 0)
                length = EncodedWhitespaceLengthAt(token, end);
            if (length == 0)
                break;
            end += length;
        }

        if (end == start)
            return false;
        remainder = token[end..];
        return true;
    }

    private static string TrimWrappers(string text)
        => text.Trim('"', '\'', '(', ')', '<', '>', '[', ']', '{', '}');

    /// <summary>
    /// Bounded repeated percent- and \u-decoding for name/scheme
    /// recognition (issues #350/#369/#383): at most four
    /// percent-decode passes over <see cref="DecodePercentEscapes"/>
    /// and at most five decode operations in total, each operation a
    /// percent pass (while the percent budget lasts and '%' escapes
    /// remain) or a <see cref="DecodeUnicodeEscapes"/> pass when
    /// percent decoding made no change (percent-stable), so single-
    /// ("%XX"), double- ("%25XX"), triple- ("%2525XX") and quadruple-
    /// ("%252525XX") encoded letters/underscore inside a sensitive
    /// key name or auth scheme are recognised ("t%256Fken" →
    /// "token", "Bear%65r" → "Bearer", "api%255Fkey" → "api_key") —
    /// the same quadruple bound the separator logic uses (#307),
    /// pinned from both sides in ReasonPhraseScrubbing350Tests —
    /// and \uXXXX-escaped letters are recognised the same way
    /// ("Bear\u0065r" → "Bearer", "tok\u0065n" → "token",
    /// "api\u005Fkey" → "api_key"), including the
    /// percent-encoded-backslash ladder ("%5Cu0065", "%255Cu0065",
    /// "%25255Cu0065", "%2525255Cu0065", issue #383): revealing a
    /// quadruple-encoded backslash costs the four percent passes
    /// and decoding the revealed \uXXXX is the fifth operation, so
    /// the unicode pass must not consume the percent budget — the
    /// percent sub-budget alone determines the encoding depth,
    /// keeping %5C handling consistent with the #307 quadruple
    /// bound and with the "%2525255CuXXXX" separator ladder.
    /// There is no unbounded decode loop: quintuple-encoded letters
    /// ("%25252525XX", five percent passes) and quintuple-encoded
    /// backslashes ("%252525255CuXXXX", five percent passes plus
    /// the unicode pass) stay (partially) encoded within the budget
    /// and therefore unrecognised, the accepted-risk bound pinned
    /// from both sides in ReasonPhraseScrubbing350Tests,
    /// ReasonPhraseScrubbing369Tests and
    /// ReasonPhraseScrubbing383Tests. Recognition-only — never used
    /// to build output, so benign text that merely contains encoded
    /// text passes through byte-identical.
    /// </summary>
    private static string DecodeEscapesBounded(string text)
    {
        var decoded = text;
        var percentPasses = 0;
        for (var op = 0; op < 5; op++)
        {
            string next;
            if (percentPasses < 4)
            {
                next = DecodePercentEscapes(decoded);
                if (next != decoded)
                    percentPasses++;
            }
            else
            {
                next = decoded;
            }

            if (next == decoded)
                next = DecodeUnicodeEscapes(decoded);
            if (next == decoded)
                break; // only invalid escapes left; they stay as-is
            decoded = next;
        }

        return decoded;
    }

    /// <summary>
    /// Decodes "\uXXXX" escapes (either hex case; only used to recognise
    /// credential names/schemes, never to build output). Invalid
    /// escapes are left as-is; this never throws on untrusted text.
    /// </summary>
    private static string DecodeUnicodeEscapes(string text)
    {
        if (!text.Contains('\\'))
            return text;

        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 5 < text.Length &&
                (text[i + 1] is 'u' or 'U') &&
                Uri.IsHexDigit(text[i + 2]) && Uri.IsHexDigit(text[i + 3]) &&
                Uri.IsHexDigit(text[i + 4]) && Uri.IsHexDigit(text[i + 5]))
            {
                builder.Append((char)Convert.ToInt32(text.Substring(i + 2, 4), 16));
                i += 5;
            }
            else
            {
                builder.Append(text[i]);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Decodes "%XX" escapes (ASCII-focused: only used to recognise
    /// credential names, never to build output). Invalid escapes are left
    /// as-is; this never throws on untrusted server text.
    /// </summary>
    private static string DecodePercentEscapes(string text)
    {
        if (!text.Contains('%'))
            return text;

        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '%' && i + 2 < text.Length &&
                Uri.IsHexDigit(text[i + 1]) && Uri.IsHexDigit(text[i + 2]))
            {
                builder.Append((char)Convert.ToInt32(text.Substring(i + 1, 2), 16));
                i += 2;
            }
            else
            {
                builder.Append(text[i]);
            }
        }

        return builder.ToString();
    }

    /// <summary>Strips bare "user:pass@" user-info from a token with no scheme.</summary>
    private static string StripBareUserInfo(string token)
    {
        if (token.Contains("://", StringComparison.Ordinal))
            return token; // scheme URLs are already scrubbed by ScrubUrlTokens

        // Encoded '@' ("%40" up to quadruple, issue #369) is the
        // userinfo delimiter exactly like the literal '@'. The LAST
        // '@' form wins (issue #431), mirroring LastEncodedAt in the
        // URL form (RedactUrlToken): an encoded '@' inside the password
        // ("user:%40CRED@host") must not win over the real delimiter,
        // or the remainder of the password leaks into the suffix.
        var (at, atLength) = LastEncodedAt(token, 0, token.Length);

        if (at < 0)
            return token;
        int colon = token.IndexOf(':');
        int encodedColon = token.IndexOf("%3A", StringComparison.OrdinalIgnoreCase);
        int doubleEncodedColon = token.IndexOf("%253A", StringComparison.OrdinalIgnoreCase);
        if (doubleEncodedColon >= 0 && (encodedColon < 0 || doubleEncodedColon < encodedColon))
            encodedColon = doubleEncodedColon;
        int tripleEncodedColon = token.IndexOf("%25253A", StringComparison.OrdinalIgnoreCase);
        if (tripleEncodedColon >= 0 && (encodedColon < 0 || tripleEncodedColon < encodedColon))
            encodedColon = tripleEncodedColon;
        int quadrupleEncodedColon = token.IndexOf("%2525253A", StringComparison.OrdinalIgnoreCase);
        if (quadrupleEncodedColon >= 0 && (encodedColon < 0 || quadrupleEncodedColon < encodedColon))
            encodedColon = quadrupleEncodedColon;
        // \u003A colon escapes (issue #369), incl. the "%5Cu003A" ladder.
        foreach (var form in new[]
                 {
                     "\\u003A", "%5Cu003A", "%255Cu003A", "%25255Cu003A", "%2525255Cu003A",
                 })
        {
            int candidate = token.IndexOf(form, StringComparison.OrdinalIgnoreCase);
            if (candidate >= 0 && (encodedColon < 0 || candidate < encodedColon))
                encodedColon = candidate;
        }

        int separator = colon < 0 ? encodedColon
            : encodedColon < 0 ? colon
            : Math.Min(colon, encodedColon);
        return separator >= 0 && separator < at ? token[(at + atLength)..] : token;
    }
}
