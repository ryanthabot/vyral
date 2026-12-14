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
/// Issue #432 (security-reviewer findings security-1 medium + security-2 low,
/// same skipValueToken re-arm mechanism): (1) a bare sensitive KEY NAME
/// consumed as an assignment's spaced value does not re-arm the skip, so the
/// following spaced credential survives verbatim ("Authorization: token
/// SECRET_X", "token: access_token SECRET_X", "Bearer token SECRET_X");
/// (2) a bare-sensitive-tail segment that is not the last non-empty segment
/// ("foo:access_token;bar SECRET_X", "foo:access_token;bar: SECRET_X") does
/// not arm the spaced-value skip. Started as the reproduction probe for #432
/// — the leak cases fail before the fix; glued-value counterexamples and
/// #372 benign-word pins must stay correct either way.
/// </summary>
public class ReasonPhraseScrubbing432Tests
{
    [Theory]
    // Bare/compound sensitive key name consumed as the spaced value of an
    // empty assignment / auth scheme: the following spaced credential must
    // be dropped too, trailing benign word kept.
    [InlineData("Oops Authorization: token SECRET_REASON_432 trailing")]
    [InlineData("Oops token: access_token SECRET_REASON_432 trailing")]
    [InlineData("Oops token: apitoken SECRET_REASON_432 trailing")]
    [InlineData("Oops Bearer token SECRET_REASON_432 trailing")]
    [InlineData("Oops token: foo:access_token SECRET_REASON_432 trailing")]
    [InlineData("Oops Authorization: foo:access_token SECRET_REASON_432 trailing")]
    // Same re-arm at the spaced-key glued-value site and the
    // \u-escaped bare-key site (every site that arms skipNext):
    [InlineData("Oops token :token SECRET_REASON_432 trailing")]
    [InlineData("Oops token :foo:access_token SECRET_REASON_432 trailing")]
    [InlineData("Oops tok\\u0065n token SECRET_REASON_432 trailing")]
    [InlineData("Oops tok\\u0065n foo:access_token SECRET_REASON_432 trailing")]
    // Compound/camelCase/encoded bare key spellings consumed as the value:
    [InlineData("Oops token: accessToken SECRET_REASON_432 trailing")]
    [InlineData("Oops Authorization: access%5Ftoken SECRET_REASON_432 trailing")]
    public void Scrub_ConsumedBareSensitiveKey_StillRedactsSpacedSecret(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_432", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }

    [Theory]
    // Bare-sensitive-tail segment followed only by benign junk segments:
    // the spaced value after the whole token must be dropped.
    [InlineData("Oops foo:access_token;bar SECRET_REASON_432 trailing")]
    [InlineData("Oops foo:access_token;bar: SECRET_REASON_432 trailing")]
    [InlineData("Oops foo:access_token;bar;baz SECRET_REASON_432 trailing")]
    [InlineData("Oops foo:access_token&bar SECRET_REASON_432 trailing")]
    public void Scrub_NonFinalBareSensitiveTailSegment_StillRedactsSpacedSecret(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_432", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }

    [Theory]
    // Same inputs through the lights delegation (ScrubDescription).
    [InlineData("Oops Authorization: token SECRET_REASON_432 trailing")]
    [InlineData("Oops foo:access_token;bar SECRET_REASON_432 trailing")]
    public void ScrubDescription_432Shapes_RedactSecret(string reason)
    {
        var result = LightsFailureSanitizer.ScrubDescription(reason);
        Assert.DoesNotContain("SECRET_REASON_432", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }

    [Theory]
    // Guards (#372/#328): glued values must never arm the re-arm; the
    // benign word after a glued consumed token survives.
    [InlineData("Oops token;==SECRET_REASON_432 trailing")]
    [InlineData("Oops Authorization: token=SECRET_REASON_432 trailing")]
    [InlineData("Oops Authorization: Bearer:SECRET_REASON_432 trailing")]
    [InlineData("Oops Authorization: foo:access_token=SECRET_REASON_432 trailing")]
    [InlineData("Oops foo:access_token;SECRET_REASON_432 trailing")]
    public void Scrub_GluedValue_NeverOverSkips(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_432", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }

    [Theory]
    // #430-required seam pin (duplicate-covered here): the webhook
    // plain-text body fallback surfaces the body through
    // ScrubDescription, so the #432 shapes must not leak there either.
    [InlineData("upstream failed Authorization: token SECRET_REASON_432 trailing")]
    [InlineData("upstream failed foo:access_token;bar SECRET_REASON_432 trailing")]
    public async Task Webhook_PlainTextBody_432Shapes_AreScrubbed(string body)
    {
        const string webhookUrl = "https://example.com:8443/lights";
        var handler = new RecordingHandler((_, _) => new HttpResponseMessage(
            HttpStatusCode.InternalServerError)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/plain"),
        });
        var client = new WebhookLightsClient(
            () => Task.FromResult((webhookUrl, (string?)null)), handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.StartsWith("❌", result);
        Assert.Contains("500", result, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_REASON_432", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }

    [Fact]
    public void Scrub_ConsumedTrailingDelimiterToken_KeepsBenignWord()
    {
        // #372 pin: consumed "token;" is not itself a bare sensitive key
        // name token (trailing delimiter), so "expired" survives.
        Assert.Equal("Oops expired", ReasonPhraseScrubber.Scrub("Oops Authorization: token; expired"));
    }

    [Fact]
    public void Scrub_AssignmentBearingFollowingSegment_DoesNotArmBareTailSkip()
    {
        // #432 acceptance guard: an assignment-bearing following segment
        // ("bar=baz", glued non-sensitive value) after a bare-sensitive-tail
        // segment does not arm the spaced-value skip via that segment.
        Assert.Equal("Oops expired", ReasonPhraseScrubber.Scrub("Oops foo:access_token;bar=baz expired"));
    }
}
