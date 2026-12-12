using System;
using VyralBot.Core.Services.Security;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #204 (follow-up to #189/#202 review): percent-encoded-space
/// ("%20"/"%09") credential separators in <see cref="ReasonPhraseScrubber"/>.
/// Glued ("token%20…", "Bearer%20…"), repeated, mixed, and standalone
/// ("token %20 …") encoded spaces separate a credential name/scheme from
/// its value exactly like the separators #189 already handled, so the
/// secret must never survive scrubbing. Started as the reproduction
/// probe for #204 (all cases failed before the fix).
/// </summary>
public class ReasonPhraseScrubbing204Tests
{
    [Theory]
    // Glued inside one token (the examples named in #204).
    [InlineData("Oops token%20SECRET_REASON_204")]
    [InlineData("Oops token%09SECRET_REASON_204")]
    [InlineData("Oops Bearer%20SECRET_REASON_204")]
    [InlineData("Oops Bearer%09SECRET_REASON_204")]
    [InlineData("Oops Basic%20SECRET_REASON_204")]
    [InlineData("Oops OAuth%20SECRET_REASON_204")]
    [InlineData("Oops password%20SECRET_REASON_204")]
    [InlineData("Oops api_key%20SECRET_REASON_204")]
    [InlineData("Oops Authorization%20Bearer%20SECRET_REASON_204")]
    // Repeated / mixed encoded-space runs.
    [InlineData("Oops token%20%20SECRET_REASON_204")]
    [InlineData("Oops token%09%20SECRET_REASON_204")]
    [InlineData("Oops Bearer%20%20SECRET_REASON_204")]
    // Encoded space beside a literal space (trailing, leading, standalone).
    [InlineData("Oops token%20 SECRET_REASON_204")]
    [InlineData("Oops token %20SECRET_REASON_204")]
    [InlineData("Oops token %20 SECRET_REASON_204")]
    [InlineData("Oops token %20%20 SECRET_REASON_204")]
    [InlineData("Oops Bearer%20 SECRET_REASON_204")]
    [InlineData("Oops Bearer %20SECRET_REASON_204")]
    [InlineData("Oops Bearer %20 SECRET_REASON_204")]
    [InlineData("Oops Bearer %09 SECRET_REASON_204")]
    // Combined with #205 (spaced scheme value of an empty assignment):
    // a %20 around the bare scheme must not break the skip continuation.
    [InlineData("Oops Authorization: %20Bearer SECRET_REASON_204")]
    [InlineData("Oops Authorization:Bearer%20 SECRET_REASON_204")]
    [InlineData("Oops token: %20Bearer SECRET_REASON_204")]
    public void Scrub_PercentEncodedSpaceCredentialSeparator_RedactsSecret(string reason)
    {
        var scrubbed = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_204", scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    // A literal space after a bare sensitive word stays benign (#189
    // semantics): only the percent-encoded glued form is an assignment.
    [InlineData("Token Expired")]
    [InlineData("Key Not Found")]
    // Percent-encoded space between non-sensitive words is not a
    // credential shape and must not be rewritten or dropped.
    [InlineData("Bad%20Request")]
    [InlineData("Oops%20Something happened")]
    public void Scrub_BenignPhrasesWithEncodedSpace_AreUnchanged(string reason)
        => Assert.Equal(reason, ReasonPhraseScrubber.Scrub(reason));
}
