using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #225 regression tests for the strengthened ReasonPhrase audit
/// (<see cref="ReasonPhraseEchoAudit"/>, used by
/// <c>ReasonPhraseScrubbing189Tests.EveryReasonPhraseEchoInSrc_IsScrubbed</c>).
/// Snippets are fed to the audit logic in memory — src/ is never dirtied.
/// The old same-line substring check passed a raw echo whenever the same
/// line merely contained "Scrub" (comment, string, or a scrub of some
/// other value) and falsely flagged a correctly wrapped multi-line scrub;
/// every case below pins the argument-containment behaviour instead.
/// </summary>
public class ReasonPhraseScrubbing225Tests
{
    // ---- raw echoes that must be flagged ----

    [Fact]
    public void Flags_MultiLineRawEcho()
    {
        var snippet = "_logger.LogWarning(\n    \"failed {Reason}\",\n    response.ReasonPhrase);";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_ScrubOfOtherValuePlusRawEcho()
    {
        var snippet = "var msg = ReasonPhraseScrubber.Scrub(other) + response.ReasonPhrase;";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_RawEchoWithScrubMentionedInTrailingComment()
    {
        var snippet = "_logger.LogWarning(\"failed {Reason}\", response.ReasonPhrase); // Scrub( applies elsewhere";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_RawEchoWhenScrubCallAppearsOnlyInStringLiteral()
    {
        var snippet = "var s = \"Scrub(response.ReasonPhrase)\";\n_logger.LogWarning(\"{Reason}\", response.ReasonPhrase);";
        // The string occurrence is stripped (not an echo); the real raw
        // echo on line 2 is the single violation.
        var violation = Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
        Assert.Equal(2, violation.Line);
    }

    [Fact]
    public void Flags_RawEchoInsideInterpolationHole()
    {
        var snippet = "var msg = $\"failed: {response.ReasonPhrase}\";";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_ScrubUrlTokensCall_DoesNotCountAsScrub()
    {
        // ScrubUrlTokens only redacts URL user-info/query/fragment; it is
        // not the full reason-phrase scrub, so wrapping in it must not pass.
        var snippet = "var reason = ReasonPhraseScrubber.ScrubUrlTokens(response.ReasonPhrase);";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_SecondUnguardedOccurrenceAlongsideGuardedOne()
    {
        var snippet = "var msg = ReasonPhraseScrubber.Scrub(response.ReasonPhrase) + response.ReasonPhrase;";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_IndirectEcho_ViaLocalAssignedFromReasonPhrase()
    {
        // By design (#225): the scrub must wrap the .ReasonPhrase
        // expression itself, not a local copied from it earlier.
        var snippet = "var phrase = response.ReasonPhrase;\n_logger.LogWarning(\"{Reason}\", ReasonPhraseScrubber.Scrub(phrase));";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    // ---- wrapped echoes that must be accepted ----

    [Fact]
    public void Accepts_MultiLineWrappedScrub()
    {
        var snippet = "_logger.LogWarning(\n    \"failed {Reason}\",\n    ReasonPhraseScrubber.Scrub(\n        response.ReasonPhrase));";
        Assert.Empty(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Accepts_SingleLineWrappedScrub()
    {
        var snippet = "_logger.LogWarning(\"failed {Reason}\", ReasonPhraseScrubber.Scrub(response.ReasonPhrase));";
        Assert.Empty(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Accepts_HttpNodeScrubReasonPhraseDelegate()
    {
        // Known-benign shape: HttpNode.ScrubReasonPhrase forwards to
        // ReasonPhraseScrubber.Scrub (HttpNode.cs ScrubReasonPhrase).
        var snippet = "var reason = ScrubReasonPhrase(response.ReasonPhrase);";
        Assert.Empty(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Accepts_WrappedEchoInsideInterpolationHole()
    {
        var snippet = "var msg = $\"failed: {ReasonPhraseScrubber.Scrub(response.ReasonPhrase)}\";";
        Assert.Empty(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Accepts_MentionsInCommentsAndStringsOnly()
    {
        var snippet = "// never log .ReasonPhrase raw; always wrap it in Scrub(...)\nvar s = \".ReasonPhrase\";";
        Assert.Empty(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Accepts_ScrubberDefinitionShape()
    {
        // Scrubber internals work on a `reasonPhrase` parameter, not the
        // ".ReasonPhrase" property, so a definition site is not an echo.
        var snippet = "public static string Scrub(string? reasonPhrase, int maxLength = 128)\n    => reasonPhrase ?? string.Empty;";
        Assert.Empty(ReasonPhraseEchoAudit.FindViolations(snippet));
    }
}
