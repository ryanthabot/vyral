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
/// "token%250B…", "token%253D…"): a single bounded decode step, never a
/// decode loop, so triple-encoded forms stay untouched.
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
                // so keep skipping through it to the real credential.
                if (IsStandaloneSeparator(rawToken) || IsBareAuthSchemeToken(rawToken))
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
                    // Empty remainder, or a bare auth scheme ("token :Bearer
                    // <value>"), means the credential is the following token.
                    skipNext = TrimWrappers(gluedValue).Length == 0 ||
                               IsBareAuthSchemeToken(gluedValue);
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

            if (IsAuthScheme(core))
            {
                drop = true;
                if (s == lastNonEmpty)
                    skipValueToken = true; // "Bearer <value>" spaced form
                continue;
            }

            if (TryFindAssignment(segments[s], out var key, out var value))
            {
                if (IsSensitiveKey(key))
                {
                    drop = true;
                    if (s == lastNonEmpty)
                    {
                        var valueCore = TrimWrappers(value);
                        if (valueCore.Length == 0 || IsBareAuthSchemeToken(value))
                            skipValueToken = true; // value is the next token
                    }
                }
                continue;
            }

            // Bare sensitive key in a multi-segment token: the value is
            // glued in a following segment ("token;VALUE"), or — when the
            // key is the last non-empty segment ("token; VALUE") — spaced.
            if (segments.Count > 1 && IsSensitiveKey(ExtractKey(segments[s])))
            {
                drop = true;
                if (s == lastNonEmpty)
                    skipValueToken = true;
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
    /// one extra decode level, #234) delimit the same way. A trailing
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
    /// #234), else 0. Bounded by construction — no decode loop, so
    /// triple-encoded forms ("%2525XX") never match.
    /// </summary>
    private static int EncodedEscapeLengthAt(string text, int index, string code)
    {
        if (index + 2 < text.Length && text[index] == '%' &&
            text.AsSpan(index + 1, 2).Equals(code, StringComparison.OrdinalIgnoreCase))
            return 3;
        if (index + 4 < text.Length && text[index] == '%' &&
            text.AsSpan(index + 1, 2).Equals("25", StringComparison.OrdinalIgnoreCase) &&
            text.AsSpan(index + 3, 2).Equals(code, StringComparison.OrdinalIgnoreCase))
            return 5;
        return 0;
    }

    /// <summary>
    /// Length (3 or 5) of an encoded assignment/segment punctuation
    /// separator ("=", ":", ";", ",") at <paramref name="index"/>, single-
    /// or double-encoded; 0 when there is none.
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
    /// Length (3 or 5) of an encoded-whitespace escape at
    /// <paramref name="index"/>: "%20" (space), "%09" (tab), "%0B"
    /// (vertical tab) or "%0C" (form feed), or the double-encoded "%2520"
    /// / "%2509" / "%250B" / "%250C" forms (issues #204/#234); else 0.
    /// </summary>
    private static int EncodedWhitespaceLengthAt(string text, int index)
    {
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

    /// <summary>True when the whole text is one or more encoded-whitespace escapes.</summary>
    private static bool IsPercentEncodedSpaceRun(string text)
    {
        if (text.Length == 0)
            return false;
        for (int i = 0; i < text.Length;)
        {
            int length = EncodedWhitespaceLengthAt(text, i);
            if (length == 0)
                return false;
            i += length;
        }

        return true;
    }

    /// <summary>
    /// Finds the earliest assignment separator in a segment — '=' or ':'
    /// literally, or "%3D"/"%3A" percent-encoded (either hex case, or the
    /// double-encoded "%253D"/"%253A" forms, issue #234) — and returns the
    /// normalised key before it and the raw value after it.
    /// </summary>
    private static bool TryFindAssignment(string segment, out string normalizedKey, out string value)
    {
        int best = -1;
        int bestLength = 0;

        void Consider(int index, int length)
        {
            if (index >= 0 && (best < 0 || index < best))
            {
                best = index;
                bestLength = length;
            }
        }

        Consider(segment.IndexOf('='), 1);
        Consider(segment.IndexOf(':'), 1);
        Consider(segment.IndexOf("%3D", StringComparison.OrdinalIgnoreCase), 3);
        Consider(segment.IndexOf("%3A", StringComparison.OrdinalIgnoreCase), 3);
        Consider(segment.IndexOf("%253D", StringComparison.OrdinalIgnoreCase), 5);
        Consider(segment.IndexOf("%253A", StringComparison.OrdinalIgnoreCase), 5);

        if (best < 0)
        {
            normalizedKey = string.Empty;
            value = string.Empty;
            return false;
        }

        normalizedKey = ExtractKey(segment[..best]);
        value = segment[(best + bestLength)..];
        return true;
    }

    /// <summary>
    /// Normalised credential-name key: percent-decoded, leading wrapper
    /// punctuation skipped, the leading letter/digit/'_'/'-'/'.' run taken,
    /// then lowercased with '_', '-' and '.' removed ("api_key" → "apikey",
    /// "\"token\"" → "token", "access%5Ftoken" → "accesstoken").
    /// </summary>
    private static string ExtractKey(string text)
    {
        var decoded = DecodePercentEscapes(text);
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

        return decoded[start..end].ToLowerInvariant()
            .Replace("_", string.Empty).Replace("-", string.Empty).Replace(".", string.Empty);
    }

    private static bool IsSensitiveKey(string normalizedKey)
        => normalizedKey.Contains("token") ||
           normalizedKey.Contains("password") ||
           normalizedKey.Contains("passwd") ||
           normalizedKey.Contains("secret") ||
           normalizedKey.Contains("apikey") ||
           normalizedKey is "auth" or "authorization" or "cookie" or "session"
               or "credentials" or "credential" or "key" or "pass"
               or "bearer" or "basic" or "oauth";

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
    /// skip to its own value.
    /// </summary>
    private static bool IsBareAuthSchemeToken(string token)
    {
        var core = TrimWrappers(token);
        int leading;
        while ((leading = EncodedWhitespaceLengthAt(core, 0)) > 0)
            core = TrimWrappers(core[leading..]);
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

        return IsAuthScheme(core);
    }

    /// <summary>
    /// Length (3 or 5) of the encoded separator (punctuation or
    /// whitespace, single- or double-encoded) a string ends with; 0 if none.
    /// </summary>
    private static int TrailingEncodedSeparatorLength(string core)
    {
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

    private static bool IsStandaloneSeparator(string token)
    {
        var core = TrimWrappers(token);
        if (core.Length == 1)
            return core[0] is '=' or ':' or ';' or ',';
        // Single- or double-encoded punctuation ("%3D"/"%253D", …), or a
        // run of encoded whitespace ("%20…"/"%2520…"/"%0B…").
        return core.Length > 0 &&
               (EncodedPunctuationSeparatorLengthAt(core, 0) == core.Length ||
                IsPercentEncodedSpaceRun(core));
    }

    /// <summary>
    /// When a token starts (after wrapper punctuation) with an assignment
    /// separator, returns the remainder after that separator.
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

        if (token[start] is '=' or ':' or ';' or ',')
        {
            remainder = token[(start + 1)..];
            return true;
        }

        int encodedLength = EncodedPunctuationSeparatorLengthAt(token, start);
        if (encodedLength > 0)
        {
            remainder = token[(start + encodedLength)..];
            return true;
        }

        // Percent-encoded whitespace leading the value ("token %20<value>",
        // "token %20%20<value>", "token %0B<value>", "token %2520<value>"):
        // consume the whole run so a run-only token reports an empty
        // remainder (value is the next token).
        if (EncodedWhitespaceLengthAt(token, start) > 0)
        {
            int end = start;
            int length;
            while ((length = EncodedWhitespaceLengthAt(token, end)) > 0)
                end += length;
            remainder = token[end..];
            return true;
        }

        return false;
    }

    private static string TrimWrappers(string text)
        => text.Trim('"', '\'', '(', ')', '<', '>', '[', ']', '{', '}');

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
        int separator = colon < 0 ? encodedColon
            : encodedColon < 0 ? colon
            : Math.Min(colon, encodedColon);
        return separator >= 0 && separator < at ? token[(at + 1)..] : token;
    }
}
