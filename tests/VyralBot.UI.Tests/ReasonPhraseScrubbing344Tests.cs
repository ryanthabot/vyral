using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using VyralBot.Core.Services.Security;
using VyralBot.Integrations.Lights;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #344 (follow-up to #320/#308 review): compound bare-tail names
/// ("foo:access_token &lt;value&gt;", "a:b:client_secret &lt;value&gt;") leak
/// through <see cref="ReasonPhraseScrubber"/> — the sensitive key is the
/// trailing segment of a compound name glued after a non-sensitive
/// separator, with its value spaced in the following token, so the exact-
/// name bare-tail check misses it. Started as the reproduction probe for
/// #344 (the compound bare-tail cases fail before the fix); glued-value
/// counterexamples, trailing benign words, and benign phrases must stay
/// correct either way.
/// </summary>
public class ReasonPhraseScrubbing344Tests
{
    [Theory]
    // Compound bare-tail name: sensitive key as the trailing segment of a
    // compound name after a non-sensitive separator, value spaced after it.
    [InlineData("Oops foo:access_token SECRET_REASON_344")]
    [InlineData("Oops foo:refresh_token SECRET_REASON_344")]
    [InlineData("Oops foo:auth_token SECRET_REASON_344")]
    [InlineData("Oops foo:client_secret SECRET_REASON_344")]
    [InlineData("Oops foo:my_password SECRET_REASON_344")]
    [InlineData("Oops foo:password_hint SECRET_REASON_344")]
    [InlineData("Oops foo:api_key SECRET_REASON_344")]
    [InlineData("Oops foo:access-token SECRET_REASON_344")]
    [InlineData("Oops foo:access.token SECRET_REASON_344")]
    [InlineData("Oops foo:accessToken SECRET_REASON_344")]
    [InlineData("Oops foo:clientSecret SECRET_REASON_344")]
    [InlineData("Oops foo:myPassword SECRET_REASON_344")]
    [InlineData("Oops foo:access%5Ftoken SECRET_REASON_344")]
    // Multi-segment compounds with a sensitive tail: several separators
    // before the compound name, or a segment delimiter before its segment.
    [InlineData("Oops a:b:access_token SECRET_REASON_344")]
    [InlineData("Oops a=b:access_token SECRET_REASON_344")]
    [InlineData("Oops x=1:y=2:client_secret SECRET_REASON_344")]
    [InlineData("Oops foo:bar:baz:refresh_token SECRET_REASON_344")]
    [InlineData("Oops foo;bar:access_token SECRET_REASON_344")]
    [InlineData("Oops a=b&c:access_token SECRET_REASON_344")]
    // Encoded separator before the compound tail (single- through
    // quadruple-encoded colon, #234/#250/#307 families).
    [InlineData("Oops foo%3Aaccess_token SECRET_REASON_344")]
    [InlineData("Oops foo%253Aaccess_token SECRET_REASON_344")]
    [InlineData("Oops foo%25253Aaccess_token SECRET_REASON_344")]
    [InlineData("Oops foo%2525253Aaccess_token SECRET_REASON_344")]
    [InlineData("Oops foo%3Aaccess%5Ftoken SECRET_REASON_344")]
    // Encoded-whitespace separator trailing the compound tail, value spaced
    // after it (#204/#234 families).
    [InlineData("Oops foo:access_token%20 SECRET_REASON_344")]
    [InlineData("Oops foo:access_token%09 SECRET_REASON_344")]
    [InlineData("Oops foo:access_token%0B SECRET_REASON_344")]
    [InlineData("Oops foo:access_token%2520 SECRET_REASON_344")]
    [InlineData("Oops foo:access_token%25252520 SECRET_REASON_344")]
    // Spaced separator / spaced auth scheme after the compound tail
    // (#205 family): the tail's skip must continue through them.
    [InlineData("Oops foo:access_token : SECRET_REASON_344")]
    [InlineData("Oops foo:access_token Bearer SECRET_REASON_344")]
    [InlineData("Oops foo:client_secret Basic SECRET_REASON_344")]
    // Quoted / JSON-ish variants (webhook plain-text fallback shape).
    [InlineData("Oops {\"error\":\"foo:access_token SECRET_REASON_344\"}")]
    [InlineData("Oops {\"error\":\"access_token SECRET_REASON_344\"}")]
    [InlineData("Oops \"error\":\"client_secret SECRET_REASON_344\"")]
    public void Scrub_CompoundBareTail_RedactsSecret(string reason)
    {
        var scrubbed = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_344", scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    // Only the credential value is dropped; trailing benign words survive.
    [InlineData("Oops foo:access_token SECRET_REASON_344 trailing")]
    [InlineData("Oops a:b:client_secret SECRET_REASON_344 trailing")]
    [InlineData("Oops foo%3Aaccess_token SECRET_REASON_344 trailing")]
    [InlineData("Oops foo:access_token%20 SECRET_REASON_344 trailing")]
    [InlineData("Oops foo:access_token Bearer SECRET_REASON_344 trailing")]
    [InlineData("Oops {\"error\":\"foo:access_token SECRET_REASON_344\"} trailing")]
    public void Scrub_CompoundBareTail_RedactsOnlyTheValue(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_344", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }

    [Theory]
    // Glued-value counterexamples: the value is inside the credential token,
    // so the following benign word must never be over-skipped (the #328
    // shapes, respelled with a compound sensitive name where applicable).
    [InlineData("Oops foo:access_token=SECRET_REASON_344 trailing")]
    [InlineData("Oops foo:access_token:SECRET_REASON_344 trailing")]
    [InlineData("Oops Bearer:SECRET_REASON_344 trailing")]
    [InlineData("Oops token==SECRET_REASON_344 trailing")]
    [InlineData("Oops token;==SECRET_REASON_344 trailing")]
    public void Scrub_GluedValue_RedactsOnlyTheValue(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_344", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }

    [Theory]
    // Benign phrases unchanged, including a non-sensitive trailing word
    // after a colon and non-sensitive separator runs.
    [InlineData("Not Found")]
    [InlineData("Token Expired")]
    [InlineData("Key Not Found")]
    [InlineData("Bad Request: missing field")]
    [InlineData("foo:bar")]
    [InlineData("Oops foo:bar trailing")]
    [InlineData("Oops foo:access denied")]
    [InlineData("Oops foo:missing field")]
    [InlineData("Bad==Request")]
    [InlineData("foo;== bar")]
    public void Scrub_BenignPhrases_AreUnchanged(string reason)
        => Assert.Equal(reason, ReasonPhraseScrubber.Scrub(reason));

    [Fact]
    public async Task Webhook_PlainTextBody_CompoundBareTail_IsScrubbed()
    {
        // Webhook plain-text fallback shape (#249): a non-JSON body is the
        // description itself, scrubbed before it is surfaced. A compound
        // bare-tail credential in that body must not leak either.
        const string webhookUrl = "https://example.com:8443/lights";
        var handler = new RecordingHandler((_, _) => new HttpResponseMessage(
            HttpStatusCode.InternalServerError)
        {
            Content = new StringContent(
                "upstream failed foo:access_token SECRET_REASON_344 trailing",
                Encoding.UTF8, "text/plain"),
        });
        var client = new WebhookLightsClient(
            () => Task.FromResult((webhookUrl, (string?)null)), handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.StartsWith("❌", result);
        Assert.Contains("500", result, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_REASON_344", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }
}
