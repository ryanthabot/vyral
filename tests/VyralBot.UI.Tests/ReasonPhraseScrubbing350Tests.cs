using System;
using VyralBot.Core.Services.Security;
using VyralBot.Integrations.Lights;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #350: percent-encoded letters inside sensitive key names and
/// auth schemes evade recognition. Separator recognition already
/// extends to quadruple encoding (#307/#340), but name recognition
/// made only a single %-decode pass (<c>DecodePercentEscapes</c>) in
/// the key-extraction sites (<c>ExtractKey</c>, <c>ExtractPrecedingKey</c>,
/// <c>HasBareSensitiveTail</c>), so double-/triple-/quadruple-encoded
/// key letters leaked their values ("t%256Fken=", "api%255Fkey=").
/// Separately <c>IsAuthScheme</c> compared raw text and never decoded,
/// so even single-encoded scheme letters leaked the following spaced
/// credential ("Bear%65r SECRET"), including the continuation forms
/// "token: Bear%65r value" / "Authorization: Bear%65r value".
/// Decoding is recognition-only (never output construction), so
/// benign text that merely contains encoded text stays untouched.
///
/// Accepted-risk pin for the bound: quintuple-encoded name/scheme
/// letters ("%25252525XX", five decode passes) stay untouched, the
/// same bound the separator logic pins in
/// <see cref="ReasonPhraseScrubbing307Tests"/> — if a future change
/// extends or shrinks the bound these pins fail and force a conscious
/// decision instead of silently changing security behaviour.
/// </summary>
public class ReasonPhraseScrubbing350Tests
{
    [Theory]
    // Double-encoded key letters glued to a value (ExtractPrecedingKey).
    [InlineData("Oops t%256Fken=CREDVAL350")]
    [InlineData("Oops tok%2565n=CREDVAL350")]
    [InlineData("Oops secr%2565t=CREDVAL350")]
    [InlineData("Oops %2574oken=CREDVAL350")]
    [InlineData("Oops api%255Fkey=CREDVAL350")]
    [InlineData("Oops t%256Fken:CREDVAL350")]
    [InlineData("Oops foo:t%256Fken=CREDVAL350")]
    // Triple-encoded key letters.
    [InlineData("Oops t%25256Fken=CREDVAL350")]
    [InlineData("Oops %252574oken=CREDVAL350")]
    [InlineData("Oops api%25255Fkey=CREDVAL350")]
    // Quadruple-encoded key letters (the #307 bound).
    [InlineData("Oops t%2525256Fken=CREDVAL350")]
    [InlineData("Oops %25252574oken=CREDVAL350")]
    [InlineData("Oops api%2525255Fkey=CREDVAL350")]
    [InlineData("Oops secr%25252565t=CREDVAL350")]
    // Encoded key via the segment / bare-key paths (ExtractKey).
    [InlineData("Oops t%256Fken;CREDVAL350")]
    [InlineData("Oops t%256Fken = CREDVAL350")]
    [InlineData("Oops t%2525256Fken = CREDVAL350")]
    // Encoded key / scheme as a bare tail after a separator
    // (HasBareSensitiveTail), value spaced in the next token.
    [InlineData("Oops foo:t%256Fken CREDVAL350")]
    [InlineData("Oops foo:t%2525256Fken CREDVAL350")]
    [InlineData("Oops foo:Bear%2565r CREDVAL350")]
    // Single-encoded scheme letters, spaced value (IsAuthScheme).
    [InlineData("Oops Bear%65r CREDVAL350")]
    [InlineData("Oops %42earer CREDVAL350")]
    [InlineData("Oops B%61sic CREDVAL350")]
    [InlineData("Oops OA%75th CREDVAL350")]
    // Double-/quadruple-encoded scheme letters.
    [InlineData("Oops Bear%2565r CREDVAL350")]
    [InlineData("Oops %25252542earer CREDVAL350")]
    [InlineData("Oops Bear%25252565r CREDVAL350")]
    // Continuation forms: scheme is the spaced value of an empty
    // assignment, so its own spaced value must be dropped too
    // (IsBareAuthSchemeToken feeding IsAuthScheme).
    [InlineData("Oops token: Bear%65r CREDVAL350")]
    [InlineData("Oops Authorization: Bear%65r CREDVAL350")]
    [InlineData("Oops Authorization: %42earer CREDVAL350")]
    [InlineData("Oops token: Bear%25252565r CREDVAL350")]
    public void Scrub_EncodedSensitiveKeyOrScheme_RedactsValue(string reason)
    {
        var scrubbed = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("CREDVAL350", scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    // Spaced forms keep the trailing benign word.
    [InlineData("Oops Bear%65r CREDVAL350 trailing")]
    [InlineData("Oops token: Bear%65r CREDVAL350 trailing")]
    [InlineData("Oops Authorization: Bear%65r CREDVAL350 trailing")]
    [InlineData("Oops t%256Fken=CREDVAL350 trailing")]
    [InlineData("Oops foo:t%256Fken CREDVAL350 trailing")]
    // Glued-value counterexample: the value is inside the scheme
    // token, so only that token is dropped and the following benign
    // word must NOT be over-skipped.
    [InlineData("Oops Bear%65r:CREDVAL350 trailing")]
    [InlineData("Oops Bear%2565r=CREDVAL350 trailing")]
    public void Scrub_EncodedKeyOrScheme_RedactsOnlyTheValue(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("CREDVAL350", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }

    [Theory]
    // ScrubDescription (lights failure text) delegates to Scrub, so the
    // same encoded-name/scheme shapes must not leak there either.
    [InlineData("Oops t%256Fken=CREDVAL350")]
    [InlineData("Oops Bear%65r CREDVAL350")]
    [InlineData("Oops Authorization: Bear%65r CREDVAL350")]
    public void ScrubDescription_EncodedKeyOrScheme_RedactsValue(string reason)
    {
        var scrubbed = LightsFailureSanitizer.ScrubDescription(reason);
        Assert.DoesNotContain("CREDVAL350", scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    // Benign: bare sensitive word with a literal space stays benign.
    [InlineData("Token Expired")]
    // Words merely containing encoded text are not sensitive keys;
    // decoding is recognition-only, so the original text is untouched.
    [InlineData("Bad%256FRequest")]
    [InlineData("Bad%255FRequest here")]
    [InlineData("Oops Bad%2565Request trailing")]
    // Quadruple-encoded separators between non-sensitive words.
    [InlineData("Bad%25252520Request")]
    [InlineData("Bad%2525253DRequest")]
    // ACCEPTED RISK (issue #307/#350 bound): quintuple-encoded
    // name/scheme letters need five decode passes, beyond the
    // quadruple bound, and pass through untouched.
    [InlineData("Oops t%252525256Fken=CREDVAL350")]
    [InlineData("Oops Bear%2525252565r CREDVAL350")]
    [InlineData("Oops %2525252542earer CREDVAL350")]
    public void Scrub_BenignOrBeyondCapEncodedForms_AreUnchanged(string reason)
        => Assert.Equal(reason, ReasonPhraseScrubber.Scrub(reason));
}
