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
/// ReasonPhraseScrubbing350Tests).
/// Issue #339 pins the probed continuation shapes of that fix: a
/// multi-segment credential token consumed as an empty assignment's spaced
/// value ("Authorization: token;== …", "token: token;==Bearer …") or after a
/// bare sensitive key ("token :token;== …") still expects its own spaced
/// value when it ends in a separator run or a wrapped bare scheme, so the
/// skip continues through it exactly as it does through a bare scheme.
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

    private static int IndexOfEncodedDelimiter(string text)
    {
        int query = text.IndexOf("%3F", StringComparison.OrdinalIgnoreCase);
        int fragment = text.IndexOf("%23", StringComparison.OrdinalIgnoreCase);
        return query < 0 ? fragment : fragment < 0 ? query : Math.Min(query, fragment);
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
        int at = text.LastIndexOf('@', authorityEnd - 1);
        return at >= start ? text[..start] + text[(at + 1)..] : text;
    }

    private static string ScrubBareCredentials(string text)
    {
        var tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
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
                if (IsStandaloneSeparator(rawToken) || IsBareAuthSchemeToken(rawToken) ||
                    (IsCredentialToken(rawToken, out var continuationSkip) && continuationSkip))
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
                    // <value>"), or a multi-segment credential still
                    // expecting its spaced value ("token :token;== <value>",
                    // issue #339) means the credential is the following token.
                    skipNext = TrimWrappers(gluedValue).Length == 0 ||
                               IsBareAuthSchemeToken(gluedValue) ||
                               (IsCredentialToken(gluedValue, out var gluedSkip) && gluedSkip);
                    continue;
                }
            }

            if (IsCredentialToken(rawToken, out var skipValueToken))
            {
                skipNext = skipValueToken;
                continue;
            }

            if (builder.Length > 0)
                builder.Append(' ');
            builder.Append(StripBareUserInfo(rawToken));
        }

        return builder.ToString();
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
        for (var s = 0; s < segments.Count; s++)
        {
            var core = TrimWrappers(segments[s]);
            if (core.Length == 0)
                continue;

            if (IsAuthScheme(DecodePercentEscapesBounded(core)))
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
            if (HasBareSensitiveTail(segments[s]))
            {
                drop = true;
                if (s == lastNonEmpty)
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
        return length;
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
        var decoded = DecodePercentEscapesBounded(segment[..index]);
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

        var decodedTail = DecodePercentEscapesBounded(tail);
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
        var decoded = DecodePercentEscapesBounded(text);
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

        return IsAuthScheme(DecodePercentEscapesBounded(core));
    }

    /// <summary>
    /// Length (3, 5, 7 or 9) of the encoded separator (punctuation or
    /// whitespace, single-, double-, triple- or quadruple-encoded, #307)
    /// a string ends with; 0 if none.
    /// </summary>
    private static int TrailingEncodedSeparatorLength(string core)
    {
        if (core.Length >= 9)
        {
            if (EncodedPunctuationSeparatorLengthAt(core, core.Length - 9) == 9 ||
                EncodedWhitespaceLengthAt(core, core.Length - 9) == 9)
                return 9;
        }

        if (core.Length >= 7)
        {
            if (EncodedPunctuationSeparatorLengthAt(core, core.Length - 7) == 7 ||
                EncodedWhitespaceLengthAt(core, core.Length - 7) == 7)
                return 7;
        }

        if (core.Length >= 5)
        {
            if (EncodedPunctuationSeparatorLengthAt(core, core.Length - 5) == 5 ||
                EncodedWhitespaceLengthAt(core, core.Length - 5) == 5)
                return 5;
        }

        if (core.Length >= 3)
        {
            if (EncodedPunctuationSeparatorLengthAt(core, core.Length - 3) == 3 ||
                EncodedWhitespaceLengthAt(core, core.Length - 3) == 3)
                return 3;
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
    /// Bounded repeated percent-decoding for name/scheme recognition
    /// (issue #350): up to four single-decode passes over
    /// <see cref="DecodePercentEscapes"/>, so single- ("%XX"),
    /// double- ("%25XX"), triple- ("%2525XX") and quadruple-
    /// ("%252525XX") encoded letters/underscore inside a sensitive key
    /// name or auth scheme are recognised ("t%256Fken" → "token",
    /// "Bear%65r" → "Bearer", "api%255Fkey" → "api_key") — the same
    /// quadruple bound the separator logic uses (#307), pinned from
    /// both sides in ReasonPhraseScrubbing350Tests. There is no
    /// unbounded decode loop: quintuple-encoded-and-beyond forms stay
    /// (partially) encoded after four passes and therefore
    /// unrecognised, the accepted-risk bound. Recognition-only —
    /// never used to build output, so benign text that merely
    /// contains encoded text passes through byte-identical.
    /// </summary>
    private static string DecodePercentEscapesBounded(string text)
    {
        var decoded = text;
        for (var pass = 0; pass < 4; pass++)
        {
            if (!decoded.Contains('%'))
                break;
            var next = DecodePercentEscapes(decoded);
            if (next == decoded)
                break; // only invalid escapes left; they stay as-is
            decoded = next;
        }

        return decoded;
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

        int at = token.IndexOf('@');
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
        int separator = colon < 0 ? encodedColon
            : encodedColon < 0 ? colon
            : Math.Min(colon, encodedColon);
        return separator >= 0 && separator < at ? token[(at + 1)..] : token;
    }
}
