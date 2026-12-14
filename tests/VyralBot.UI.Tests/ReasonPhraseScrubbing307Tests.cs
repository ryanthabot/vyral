using System;
using VyralBot.Core.Services.Security;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #307: quadruple-encoded separators ("%252525XX", one level
/// beyond the triple-encoded bound pinned in
/// <see cref="ReasonPhraseScrubbing250Tests"/>) glued to a sensitive key
/// or auth scheme. Started as the reproduction probe (the secret value
/// after the separator leaked verbatim before the fix — the bound was
/// documented only in a code comment with no test pin for the
/// sensitive-key shape). The fix extends the bounded decode one level
/// (escape lengths 3/5/7/9), so quadruple-encoded sensitive-key forms
/// are redacted like their triple-encoded counterparts at every
/// recognition site (segment splitting, standalone separator runs,
/// leading-separator stripping, bare-auth-scheme wrapping).
///
/// Accepted-risk pin for the new cap: quintuple-encoded-and-beyond
/// forms ("%25252525XX") stay untouched by construction — the decode
/// is bounded with no decode loop, so extending recognition to cover
/// every possible encoding depth is deliberately not attempted. The
/// sensitive-key quintuple cases below assert that pass-through
/// explicitly: if a future refactor extends the bound, these tests
/// fail and force a conscious decision (and doc update); if it shrinks
/// the bound below quadruple, the redaction cases above fail the same
/// way. The bound is therefore pinned from both sides in tests, not
/// only in a code comment.
/// </summary>
public class ReasonPhraseScrubbing307Tests
{
    [Theory]
    // Quadruple-encoded '=' / ':' glued inside one token.
    [InlineData("Oops token%2525253DSECRET_REASON_307")]
    [InlineData("Oops token%2525253ASECRET_REASON_307")]
    [InlineData("Oops password%2525253DSECRET_REASON_307")]
    [InlineData("Oops token%2525253dSECRET_REASON_307")]
    // Quadruple-encoded whitespace glued inside one token.
    [InlineData("Oops token%25252520SECRET_REASON_307")]
    [InlineData("Oops token%25252509SECRET_REASON_307")]
    [InlineData("Oops Bearer%25252520SECRET_REASON_307")]
    [InlineData("Oops Basic%25252520SECRET_REASON_307")]
    // Quadruple-encoded separator standalone / leading a spaced value.
    [InlineData("Oops token %2525253D SECRET_REASON_307")]
    [InlineData("Oops token %2525253DSECRET_REASON_307")]
    [InlineData("Oops token%2525253D SECRET_REASON_307")]
    [InlineData("Oops token %25252520 SECRET_REASON_307")]
    [InlineData("Oops Bearer %25252520 SECRET_REASON_307")]
    // Quadruple-encoded segment punctuation (';' / ',') and the
    // %0B/%0C whitespace forms, glued inside one token.
    [InlineData("Oops token%2525253BSECRET_REASON_307")]
    [InlineData("Oops token%2525252CSECRET_REASON_307")]
    [InlineData("Oops token%2525250BSECRET_REASON_307")]
    [InlineData("Oops token%2525250CSECRET_REASON_307")]
    // Repeated / mixed quadruple standalone runs are one separator run
    // (#250 handling kept at the new level), incl. the auth-scheme skip.
    [InlineData("Oops token %2525253D%2525253D SECRET_REASON_307")]
    [InlineData("Oops token %25253D%2525253D SECRET_REASON_307")]
    [InlineData("Oops Bearer %2525253D SECRET_REASON_307")]
    // Quadruple-encoded forms in the #205 empty-assignment skip
    // continuation (bare auth scheme wrapped in encoded separators).
    [InlineData("Oops Authorization: %25252520Bearer SECRET_REASON_307")]
    [InlineData("Oops Authorization: %2525253DBearer SECRET_REASON_307")]
    [InlineData("Oops Authorization:Bearer%25252520 SECRET_REASON_307")]
    [InlineData("Oops Authorization:Bearer%2525253D SECRET_REASON_307")]
    [InlineData("Oops token: Bearer %2525253D SECRET_REASON_307")]
    public void Scrub_QuadrupleEncodedSensitiveKeySeparator_RedactsSecret(string reason)
    {
        var scrubbed = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_307", scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Oops token%2525253DSECRET_REASON_307 trailing")]
    [InlineData("Oops token %2525253D SECRET_REASON_307 trailing")]
    [InlineData("Oops Bearer %25252520 SECRET_REASON_307 trailing")]
    public void Scrub_QuadrupleEncodedSeparator_RedactsOnlyTheValue(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_307", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }

    [Theory]
    // ACCEPTED RISK (issue #307): quintuple-encoded forms are beyond
    // the bounded decode (escape lengths 3/5/7/9, no decode loop) and
    // pass through untouched even next to a sensitive key. Pinned
    // explicitly so extending or shrinking the bound signals here;
    // see the class remarks for the rationale. Do not "fix" these by
    // quietly extending the bound — that decision needs its own
    // issue, doc update and this pin revisited in the same change.
    [InlineData("Oops token%252525253DSECRET_REASON_307")]
    [InlineData("Oops token%2525252520SECRET_REASON_307")]
    [InlineData("Oops Bearer%2525252520SECRET_REASON_307")]
    // Quintuple-encoded between non-sensitive words: benign, unchanged.
    [InlineData("Bad%2525252520Request")]
    [InlineData("Bad%252525253DRequest")]
    // Quadruple-encoded between non-sensitive words stays benign
    // (already pinned in #250; repeated here for the new bound).
    [InlineData("Bad%25252520Request")]
    [InlineData("Bad%2525253DRequest")]
    public void Scrub_BeyondCapQuintupleEncodedForms_AreUnchangedAcceptedRisk(string reason)
        => Assert.Equal(reason, ReasonPhraseScrubber.Scrub(reason));
}
