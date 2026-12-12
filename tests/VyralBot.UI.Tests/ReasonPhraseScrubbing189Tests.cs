using System;
using System.Collections.Generic;
using System.IO;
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

            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Contains(".ReasonPhrase", StringComparison.Ordinal))
                    continue;

                // The phrase must be wrapped by a scrub call on the same
                // logical statement. The known printf-style log sites are
                // single- or two-line, so a same-line "Scrub" is the pin;
                // the helper's own definition uses a parameter name, not
                // the ".ReasonPhrase" property, and is not matched here.
                if (!lines[i].Contains("Scrub", StringComparison.OrdinalIgnoreCase))
                    violations.Add($"{Path.GetRelativePath(root!, file)}:{i + 1}: {lines[i].Trim()}");
            }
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
        Assert.Contains("Scrub", text, StringComparison.OrdinalIgnoreCase);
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
