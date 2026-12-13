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
/// Issue #308: earliest-separator bypass in <see cref="ReasonPhraseScrubber"/> —
/// <c>TryFindAssignment</c> returns only the earliest separator and
/// <c>IsCredentialToken</c> abandons the segment when that key is
/// non-sensitive, so <c>foo:token=SECRET</c> survives verbatim. Also covers
/// the quoted/JSON-ish variant reachable via the webhook plain-text fallback
/// path (a &gt;4096-char JSON error body truncated to invalid JSON).
/// Started as the reproduction probe for #308 (leaking cases fail before
/// the fix); benign phrases must stay unchanged.
/// </summary>
public class ReasonPhraseScrubbing308Tests
{
    [Theory]
    // Earliest separator has a non-sensitive key; a later separator in the
    // same segment has a sensitive key whose value must be scrubbed.
    [InlineData("Oops foo:token=SECRET_REASON_308")]
    [InlineData("Oops foo=bar:token=SECRET_REASON_308")]
    [InlineData("Oops foo:password=SECRET_REASON_308")]
    [InlineData("Oops a=b&c:token=SECRET_REASON_308")]
    [InlineData("Oops foo:token:SECRET_REASON_308")]
    [InlineData("Oops x=1:y=2:token=SECRET_REASON_308")]
    [InlineData("Oops foo%3Atoken%3DSECRET_REASON_308")]
    [InlineData("Oops foo:token%3DSECRET_REASON_308")]
    [InlineData("Oops foo%3Dbar%3Atoken%3DSECRET_REASON_308")]
    // Acceptance case (segment-split form): sensitive assignment after '&'.
    [InlineData("Oops a=b&token=SECRET_REASON_308")]
    // Quoted / JSON-ish variants: earliest key is "error" (non-sensitive),
    // later "token=" assignment must still trigger scrubbing.
    [InlineData("Oops {\"error\":\"token=SECRET_REASON_308\"}")]
    [InlineData("Oops \"error\":\"token=SECRET_REASON_308\"")]
    [InlineData("Oops foo:\"token\":\"SECRET_REASON_308\"")]
    // Bare sensitive key / auth scheme glued after a non-sensitive
    // separator, with the value spaced in the following token.
    [InlineData("Oops foo:token SECRET_REASON_308")]
    [InlineData("Oops foo:Bearer SECRET_REASON_308")]
    [InlineData("Oops {\"error\":\"Bearer SECRET_REASON_308\"}")]
    [InlineData("Oops {\"error\":\"token SECRET_REASON_308\"}")]
    // Double-/triple-encoded later separators, and mixed forms.
    [InlineData("Oops foo%253Atoken%253DSECRET_REASON_308")]
    [InlineData("Oops foo%25253Atoken%25253DSECRET_REASON_308")]
    [InlineData("Oops foo%2525253Atoken%2525253DSECRET_REASON_308")]
    [InlineData("Oops foo:token%25253DSECRET_REASON_308")]
    [InlineData("Oops foo%3Dbar:token%3ASECRET_REASON_308")]
    [InlineData("Oops \"error\"%3A\"token\"%3DSECRET_REASON_308")]
    // Normalised sensitive names behind a non-sensitive prefix.
    [InlineData("Oops foo:api_key=SECRET_REASON_308")]
    [InlineData("Oops foo:access-token=SECRET_REASON_308")]
    [InlineData("Oops a=b;c:password=SECRET_REASON_308")]
    // Empty later assignment value, spaced in the following token.
    [InlineData("Oops foo:token= SECRET_REASON_308")]
    [InlineData("Oops {\"error\": \"token=SECRET_REASON_308\"}")]
    [InlineData("Oops foo:Bearer%20SECRET_REASON_308")]
    [InlineData("Oops foo%3ABearer%20SECRET_REASON_308")]
    // Review regression pins: sensitive name is the LEADING run, broken
    // by a quote/dot before a second name run + separator. The preceding
    // run ("foo") is non-sensitive, but the old leading-run key ("token")
    // must still make the assignment sensitive (union, not replacement).
    [InlineData("Oops token.\"foo\"=SECRET_REASON_308")]
    [InlineData("Oops token.\"foo\":SECRET_REASON_308")]
    [InlineData("Oops token_\"foo\"=SECRET_REASON_308")]
    [InlineData("Oops \"token\".\"foo\"=SECRET_REASON_308")]
    // Glued separator-run assignment value: the repeated separator is
    // one separator (#250), so the spaced value after it is the
    // credential and must be dropped like an empty assignment's value.
    [InlineData("Oops token== SECRET_REASON_308")]
    [InlineData("Oops token%3D%3D SECRET_REASON_308")]
    [InlineData("Oops foo:token== SECRET_REASON_308")]
    [InlineData("Oops foo:token%3D%3D SECRET_REASON_308")]
    [InlineData("Oops foo:token:: SECRET_REASON_308")]
    public void Scrub_LaterSensitiveSeparatorAfterNonSensitivePrefix_RedactsSecret(string reason)
    {
        var scrubbed = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_308", scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Oops foo:token=SECRET_REASON_308 trailing")]
    [InlineData("Oops foo:token SECRET_REASON_308 trailing")]
    [InlineData("Oops foo:Bearer SECRET_REASON_308 trailing")]
    [InlineData("Oops {\"error\":\"token=SECRET_REASON_308\"} trailing")]
    [InlineData("Oops a=b&token=SECRET_REASON_308 trailing")]
    [InlineData("Oops token.\"foo\"=SECRET_REASON_308 trailing")]
    [InlineData("Oops token== SECRET_REASON_308 trailing")]
    public void Scrub_LaterSensitiveSeparator_RedactsOnlyTheValue(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_308", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }

    [Theory]
    [InlineData("Not Found")]
    [InlineData("Token Expired")]
    [InlineData("Bad Request: missing field")]
    [InlineData("foo:bar")]
    [InlineData("a=b")]
    [InlineData("foo:bar=baz")]
    [InlineData("Oops foo:bar trailing")]
    public void Scrub_BenignPhrases_AreUnchanged(string reason)
        => Assert.Equal(reason, ReasonPhraseScrubber.Scrub(reason));

    [Fact]
    public async Task Webhook_TruncatedJsonErrorBody_PlainTextFallback_RedactsSecret()
    {
        // >4096-char JSON error body: truncated to 4096 chars -> invalid
        // JSON -> parse failure -> plain-text fallback -> scrubbed body.
        // The JSON-ish token {"error":"...token=SECRET... must not leak.
        var secret = "SECRET_WEBHOOK_308";
        var padding = new string('x', 5000);
        var body = "{\"error\":\"foo:token=" + secret + " " + padding + "\"}";
        Assert.True(body.Length > 4096);

        var handler = new RecordingHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        var client = new WebhookLightsClient(
            () => Task.FromResult(("https://example.com/lights", (string?)"token123")),
            handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.StartsWith("❌", result);
        Assert.Contains("500", result, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, result, StringComparison.OrdinalIgnoreCase);
    }
}
