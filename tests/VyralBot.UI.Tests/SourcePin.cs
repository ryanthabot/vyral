using System;
using System.Collections.Generic;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Shared source-pin extraction for the test project (issue #471, completing
/// the #423 direction).
///
/// Replaces the per-file naive <c>ExtractMethodBody</c> copies and the
/// fixed-length slices (900/6000 chars) that previously weakened the pins:
/// brace counting here is balanced AND string/comment/char-aware, so
/// '{' or '}' inside a string literal, char literal or comment in the
/// target body cannot truncate or overrun the extracted body.
///
/// Lexical forms handled while scanning a body:
/// <c>//</c> and <c>/* */</c> comments; char literals incl. escapes;
/// regular, verbatim (<c>@"..."</c>) and raw (<c>"""..."""</c>) strings,
/// each optionally interpolated (<c>$"..."</c>, <c>$"""..."""</c>, ...).
/// Interpolation holes are scanned as code (their braces do not count
/// toward the enclosing method depth, and strings/comments inside a hole
/// are honoured); escaped/literal braces in interpolated text are not.
/// </summary>
public static class SourcePin
{
    /// <summary>
    /// The brace-balanced body (opening '{' through its matching '}',
    /// inclusive) of the first method whose signature text matches
    /// <paramref name="signature"/> (ordinal).
    /// </summary>
    public static string ExtractMethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"method '{signature}' not found");
        var openBrace = source.IndexOf('{', start);
        Assert.True(openBrace >= 0, $"method '{signature}' has no body opening brace");
        return ExtractBalancedBlock(source, openBrace, $"method '{signature}'");
    }

    /// <summary>
    /// Balanced-brace extraction from the '{' at
    /// <paramref name="openBrace"/> to its matching '}' (inclusive),
    /// skipping braces inside strings/chars/comments.
    /// </summary>
    public static string ExtractBalancedBlock(string source, int openBrace, string what)
    {
        Assert.True(
            openBrace >= 0 && openBrace < source.Length && source[openBrace] == '{',
            $"{what}: opening brace not found at {openBrace}");

        // Frame stack: the bottom frame is the method body itself; hole
        // frames are code inside an interpolation hole; string frames are
        // the string literal enclosing a hole (or a plain string).
        var stack = new List<Frame>
        {
            new Frame { IsString = false, IsHole = false, BraceDepth = 0 },
        };

        var i = openBrace;
        while (i < source.Length)
        {
            var frame = stack[stack.Count - 1];
            var c = source[i];

            if (frame.IsString)
            {
                i = ScanStringStep(source, i, frame, stack);
                continue;
            }

            // --- code frame ---
            if (c == '/' && i + 1 < source.Length && source[i + 1] == '/')
            {
                var end = source.IndexOf('\n', i + 2);
                i = end >= 0 ? end : source.Length;
                continue;
            }

            if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                var end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                Assert.True(end >= 0, $"{what}: unterminated block comment");
                i = end + 2;
                continue;
            }

            if (c == '\'')
            {
                // Char literal: skip to its closing quote, honouring
                // backslash escapes ('\'', '\\', '{', ...). A newline
                // first means this was not a char literal after all.
                var j = i + 1;
                var closed = false;
                while (j < source.Length && source[j] != '\n')
                {
                    if (source[j] == '\\') { j += 2; continue; }
                    if (source[j] == '\'') { closed = true; break; }
                    j++;
                }
                i = closed ? j + 1 : i + 1;
                continue;
            }

            if (c == '$' || c == '@' || c == '"')
            {
                if (TryParseStringOpener(source, i, out var dollars, out var kind, out var quoteCount, out var afterOpener))
                {
                    stack.Add(new Frame
                    {
                        IsString = true,
                        Kind = kind,
                        Dollars = dollars,
                        QuoteCount = quoteCount,
                    });
                    i = afterOpener;
                    continue;
                }
                i++;
                continue;
            }

            if (c == '{')
            {
                frame.BraceDepth++;
                stack[stack.Count - 1] = frame;
                i++;
                continue;
            }

            if (c == '}')
            {
                if (frame.IsHole && frame.BraceDepth == 0)
                {
                    // Closes the interpolation hole: back to the string,
                    // and this brace never counted toward method depth.
                    stack.RemoveAt(stack.Count - 1);
                    i++;
                    continue;
                }

                frame.BraceDepth--;
                stack[stack.Count - 1] = frame;
                if (!frame.IsHole && stack.Count == 1 && frame.BraceDepth == 0)
                    return source.Substring(openBrace, i - openBrace + 1);
                i++;
                continue;
            }

            i++;
        }

        Assert.Fail($"{what} body never closes");
        return string.Empty;
    }

    /// <summary>
    /// Balanced-brace extraction of the <c>catch</c> block enclosing
    /// <paramref name="marker"/>: nearest preceding catch keyword, then
    /// brace-matching from its opening brace.
    /// </summary>
    public static string ExtractCatchBlock(string source, string marker)
    {
        var markerAt = source.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(markerAt >= 0, $"catch marker '{marker}' not found");
        var catchAt = source.LastIndexOf("catch", markerAt, StringComparison.Ordinal);
        Assert.True(catchAt >= 0, $"enclosing catch for '{marker}' not found");
        var openBrace = source.IndexOf('{', catchAt);
        Assert.True(openBrace >= 0 && openBrace < markerAt,
            $"catch block for '{marker}' has no opening brace before the marker");
        return ExtractBalancedBlock(source, openBrace, $"catch block containing '{marker}'");
    }

    /// <summary>
    /// The section of <paramref name="source"/> from
    /// <paramref name="startMarker"/> through the end of the first
    /// following <paramref name="endMarker"/> (inclusive). Bounded by
    /// explicit delimiters, never by a fixed character count.
    /// </summary>
    public static string ExtractSection(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"section start '{startMarker}' not found");
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start,
            $"section end '{endMarker}' not found after '{startMarker}'");
        return source.Substring(start, end + endMarker.Length - start);
    }

    // ------------------------------------------------------------------
    // String scanning
    // ------------------------------------------------------------------

    private enum StringKind { Regular, Verbatim, Raw }

    private struct Frame
    {
        public bool IsString;
        public bool IsHole;
        public int BraceDepth;
        public StringKind Kind;
        public int Dollars;
        public int QuoteCount;
    }

    /// <summary>
    /// Advances one step inside a string frame; pushes a hole frame when
    /// an interpolation hole opens and pops the string frame when it
    /// terminates. Returns the next index to scan.
    /// </summary>
    private static int ScanStringStep(string source, int i, Frame frame, List<Frame> stack)
    {
        var c = source[i];

        if (frame.Kind == StringKind.Raw)
        {
            if (c == '"')
            {
                var run = CountRun(source, i, '"');
                if (run >= frame.QuoteCount)
                {
                    stack.RemoveAt(stack.Count - 1);
                    return i + frame.QuoteCount;
                }
                return i + run;
            }

            if (frame.Dollars > 0 && c == '{')
                return ScanInterpolationBraceRun(source, i, frame.Dollars, stack);

            return i + 1;
        }

        if (frame.Kind == StringKind.Verbatim)
        {
            if (c == '"')
            {
                if (i + 1 < source.Length && source[i + 1] == '"')
                    return i + 2; // "" is an escaped quote in a verbatim string
                stack.RemoveAt(stack.Count - 1);
                return i + 1;
            }

            if (frame.Dollars > 0 && c == '{')
                return ScanInterpolationBraceRun(source, i, frame.Dollars, stack);

            return i + 1;
        }

        // Regular string.
        if (c == '\\')
            return Math.Min(i + 2, source.Length);
        if (c == '"')
        {
            stack.RemoveAt(stack.Count - 1);
            return i + 1;
        }
        if (frame.Dollars > 0 && c == '{')
            return ScanInterpolationBraceRun(source, i, frame.Dollars, stack);
        return i + 1;
    }

    /// <summary>
    /// Handles a run of '{' inside an interpolated string with
    /// <paramref name="dollars"/> '$' signs. Groups of
    /// <paramref name="dollars"/> braces pair up into literal escapes
    /// (2 groups = one escape); a final unpaired group opens a hole.
    /// Runs shorter than the hole delimiter are literal.
    /// </summary>
    private static int ScanInterpolationBraceRun(string source, int i, int dollars, List<Frame> stack)
    {
        var run = CountRun(source, i, '{');
        if (run < dollars)
            return i + run;

        var groups = run / dollars;
        if (groups % 2 == 0)
            return i + run; // escaped literal braces, no hole

        var literalConsume = (run % dollars) + (groups - 1) * dollars;
        stack.Add(new Frame { IsString = false, IsHole = true, BraceDepth = 0 });
        return i + literalConsume + dollars;
    }

    private static int CountRun(string source, int i, char ch)
    {
        var j = i;
        while (j < source.Length && source[j] == ch) j++;
        return j - i;
    }

    /// <summary>
    /// If a string literal starts at <paramref name="i"/> (a quote, or a
    /// '$'/'@' prefix run followed by a quote), reports its interpolation
    /// dollar count, kind and opener length. Raw strings are runs of
    /// 3+ quotes; a 1-2 quote opener is a regular/verbatim string whose
    /// opener is a single quote (a second quote is the empty terminator,
    /// handled by the string frame).
    /// </summary>
    private static bool TryParseStringOpener(
        string source, int i,
        out int dollars, out StringKind kind, out int quoteCount, out int afterOpener)
    {
        dollars = 0;
        kind = StringKind.Regular;
        quoteCount = 1;
        afterOpener = i;

        var hasAt = false;
        var j = i;
        var prefixLen = 0;
        while (j < source.Length && (source[j] == '$' || source[j] == '@'))
        {
            if (source[j] == '$') dollars++;
            else hasAt = true;
            j++;
            if (++prefixLen > 4) return false;
        }

        if (j >= source.Length || source[j] != '"')
            return false;

        var quotes = CountRun(source, j, '"');
        if (quotes >= 3)
        {
            kind = StringKind.Raw;
            quoteCount = quotes;
            afterOpener = j + quotes;
        }
        else
        {
            kind = hasAt ? StringKind.Verbatim : StringKind.Regular;
            quoteCount = 1;
            afterOpener = j + 1;
        }
        return true;
    }
}
