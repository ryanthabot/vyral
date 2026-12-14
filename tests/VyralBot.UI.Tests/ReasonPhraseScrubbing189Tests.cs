using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using VyralBot.Core.Services.Security;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #189 (follow-up to #178): every echo of a server-supplied
/// <c>HttpResponseMessage.ReasonPhrase</c> in src/ must go through the
/// shared scrubbing helper first. <c>DiscordService.ValidateTokenAsync</c>
/// logged the raw phrase; the audit below pins the whole tree so a new
/// raw echo cannot creep back in. (Source-audit style, matching the
/// existing Discord source tests: <c>ValidateTokenAsync</c> talks to the
/// real discord.com endpoint, so there is no handler seam to drive it
/// with a fake phrase.)
///
/// Issue #225 strengthens the audit from a same-line substring check to
/// argument containment: every <c>.ReasonPhrase</c> occurrence in code
/// (comments and string literals stripped, interpolation holes kept)
/// must lie inside the argument parentheses of a <c>Scrub(</c> /
/// <c>ScrubReasonPhrase(</c> call. That catches raw echoes hidden by
/// formatting — a multi-line log call, a trailing comment mentioning
/// "Scrub", or <c>Scrub(other) + response.ReasonPhrase</c> — while
/// accepting a correctly wrapped multi-line scrub. See
/// <see cref="ReasonPhraseEchoAudit"/> and
/// <c>ReasonPhraseScrubbing225Tests</c>.
/// </summary>
public class ReasonPhraseScrubbing189Tests
{
    // Direct helper coverage: this is the exact call DiscordService's
    // rejection log makes (ValidateTokenAsync itself has no handler seam).
    [Theory]
    [InlineData("Not Found")]
    [InlineData("Internal Server Error")]
    [InlineData("Bad Request: missing field")]
    [InlineData("Token Expired")]
    [InlineData("Key Not Found")]
    [InlineData("I'm a teapot")]
    public void Scrub_BenignPhrases_AreUnchanged(string reason)
        => Assert.Equal(reason, ReasonPhraseScrubber.Scrub(reason));

    [Theory]
    [InlineData("Oops token:SECRET_REASON_189")]
    [InlineData("Oops token;SECRET_REASON_189")]
    [InlineData("Oops token%3ASECRET_REASON_189")]
    [InlineData("Oops Bearer:SECRET_REASON_189")]
    [InlineData("Oops \"token\":\"SECRET_REASON_189\"")]
    public void Scrub_ExoticCredentialSeparators_AreRedacted(string reason)
        => Assert.DoesNotContain("SECRET_REASON_189", ReasonPhraseScrubber.Scrub(reason), StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void Scrub_NullOrEmpty_ReturnsEmpty_AndCapsLength()
    {
        Assert.Equal(string.Empty, ReasonPhraseScrubber.Scrub(null));
        Assert.Equal(string.Empty, ReasonPhraseScrubber.Scrub("   "));
        Assert.Equal(ReasonPhraseScrubber.DefaultMaxLength,
            ReasonPhraseScrubber.Scrub(new string('a', 500)).Length);
    }

    [Fact]
    public void EveryReasonPhraseEchoInSrc_IsScrubbed()
    {
        var root = FindRepoRoot();
        Assert.True(root is not null, "could not locate repo root (VyralBot/src) from " + AppContext.BaseDirectory);

        var srcDir = Path.Combine(root!, "VyralBot", "src");
        var violations = new List<string>();

        foreach (var file in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories))
        {
            var normalized = file.Replace('\\', '/');
            if (normalized.Contains("/bin/") || normalized.Contains("/obj/"))
                continue;

            // Scrubber internals: the definition site works on a
            // `reasonPhrase` parameter, not the ".ReasonPhrase" property,
            // so there is no echo to wrap; exclude it explicitly so it
            // stays excluded if internals ever mention the property.
            if (normalized.EndsWith("/ReasonPhraseScrubber.cs", StringComparison.OrdinalIgnoreCase))
                continue;

            // #225: whole-file argument-containment audit (see
            // ReasonPhraseEchoAudit). Formatting alone — extra lines, a
            // comment or string mentioning "Scrub", a scrub of some other
            // value on the same line — can no longer smuggle a raw echo
            // past the pin, and a multi-line Scrub(...) wrap is accepted.
            var text = File.ReadAllText(file);
            foreach (var violation in ReasonPhraseEchoAudit.FindViolations(text))
                violations.Add($"{Path.GetRelativePath(root!, file)}:{violation.Line}: {violation.LineText}");
        }

        Assert.True(violations.Count == 0,
            "raw ReasonPhrase echo(es) not routed through scrubbing:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void DiscordService_LogsScrubbedReasonPhrase_NotRaw()
    {
        var root = FindRepoRoot();
        Assert.True(root is not null, "could not locate repo root (VyralBot/src) from " + AppContext.BaseDirectory);

        var path = Path.Combine(root!, "VyralBot", "src", "VyralBot.Integrations", "Discord", "DiscordService.cs");
        var text = File.ReadAllText(path);

        Assert.Contains("ReasonPhrase", text);
        Assert.DoesNotContain(", response.ReasonPhrase)", text);
        // #225: consistent with the stronger whole-tree audit — the
        // .ReasonPhrase occurrence must lie inside a Scrub(...) call's
        // argument parentheses, not merely share a line with "Scrub".
        var violations = ReasonPhraseEchoAudit.FindViolations(text);
        Assert.True(violations.Count == 0,
            "DiscordService .ReasonPhrase echo is not wrapped by a Scrub(...) call:\n" +
            string.Join("\n", violations.Select(v => $"line {v.Line}: {v.LineText}")));
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, "VyralBot/src/VyralBot.Integrations/Discord/DiscordService.cs");
                if (File.Exists(candidate))
                    return dir.FullName;

                dir = dir.Parent;
            }
        }

        return null;
    }
}

/// <summary>
/// Issue #225 source audit: finds every <c>.ReasonPhrase</c> occurrence in
/// code that is NOT inside the argument parentheses of a scrub call.
///
/// Method: comments and string/char literals are stripped first (newlines
/// preserved, so line numbers stay accurate; interpolation holes
/// <c>{ … }</c> are kept as code, so <c>$"{response.ReasonPhrase}"</c> is
/// still seen while a plain string mentioning the property is not). Every
/// <c>Scrub(</c> / <c>ScrubReasonPhrase(</c> call in the stripped text —
/// optionally qualified, e.g. <c>ReasonPhraseScrubber.Scrub(</c> — contributes
/// its balanced argument span, computed over the whole file text, so a
/// multi-line wrap counts exactly like a single-line one (the logical-
/// statement join the issue asks for, made stricter for concatenations:
/// each occurrence is checked individually, so
/// <c>Scrub(other) + response.ReasonPhrase</c> still flags the raw second
/// operand). <c>ScrubReasonPhrase</c> is the known-benign delegate shape
/// (<c>HttpNode</c> forwards it to <c>ReasonPhraseScrubber.Scrub</c>);
/// look-alikes such as <c>ScrubUrlTokens(</c> do not count. Indirect
/// shapes (assign <c>response.ReasonPhrase</c> to a local, scrub the
/// local later) are flagged on purpose: the audit requires the scrub call
/// to wrap the <c>.ReasonPhrase</c> expression itself.
///
/// Issue #293 hardens two bypasses of that audit: member access split by
/// whitespace around the dot (<c>response . ReasonPhrase</c>, also across
/// lines or a stripped comment) is normalised for detection — the dot may
/// be followed by any whitespace run before <c>ReasonPhrase</c>, and a
/// scrub qualification may likewise be split around its dots — while the
/// argument-containment check itself is unchanged; and raw-string
/// interpolation holes are kept as code exactly like regular-string
/// holes (see <c>TryStripString</c>), so an echo inside
/// <c>$"""…{response.ReasonPhrase}…"""</c> is seen while literal raw text
/// mentioning the property is not.
/// </summary>
internal static class ReasonPhraseEchoAudit
{
    private static readonly Regex ScrubCallPattern = new(
        @"(?<![A-Za-z0-9_.])(?:[A-Za-z_][A-Za-z0-9_]*\s*\.\s*)*(?:ScrubReasonPhrase|Scrub)\s*\(",
        RegexOptions.Compiled);

    // #293: whitespace (including newlines, and comments already blanked
    // to spaces by the stripping pass) may split the dot from the member
    // name — `response . ReasonPhrase`, `response.\nReasonPhrase`. The
    // match index is the dot, which is what argument containment tests.
    private static readonly Regex ReasonPhraseAccessPattern = new(
        @"\.\s*ReasonPhrase",
        RegexOptions.Compiled);

    internal sealed record Violation(int Line, string LineText);

    public static List<Violation> FindViolations(string sourceText)
    {
        var cleaned = StripCommentsAndStrings(sourceText);

        var spans = new List<(int Open, int Close)>();
        foreach (Match match in ScrubCallPattern.Matches(cleaned))
        {
            int open = match.Index + match.Length - 1; // the '(' the pattern ends on
            spans.Add((open, FindMatchingParen(cleaned, open)));
        }

        var originalLines = sourceText.Split('\n');
        var violations = new List<Violation>();
        foreach (Match match in ReasonPhraseAccessPattern.Matches(cleaned))
        {
            int idx = match.Index;

            bool wrapped = spans.Any(s => idx > s.Open && idx < s.Close);
            if (!wrapped)
            {
                int line = cleaned[..idx].Count(c => c == '\n') + 1;
                string lineText = line - 1 < originalLines.Length ? originalLines[line - 1].Trim() : string.Empty;
                violations.Add(new Violation(line, lineText));
            }
        }

        return violations;
    }

    private static int FindMatchingParen(string text, int open)
    {
        int depth = 0;
        for (int i = open; i < text.Length; i++)
        {
            if (text[i] == '(')
                depth++;
            else if (text[i] == ')' && --depth == 0)
                return i;
        }

        return text.Length; // unterminated: span runs to end of text
    }

    // ---- comment / literal stripping (position-preserving) ----

    private static string StripCommentsAndStrings(string text)
    {
        var buf = text.ToCharArray();
        int i = 0;
        while (i < text.Length)
        {
            if (IsLineCommentAt(text, i)) { i = BlankLineComment(buf, text, i); continue; }
            if (IsBlockCommentAt(text, i)) { i = BlankBlockComment(buf, text, i); continue; }
            if (TryStripString(buf, text, i, out int afterString)) { i = afterString; continue; }
            if (text[i] == '\'' && TryStripCharLiteral(buf, text, i, out int afterChar)) { i = afterChar; continue; }
            i++;
        }

        return new string(buf);
    }

    private static bool IsLineCommentAt(string text, int i)
        => i + 1 < text.Length && text[i] == '/' && text[i + 1] == '/';

    private static bool IsBlockCommentAt(string text, int i)
        => i + 1 < text.Length && text[i] == '/' && text[i + 1] == '*';

    private static int BlankLineComment(char[] buf, string text, int start)
    {
        int i = start;
        while (i < text.Length && text[i] != '\n') { Blank(buf, i, 1); i++; }
        return i;
    }

    private static int BlankBlockComment(char[] buf, string text, int start)
    {
        int i = start + 2;
        Blank(buf, start, 2);
        while (i < text.Length)
        {
            if (text[i] == '*' && i + 1 < text.Length && text[i + 1] == '/')
            {
                Blank(buf, i, 2);
                return i + 2;
            }

            Blank(buf, i, 1);
            i++;
        }

        return i;
    }

    // Strips a string literal starting at `start`: regular, verbatim
    // (@""), interpolated ($"" / $@"" / @$"") and raw ("""…""") forms.
    // Interpolation holes are kept as code (the braces themselves are
    // blanked), including raw-string holes (#293): with n '$' prefixes a
    // hole opens/closes on n braces — a brace run shorter than n is
    // literal text, the last n braces of a longer opening run open the
    // hole (any preceding braces in the run are literal), and the first
    // n closing braces at hole depth close it (any excess in the run is
    // literal text after the hole). This matches the compiler's legal
    // shapes (n <= run < 2n; longer runs are CS9006/CS9007-illegal and
    // cannot occur in compilable source).
    private static bool TryStripString(char[] buf, string text, int start, out int after)
    {
        after = start;
        int j = start;
        bool verbatim = false;
        bool interpolated = false;
        int dollarCount = 0;
        while (j < text.Length && text[j] is '$' or '@')
        {
            if (text[j] == '@') verbatim = true;
            else { interpolated = true; dollarCount++; }
            j++;
        }

        int quotes = 0;
        while (j + quotes < text.Length && text[j + quotes] == '"')
            quotes++;
        if (quotes == 0)
            return false;

        if (quotes >= 3)
        {
            Blank(buf, start, j + quotes - start);
            int k = j + quotes;
            while (k < text.Length)
            {
                if (text[k] == '"')
                {
                    int run = CountRun(text, k, '"');
                    if (run >= quotes)
                    {
                        // Maximal-run rule (#423, kept in sync with
                        // FixedDelay300GuardTests): close on exactly
                        // `quotes` quotes; excess quotes in an over-long
                        // run are the next literal's opening, not this
                        // string's closing — blanking the whole run
                        // would misparse the next literal to EOF.
                        Blank(buf, k, quotes);
                        after = k + quotes;
                        return true;
                    }

                    Blank(buf, k, run);
                    k += run;
                    continue;
                }

                if (dollarCount > 0 && text[k] == '{')
                {
                    int run = CountRun(text, k, '{');
                    if (run < dollarCount)
                    {
                        // Shorter than the $ count: literal braces.
                        Blank(buf, k, run);
                        k += run;
                        continue;
                    }

                    // Last dollarCount braces of the run open the hole;
                    // preceding braces in the run are literal text.
                    // Blank the whole run (literal + delimiter); the
                    // hole content that follows stays as code.
                    Blank(buf, k, run);
                    k = StripRawInterpolationHole(buf, text, k + run, dollarCount);
                    continue;
                }

                Blank(buf, k, 1);
                k++;
            }

            after = k;
            return true;
        }

        if (quotes == 2) // empty string ""
        {
            Blank(buf, start, j + 2 - start);
            after = j + 2;
            return true;
        }

        Blank(buf, start, j + 1 - start);
        int i = j + 1;
        while (i < text.Length)
        {
            char c = text[i];
            if (verbatim && c == '"' && i + 1 < text.Length && text[i + 1] == '"')
            {
                Blank(buf, i, 2);
                i += 2;
                continue;
            }

            if (!verbatim && c == '\\')
            {
                Blank(buf, i, Math.Min(2, text.Length - i));
                i += 2;
                continue;
            }

            if (c == '"')
            {
                Blank(buf, i, 1);
                after = i + 1;
                return true;
            }

            if (interpolated && c == '{')
            {
                if (i + 1 < text.Length && text[i + 1] == '{')
                {
                    Blank(buf, i, 2);
                    i += 2;
                    continue;
                }

                i = StripInterpolationHole(buf, text, i);
                continue;
            }

            Blank(buf, i, 1);
            i++;
        }

        after = i;
        return true;
    }

    // Hole content stays as code; only the braces are blanked. Nested
    // strings/comments/chars inside the hole are stripped recursively so
    // a '}' inside them cannot end the hole early.
    private static int StripInterpolationHole(char[] buf, string text, int openBrace)
    {
        Blank(buf, openBrace, 1);
        int depth = 1;
        int i = openBrace + 1;
        while (i < text.Length && depth > 0)
        {
            if (IsLineCommentAt(text, i)) { i = BlankLineComment(buf, text, i); continue; }
            if (IsBlockCommentAt(text, i)) { i = BlankBlockComment(buf, text, i); continue; }
            if (TryStripString(buf, text, i, out int afterString)) { i = afterString; continue; }
            if (text[i] == '\'' && TryStripCharLiteral(buf, text, i, out int afterChar)) { i = afterChar; continue; }

            if (text[i] == '{')
                depth++;
            else if (text[i] == '}' && --depth == 0)
                Blank(buf, i, 1);

            i++;
        }

        return i;
    }

    // Raw-string hole (#293): content stays as code until dollarCount
    // consecutive '}' at hole depth close it; those delimiter braces are
    // blanked and scanning resumes right after them, so any excess
    // braces in the closing run are literal text handled by the caller.
    // Nested code braces ('{' … '}') adjust depth one at a time, and
    // nested strings/comments/chars are stripped recursively so a '}'
    // inside them cannot affect depth — same contract as
    // StripInterpolationHole, with the multi-brace delimiter.
    private static int StripRawInterpolationHole(char[] buf, string text, int contentStart, int dollarCount)
    {
        int depth = 1;
        int i = contentStart;
        while (i < text.Length)
        {
            if (IsLineCommentAt(text, i)) { i = BlankLineComment(buf, text, i); continue; }
            if (IsBlockCommentAt(text, i)) { i = BlankBlockComment(buf, text, i); continue; }
            if (TryStripString(buf, text, i, out int afterString)) { i = afterString; continue; }
            if (text[i] == '\'' && TryStripCharLiteral(buf, text, i, out int afterChar)) { i = afterChar; continue; }

            if (text[i] == '{')
            {
                depth++;
                i++;
                continue;
            }

            if (text[i] == '}')
            {
                if (depth == 1)
                {
                    int run = CountRun(text, i, '}');
                    if (run >= dollarCount)
                    {
                        Blank(buf, i, dollarCount);
                        return i + dollarCount;
                    }

                    // Shorter than the $ count: not a legal hole close
                    // (CS9005); keep scanning the hole as code.
                    i += run;
                    continue;
                }

                depth--;
                i++;
                continue;
            }

            i++;
        }

        return i;
    }

    private static int CountRun(string text, int start, char c)
    {
        int run = 0;
        while (start + run < text.Length && text[start + run] == c)
            run++;
        return run;
    }

    private static bool TryStripCharLiteral(char[] buf, string text, int start, out int after)
    {
        after = start;
        int i = start + 1;
        if (i < text.Length && text[i] == '\\')
            i += 2;
        else if (i < text.Length && text[i] != '\n')
            i++;

        if (i < text.Length && text[i] == '\'')
        {
            Blank(buf, start, i + 1 - start);
            after = i + 1;
            return true;
        }

        return false;
    }

    private static void Blank(char[] buf, int start, int count)
    {
        for (int i = start; i < start + count && i < buf.Length; i++)
        {
            if (buf[i] is not ('\n' or '\r'))
                buf[i] = ' ';
        }
    }
}
