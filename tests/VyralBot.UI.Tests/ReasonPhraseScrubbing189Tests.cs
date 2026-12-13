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
/// </summary>
internal static class ReasonPhraseEchoAudit
{
    private static readonly Regex ScrubCallPattern = new(
        @"(?<![A-Za-z0-9_.])(?:[A-Za-z_][A-Za-z0-9_]*\.)*(?:ScrubReasonPhrase|Scrub)\s*\(",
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
        int idx = 0;
        while (true)
        {
            idx = cleaned.IndexOf(".ReasonPhrase", idx, StringComparison.Ordinal);
            if (idx < 0)
                break;

            bool wrapped = spans.Any(s => idx > s.Open && idx < s.Close);
            if (!wrapped)
            {
                int line = cleaned[..idx].Count(c => c == '\n') + 1;
                string lineText = line - 1 < originalLines.Length ? originalLines[line - 1].Trim() : string.Empty;
                violations.Add(new Violation(line, lineText));
            }

            idx += ".ReasonPhrase".Length;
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
    // blanked); raw-string holes are not preserved — a documented
    // limitation, raw strings are not an echo shape used in src/.
    private static bool TryStripString(char[] buf, string text, int start, out int after)
    {
        after = start;
        int j = start;
        bool verbatim = false;
        bool interpolated = false;
        while (j < text.Length && text[j] is '$' or '@')
        {
            if (text[j] == '@') verbatim = true; else interpolated = true;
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
                int run = 0;
                while (k + run < text.Length && text[k + run] == '"')
                    run++;
                if (run >= quotes)
                {
                    Blank(buf, k, run);
                    after = k + run;
                    return true;
                }

                Blank(buf, k, Math.Max(run, 1));
                k += Math.Max(run, 1);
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
