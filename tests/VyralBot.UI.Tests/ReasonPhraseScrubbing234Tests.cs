using System;
using VyralBot.Core.Services.Security;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #234 (follow-up to #204/#220 review): percent-encoded vertical-tab
/// / form-feed ("%0B"/"%0C") and double-encoded ("%2520"/"%2509"-style, one
/// extra level of percent-decoding) credential separators in
/// <see cref="ReasonPhraseScrubber"/>. Glued, repeated, mixed, and standalone
/// forms separate a credential name/scheme from its value exactly like the
/// "%20"/"%09" separators #204 handled, so the secret must never survive
/// scrubbing. Started as the reproduction probe for #234 (leaking cases
/// failed before the fix).
/// </summary>
public class ReasonPhraseScrubbing234Tests
{
    [Theory]
    // %0B (vertical tab) / %0C (form feed), glued inside one token.
    [InlineData("Oops token%0BSECRET_REASON_234")]
    [InlineData("Oops token%0CSECRET_REASON_234")]
    [InlineData("Oops token%0bSECRET_REASON_234")]
    [InlineData("Oops token%0cSECRET_REASON_234")]
    [InlineData("Oops Bearer%0BSECRET_REASON_234")]
    [InlineData("Oops Bearer%0CSECRET_REASON_234")]
    [InlineData("Oops Basic%0CSECRET_REASON_234")]
    [InlineData("Oops OAuth%0BSECRET_REASON_234")]
    [InlineData("Oops password%0BSECRET_REASON_234")]
    [InlineData("Oops api_key%0CSECRET_REASON_234")]
    [InlineData("Oops Authorization%0BBearer%0CSECRET_REASON_234")]
    // Repeated / mixed encoded-whitespace runs (%20/%09/%0B/%0C).
    [InlineData("Oops token%0B%0CSECRET_REASON_234")]
    [InlineData("Oops token%20%0BSECRET_REASON_234")]
    [InlineData("Oops token%0C%09SECRET_REASON_234")]
    [InlineData("Oops Bearer%09%0CSECRET_REASON_234")]
    // %0B/%0C beside a literal space (trailing, leading, standalone).
    [InlineData("Oops token%0B SECRET_REASON_234")]
    [InlineData("Oops token %0BSECRET_REASON_234")]
    [InlineData("Oops token %0B SECRET_REASON_234")]
    [InlineData("Oops token %0C SECRET_REASON_234")]
    [InlineData("Oops Bearer%0C SECRET_REASON_234")]
    [InlineData("Oops Bearer %0BSECRET_REASON_234")]
    [InlineData("Oops Bearer %0C SECRET_REASON_234")]
    // Double-encoded encoded-whitespace ("%2520"/"%2509"/"%250B"/"%250C"),
    // glued inside one token.
    [InlineData("Oops token%2520SECRET_REASON_234")]
    [InlineData("Oops token%2509SECRET_REASON_234")]
    [InlineData("Oops token%250BSECRET_REASON_234")]
    [InlineData("Oops token%250CSECRET_REASON_234")]
    [InlineData("Oops token%250bSECRET_REASON_234")]
    [InlineData("Oops token%250cSECRET_REASON_234")]
    [InlineData("Oops Bearer%2520SECRET_REASON_234")]
    [InlineData("Oops Bearer%2509SECRET_REASON_234")]
    [InlineData("Oops Bearer%250BSECRET_REASON_234")]
    [InlineData("Oops Bearer%250CSECRET_REASON_234")]
    [InlineData("Oops Basic%2520SECRET_REASON_234")]
    [InlineData("Oops password%2520SECRET_REASON_234")]
    [InlineData("Oops Authorization%2520Bearer%2520SECRET_REASON_234")]
    // Repeated / mixed double-encoded and single-encoded runs.
    [InlineData("Oops token%2520%2520SECRET_REASON_234")]
    [InlineData("Oops token%2520%2509SECRET_REASON_234")]
    [InlineData("Oops token%250B%250CSECRET_REASON_234")]
    [InlineData("Oops token%20%2520SECRET_REASON_234")]
    [InlineData("Oops token%2520%09SECRET_REASON_234")]
    [InlineData("Oops Bearer%2520%2520SECRET_REASON_234")]
    // Double-encoded beside a literal space (trailing, leading, standalone).
    [InlineData("Oops token%2520 SECRET_REASON_234")]
    [InlineData("Oops token %2520SECRET_REASON_234")]
    [InlineData("Oops token %2520 SECRET_REASON_234")]
    [InlineData("Oops token %250B SECRET_REASON_234")]
    [InlineData("Oops Bearer%2509 SECRET_REASON_234")]
    [InlineData("Oops Bearer %2520SECRET_REASON_234")]
    [InlineData("Oops Bearer %2520 SECRET_REASON_234")]
    // Double-encoded assignment / segment separators (one extra decode level).
    [InlineData("Oops token%253DSECRET_REASON_234")]
    [InlineData("Oops token%253ASECRET_REASON_234")]
    [InlineData("Oops token%253BSECRET_REASON_234")]
    [InlineData("Oops token%252CSECRET_REASON_234")]
    [InlineData("Oops token %253D SECRET_REASON_234")]
    [InlineData("Oops token %2520SECRET_REASON_234 trailing")]
    // Combined with #205 (spaced scheme value of an empty assignment):
    // a %0B/%0C or double-encoded space around the bare scheme must not
    // break the skip continuation.
    [InlineData("Oops Authorization: %0BBearer SECRET_REASON_234")]
    [InlineData("Oops Authorization: %2520Bearer SECRET_REASON_234")]
    [InlineData("Oops Authorization:Bearer%0B SECRET_REASON_234")]
    [InlineData("Oops Authorization:Bearer%2520 SECRET_REASON_234")]
    [InlineData("Oops token: %250CBearer SECRET_REASON_234")]
    public void Scrub_VtabFormFeedOrDoubleEncodedCredentialSeparator_RedactsSecret(string reason)
    {
        var scrubbed = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_234", scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("token%0BBearer SECRET_REASON_234 trailing")]
    [InlineData("Bearer%2520 SECRET_REASON_234 trailing")]
    [InlineData("token %2520 SECRET_REASON_234 trailing")]
    [InlineData("Authorization:Bearer%0C SECRET_REASON_234 trailing")]
    public void Scrub_NewEncodedSeparators_RedactsOnlyTheValue(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_234", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }

    [Theory]
    // A literal space after a bare sensitive word stays benign (#189
    // semantics): only the encoded glued forms are assignments.
    [InlineData("Token Expired")]
    [InlineData("Key Not Found")]
    // Encoded whitespace (single or double) between non-sensitive words is
    // not a credential shape and must not be rewritten or dropped.
    [InlineData("Bad%0BRequest")]
    [InlineData("Bad%0CRequest")]
    [InlineData("Bad%2520Request")]
    [InlineData("Bad%2509Request")]
    [InlineData("Bad%250BRequest")]
    [InlineData("Oops%2520Something happened")]
    // Triple-encoded is beyond the one extra decode level (#234 bound):
    // between non-sensitive words it is left untouched, not rewritten.
    [InlineData("Bad%252520Request")]
    public void Scrub_BenignPhrasesWithNewEncodedSeparators_AreUnchanged(string reason)
        => Assert.Equal(reason, ReasonPhraseScrubber.Scrub(reason));
}
