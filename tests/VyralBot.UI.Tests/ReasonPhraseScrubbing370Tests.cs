using System;
using VyralBot.Core.Services.Security;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #370 (follow-up from the independent review of #363/#362):
/// pin the accepted-risk bound for prefix-glued lowercase credential
/// names under the #362 boundary matcher. A sensitive stem glued as
/// the prefix of a single lowercase piece — no delimiter, camelCase
/// or digit boundary after it — is not a sensitive key, so the value
/// passes through unchanged at every recognition site. The boundary
/// spellings (delimited/camelCase/digit-separated pieces, and a
/// strong stem as a glued suffix) still scrub, pinned both ways here
/// so tightening or loosening the bound signals in tests. The
/// neutral marker ZZMARKER370 carries no sensitive piece itself —
/// a SECRET_-prefixed glued value would trigger the bare-tail check
/// on the value side ("xvalue=SECRET_REASON_370 …" drops the whole
/// token) and mask the key-side behaviour under test.
/// </summary>
public class ReasonPhraseScrubbing370Tests
{
    // Accepted-risk side: prefix-glued lowercase names (stem as the
    // prefix of one piece, letters glued after it) pass unchanged.
    [Theory]
    // Assignment keys (preceding-run site).
    [InlineData("Oops tokenvalue=ZZMARKER370 trailing")]
    [InlineData("Oops tokens=ZZMARKER370 trailing")]
    [InlineData("Oops tokenvalues=ZZMARKER370 trailing")]
    [InlineData("Oops tokenid=ZZMARKER370 trailing")]
    [InlineData("Oops secretvalue=ZZMARKER370 trailing")]
    [InlineData("Oops secrets=ZZMARKER370 trailing")]
    [InlineData("Oops passwordvalue=ZZMARKER370 trailing")]
    [InlineData("Oops passwords=ZZMARKER370 trailing")]
    [InlineData("Oops passwdvalue=ZZMARKER370 trailing")]
    [InlineData("Oops apikeyvalue=ZZMARKER370 trailing")]
    [InlineData("Oops secretkey=ZZMARKER370 trailing")]
    [InlineData("Oops tokenkey=ZZMARKER370 trailing")]
    [InlineData("Oops authvalue=ZZMARKER370 trailing")]
    [InlineData("Oops keyvalue=ZZMARKER370 trailing")]
    [InlineData("Oops accesstokenvalue=ZZMARKER370 trailing")]
    // Colon assignment and spaced bare-key sites.
    [InlineData("Oops tokenvalue: ZZMARKER370 trailing")]
    [InlineData("Oops tokens: ZZMARKER370 trailing")]
    [InlineData("Oops tokenvalue : ZZMARKER370 trailing")]
    [InlineData("Oops tokens : ZZMARKER370 trailing")]
    // Bare-tail and run-adjacent bare-tail sites.
    [InlineData("Oops foo:tokenvalue ZZMARKER370 trailing")]
    [InlineData("Oops foo:tokens ZZMARKER370 trailing")]
    [InlineData("Oops foo:secretvalue ZZMARKER370 trailing")]
    [InlineData("Oops foo==tokenvalue ZZMARKER370 trailing")]
    [InlineData("Oops foo==tokens ZZMARKER370 trailing")]
    [InlineData("Oops foo==secretvalue ZZMARKER370 trailing")]
    // Multi-segment bare-key site.
    [InlineData("Oops tokenvalue;ZZMARKER370 trailing")]
    [InlineData("Oops tokens;ZZMARKER370 trailing")]
    public void Scrub_PrefixGluedLowercaseNames_AreAcceptedRiskUnchanged(string reason)
        => Assert.Equal(reason, ReasonPhraseScrubber.Scrub(reason));

    // In-bound side: the same stems with a piece boundary (delimiter,
    // camelCase, letter↔digit) or as a glued suffix still scrub, and
    // only the value is dropped — the trailing benign word survives.
    [Theory]
    [InlineData("Oops tokenValue=ZZMARKER370 trailing")]
    [InlineData("Oops token_value=ZZMARKER370 trailing")]
    [InlineData("Oops token-value=ZZMARKER370 trailing")]
    [InlineData("Oops token.value=ZZMARKER370 trailing")]
    [InlineData("Oops token123=ZZMARKER370 trailing")]
    [InlineData("Oops secretValue=ZZMARKER370 trailing")]
    [InlineData("Oops secret_value=ZZMARKER370 trailing")]
    [InlineData("Oops apiKeyValue=ZZMARKER370 trailing")]
    [InlineData("Oops api_key_value=ZZMARKER370 trailing")]
    [InlineData("Oops accesstoken=ZZMARKER370 trailing")]
    [InlineData("Oops mysecret=ZZMARKER370 trailing")]
    [InlineData("Oops apikey=ZZMARKER370 trailing")]
    [InlineData("Oops foo:token_value ZZMARKER370 trailing")]
    [InlineData("Oops foo:tokenValue ZZMARKER370 trailing")]
    [InlineData("Oops token_value : ZZMARKER370 trailing")]
    public void Scrub_BoundaryCounterparts_RedactOnlyTheValue(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("ZZMARKER370", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }
}
