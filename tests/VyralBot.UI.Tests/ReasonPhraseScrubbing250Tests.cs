using System;
using VyralBot.Core.Services.Security;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #250 (follow-up to #246/#234 review): repeated standalone encoded
/// punctuation ("token %3D%3D &lt;value&gt;", "token %253D%253D &lt;value&gt;") and
/// triple-encoded separators ("%252520"-style whitespace, "%25253D"-style
/// punctuation) in <see cref="ReasonPhraseScrubber"/>. Started as the
/// reproduction probe for #250 (leaking cases fail before the fix); the
/// benign/bound cases (including beyond-the-cap quadruple-encoded forms
/// between non-sensitive words) must stay unchanged.
/// </summary>
public class ReasonPhraseScrubbing250Tests
{
    [Theory]
    // Repeated standalone encoded punctuation after a bare sensitive key:
    // the whole run is one separator, so the spaced value must be dropped.
    [InlineData("Oops token %3D%3D SECRET_REASON_250")]
    [InlineData("Oops token %3A%3A SECRET_REASON_250")]
    [InlineData("Oops token %3B%3B SECRET_REASON_250")]
    [InlineData("Oops token %2C%2C SECRET_REASON_250")]
    [InlineData("Oops token %253D%253D SECRET_REASON_250")]
    [InlineData("Oops token %253A%253A SECRET_REASON_250")]
    [InlineData("Oops token %253B%253B SECRET_REASON_250")]
    [InlineData("Oops token %252C%252C SECRET_REASON_250")]
    [InlineData("Oops token %3D%3D%3D SECRET_REASON_250")]
    [InlineData("Oops token %253D%253D%253D SECRET_REASON_250")]
    [InlineData("Oops token %3d%3d SECRET_REASON_250")]
    [InlineData("Oops token %253d%253d SECRET_REASON_250")]
    // Mixed single-/double-encoded runs, and mixed punctuation in one run.
    [InlineData("Oops token %3D%253D SECRET_REASON_250")]
    [InlineData("Oops token %253D%3D SECRET_REASON_250")]
    [InlineData("Oops token %3D%3A SECRET_REASON_250")]
    [InlineData("Oops token %253D%253A SECRET_REASON_250")]
    [InlineData("Oops password %3D%3D SECRET_REASON_250")]
    [InlineData("Oops api_key %253D%253D SECRET_REASON_250")]
    // Repeated standalone separator in the auth-scheme skip continuation.
    [InlineData("Oops Bearer %3D%3D SECRET_REASON_250")]
    [InlineData("Oops Bearer %253D%253D SECRET_REASON_250")]
    [InlineData("Oops Bearer %3A%3A SECRET_REASON_250")]
    [InlineData("Oops token: Bearer %3D%3D SECRET_REASON_250")]
    [InlineData("Oops Authorization: Bearer %253D%253D SECRET_REASON_250")]
    // Triple-encoded whitespace ("%252520"-style), glued inside one token.
    [InlineData("Oops token%252520SECRET_REASON_250")]
    [InlineData("Oops token%252509SECRET_REASON_250")]
    [InlineData("Oops token%25250BSECRET_REASON_250")]
    [InlineData("Oops token%25250CSECRET_REASON_250")]
    [InlineData("Oops token%25250bSECRET_REASON_250")]
    [InlineData("Oops token%25250cSECRET_REASON_250")]
    [InlineData("Oops Bearer%252520SECRET_REASON_250")]
    [InlineData("Oops Bearer%252509SECRET_REASON_250")]
    [InlineData("Oops Bearer%25250BSECRET_REASON_250")]
    [InlineData("Oops Bearer%25250CSECRET_REASON_250")]
    [InlineData("Oops Basic%252520SECRET_REASON_250")]
    [InlineData("Oops OAuth%252520SECRET_REASON_250")]
    [InlineData("Oops password%252520SECRET_REASON_250")]
    [InlineData("Oops token%252520%252520SECRET_REASON_250")]
    [InlineData("Oops token%252520%20SECRET_REASON_250")]
    [InlineData("Oops Authorization%252520Bearer%252520SECRET_REASON_250")]
    // Triple-encoded whitespace beside a literal space / standalone.
    [InlineData("Oops token%252520 SECRET_REASON_250")]
    [InlineData("Oops token %252520SECRET_REASON_250")]
    [InlineData("Oops token %252520 SECRET_REASON_250")]
    [InlineData("Oops token %25250B SECRET_REASON_250")]
    [InlineData("Oops Bearer%252520 SECRET_REASON_250")]
    [InlineData("Oops Bearer %252520SECRET_REASON_250")]
    [InlineData("Oops Bearer %252520 SECRET_REASON_250")]
    // Triple-encoded punctuation ("%25253D"-style), glued inside one token.
    [InlineData("Oops token%25253DSECRET_REASON_250")]
    [InlineData("Oops token%25253ASECRET_REASON_250")]
    [InlineData("Oops token%25253BSECRET_REASON_250")]
    [InlineData("Oops token%25252CSECRET_REASON_250")]
    [InlineData("Oops token%25253dSECRET_REASON_250")]
    // Triple-encoded punctuation standalone / leading a spaced value.
    [InlineData("Oops token %25253D SECRET_REASON_250")]
    [InlineData("Oops token %25253DSECRET_REASON_250")]
    [InlineData("Oops token%25253D SECRET_REASON_250")]
    [InlineData("Oops token %25253D%25253D SECRET_REASON_250")]
    [InlineData("Oops token %3D%25253D SECRET_REASON_250")]
    [InlineData("Oops Bearer %25253D SECRET_REASON_250")]
    [InlineData("Oops Bearer %25253D%25253D SECRET_REASON_250")]
    // Triple-encoded forms in the #205 empty-assignment skip continuation.
    [InlineData("Oops Authorization: %252520Bearer SECRET_REASON_250")]
    [InlineData("Oops Authorization: %25253DBearer SECRET_REASON_250")]
    [InlineData("Oops Authorization:Bearer%252520 SECRET_REASON_250")]
    [InlineData("Oops Authorization:Bearer%25253D SECRET_REASON_250")]
    [InlineData("Oops token: %252520Bearer SECRET_REASON_250")]
    public void Scrub_RepeatedStandaloneOrTripleEncodedCredentialSeparator_RedactsSecret(string reason)
    {
        var scrubbed = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_250", scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Oops token %3D%3D SECRET_REASON_250 trailing")]
    [InlineData("Oops token %253D%253D SECRET_REASON_250 trailing")]
    [InlineData("Oops token %252520 SECRET_REASON_250 trailing")]
    [InlineData("Oops token%25253DSECRET_REASON_250 trailing")]
    [InlineData("Oops Bearer %252520 SECRET_REASON_250 trailing")]
    [InlineData("Authorization:Bearer%252520 SECRET_REASON_250 trailing")]
    public void Scrub_RepeatedOrTripleEncodedSeparator_RedactsOnlyTheValue(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_250", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }

    [Theory]
    // A literal space after a bare sensitive word stays benign (#189 semantics).
    [InlineData("Token Expired")]
    [InlineData("Key Not Found")]
    // Repeated encoded punctuation / triple-encoded separators between
    // non-sensitive words are not credential shapes and must not be
    // rewritten or dropped.
    [InlineData("Bad%3D%3DRequest")]
    [InlineData("Bad %3D%3D Request")]
    [InlineData("Bad%253D%253DRequest")]
    [InlineData("Bad%252520Request")]
    [InlineData("Bad%25253DRequest")]
    [InlineData("Bad%25253D%25253DRequest")]
    [InlineData("Oops%252520Something happened")]
    // Quadruple-encoded forms are beyond the bounded decode cap:
    // between non-sensitive words they are left untouched, not rewritten.
    [InlineData("Bad%25252520Request")]
    [InlineData("Bad%2525253DRequest")]
    public void Scrub_BenignPhrasesWithRepeatedOrTripleEncodedSeparators_AreUnchanged(string reason)
        => Assert.Equal(reason, ReasonPhraseScrubber.Scrub(reason));
}
