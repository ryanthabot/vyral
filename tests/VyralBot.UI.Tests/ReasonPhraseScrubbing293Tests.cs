using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #293 regression pins for the two bypass shapes left by the
/// #225 argument-containment audit
/// (<see cref="ReasonPhraseEchoAudit"/>, used by
/// <c>ReasonPhraseScrubbing189Tests.EveryReasonPhraseEchoInSrc_IsScrubbed</c>):
/// (1) raw-string interpolation holes — the audit blanked the whole
/// raw literal, holes included, so <c>$"""…{response.ReasonPhrase}…"""</c>
/// was invisible; (2) whitespace-split member access —
/// <c>response . ReasonPhrase</c> did not match the literal
/// <c>.ReasonPhrase</c> search. Snippets are fed to the audit logic in
/// memory — src/ is never dirtied.
/// </summary>
public class ReasonPhraseScrubbing293Tests
{
    // ---- (1) raw-string interpolation holes: raw echoes must be flagged ----

    [Fact]
    public void Flags_RawEchoInsideRawStringInterpolationHole()
    {
        var snippet = "var msg = $\"\"\"failed: {response.ReasonPhrase}\"\"\";";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_RawEchoInsideDoubleDollarRawStringHole()
    {
        // With $$, a hole is {{ … }}; single braces are literal text.
        var snippet = "var msg = $$\"\"\"failed: {{response.ReasonPhrase}}\"\"\";";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_RawEchoInsideTripleDollarRawStringHole()
    {
        var snippet = "var msg = $$$\"\"\"failed: {{{response.ReasonPhrase}}}\"\"\";";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_RawEchoInsideRawStringHoleWithNestedBraces()
    {
        var snippet = "var msg = $\"\"\"failed: {Format(new[] { response.ReasonPhrase })}\"\"\";";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_RawEchoInsideRawStringHoleAlongsideScrubbedEcho()
    {
        var snippet = "var msg = $\"\"\"{ReasonPhraseScrubber.Scrub(response.ReasonPhrase)} then {response.ReasonPhrase}\"\"\";";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    // ---- (1) raw strings: literal mentions / scrubbed holes must be accepted ----

    [Fact]
    public void Accepts_MentionInNonInterpolatedRawStringOnly()
    {
        var snippet = "var s = \"\"\"never log response.ReasonPhrase raw\"\"\";";
        Assert.Empty(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Accepts_MentionInSingleBraceLiteralOfDoubleDollarRawString()
    {
        // With $$, { … } is literal text, not a hole — no echo occurs.
        var snippet = "var s = $$\"\"\"literal {response.ReasonPhrase} braces\"\"\";";
        Assert.Empty(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Accepts_MentionInBraceRunShorterThanDollarCount()
    {
        // With $$$, a run of two braces is shorter than the $ count, so
        // it is literal text, not a hole (C# raw-string rule; verified
        // against the compiler — $$"""{{x}}""" style doubled braces in a
        // $-string are CS9006-illegal, not an escape, unlike regular
        // interpolated strings).
        var snippet = "var s = $$$\"\"\"literal {{response.ReasonPhrase}} braces\"\"\";";
        Assert.Empty(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_RawEchoInHoleAfterLiteralBracePrefixInOpeningRun()
    {
        // Legal run longer than the $ count but shorter than twice it:
        // $$ with {{{ … }}} is a literal '{', then a {{ … }} hole, then
        // a literal '}' (compiler-verified shape).
        var snippet = "var msg = $$\"\"\"{{{response.ReasonPhrase}}}\"\"\";";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Accepts_WrappedEchoInsideRawStringInterpolationHole()
    {
        var snippet = "var msg = $\"\"\"failed: {ReasonPhraseScrubber.Scrub(response.ReasonPhrase)}\"\"\";";
        Assert.Empty(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Accepts_WrappedEchoInsideDoubleDollarRawStringHole()
    {
        var snippet = "var msg = $$\"\"\"failed: {{ReasonPhraseScrubber.Scrub(response.ReasonPhrase)}}\"\"\";";
        Assert.Empty(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Accepts_ScrubMentionInRawStringLiteralTextOnly()
    {
        var snippet = "var s = $\"\"\"call Scrub(response.ReasonPhrase) to clean it\"\"\";\n_logger.LogWarning(\"{Reason}\", response.ReasonPhrase);";
        var violation = Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
        Assert.Equal(2, violation.Line);
    }

    // ---- (2) whitespace-split member access: raw echoes must be flagged ----

    [Fact]
    public void Flags_RawEchoWithSpaceAfterDot()
    {
        var snippet = "_logger.LogWarning(\"failed {Reason}\", response. ReasonPhrase);";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_RawEchoWithSpaceBeforeDot()
    {
        var snippet = "_logger.LogWarning(\"failed {Reason}\", response .ReasonPhrase);";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_RawEchoWithSpacesAroundDot()
    {
        var snippet = "var msg = response . ReasonPhrase;";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_RawEchoWithTabAroundDot()
    {
        var snippet = "var msg = response\t.\tReasonPhrase;";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_RawEchoWithNewlineAroundDot()
    {
        var snippet = "var msg = response\n    .\n    ReasonPhrase;";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_RawEchoWhitespaceSplitInsideInterpolationHole()
    {
        var snippet = "var msg = $\"failed: {response . ReasonPhrase}\";";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_RawEchoWhitespaceSplitInsideRawStringHole()
    {
        var snippet = "var msg = $\"\"\"failed: {response . ReasonPhrase}\"\"\";";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_SecondWhitespaceSplitUnguardedOccurrenceAlongsideGuardedOne()
    {
        var snippet = "var msg = ReasonPhraseScrubber.Scrub(response.ReasonPhrase) + response . ReasonPhrase;";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    // ---- (2) whitespace-split member access: wrapped echoes must be accepted ----

    [Fact]
    public void Accepts_WrappedWhitespaceSplitEcho()
    {
        var snippet = "_logger.LogWarning(\"failed {Reason}\", ReasonPhraseScrubber.Scrub(response . ReasonPhrase));";
        Assert.Empty(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Accepts_WrappedEchoWithNewlineSplitMemberAccess()
    {
        var snippet = "var reason = ReasonPhraseScrubber.Scrub(response\n    .\n    ReasonPhrase);";
        Assert.Empty(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Accepts_MentionsWhitespaceSplitInCommentsAndStringsOnly()
    {
        var snippet = "// never log response . ReasonPhrase raw\nvar s = \"response . ReasonPhrase\";";
        Assert.Empty(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Accepts_WrappedWhitespaceSplitEchoInsideRawStringHole()
    {
        var snippet = "var msg = $\"\"\"failed: {ReasonPhraseScrubber.Scrub(response . ReasonPhrase)}\"\"\";";
        Assert.Empty(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    // ---- adjacent shapes: same rules, composed / nested ----

    [Fact]
    public void Flags_RawEchoInsideFourQuoteRawStringHole()
    {
        var snippet = "var msg = $\"\"\"\"failed: {response.ReasonPhrase} \"\"\" inside\"\"\"\";";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_RawEchoInsideMultiLineRawStringHole()
    {
        var snippet = "var msg = $\"\"\"\n    failed: {response.ReasonPhrase}\n    \"\"\";";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Accepts_MentionInNonInterpolatedRawStringWithBraces()
    {
        var snippet = "var s = \"\"\"$ {response.ReasonPhrase}\"\"\";";
        Assert.Empty(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_RawEchoInsideDoubleDollarHoleWithNestedBraces()
    {
        var snippet = "var msg = $$\"\"\"{{Format(new[] { response.ReasonPhrase })}}\"\"\";";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_RawEchoInsideRegularStringNestedInRawHole()
    {
        var snippet = "var msg = $\"\"\"{$\"{response.ReasonPhrase}\"} \"\"\";";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_RawStringEchoNestedInsideRegularInterpolationHole()
    {
        var snippet = "var msg = $\"{$\"\"\"{response.ReasonPhrase}\"\"\"}\";";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_RawEchoWithCommentBetweenDotAndMemberName()
    {
        // Comments are blanked to spaces by the stripping pass, so a
        // comment-split member access normalises like whitespace.
        var snippet = "var msg = response./*reason*/ReasonPhrase;";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Accepts_WrappedEchoWithWhitespaceSplitScrubQualification()
    {
        var snippet = "var msg = ReasonPhraseScrubber . Scrub(response . ReasonPhrase);";
        Assert.Empty(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_RawEchoAfterBraceInCharLiteralInsideRawHole()
    {
        // A '}' char literal (or in a comment) inside the hole must not
        // close the hole early and hide the echo after it as literal text.
        var snippet = "var msg = $\"\"\"{Format('}', /* } */ response.ReasonPhrase)}\"\"\";";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }

    [Fact]
    public void Flags_RawEchoAfterBraceInNestedStringInsideRawHole()
    {
        var snippet = "var msg = $\"\"\"{Format(\"}\", response.ReasonPhrase)}\"\"\";";
        Assert.Single(ReasonPhraseEchoAudit.FindViolations(snippet));
    }
}
