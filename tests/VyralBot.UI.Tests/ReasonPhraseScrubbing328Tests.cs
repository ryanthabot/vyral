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
/// Issue #328 (follow-up to #320/#308 review): glued separator-run values
/// ("token== SECRET", "token:= SECRET") leak through
/// <see cref="ReasonPhraseScrubber"/> — the scrubber consumed only the
/// earliest separator of a run glued to the key, so the spaced value after
/// the run survived. Started as the reproduction probe for #328 (the
/// spaced-value cases fail before the fix); glued-value cases, trailing
/// benign words, and benign phrases must stay correct either way.
///
/// Issue #339 pins the separator-run continuation shapes probed during the
/// #328 review (multi-segment runs and separator-wrapped scheme segments),
/// including the empty-assignment / spaced-key continuations that leaked
/// before the #339 fix ("Authorization: token;== …", "token :token;== …") and
/// the glued-value counterexamples that must not over-skip ("Authorization:
/// token==SECRET trailing").
/// </summary>
public class ReasonPhraseScrubbing328Tests
{
    [Theory]
    // Glued separator run + spaced value: the value is the token after the
    // run ("token== <value>", "token:= <value>").
    [InlineData("Oops token== SECRET_REASON_328")]
    [InlineData("Oops token:= SECRET_REASON_328")]
    [InlineData("Oops token:: SECRET_REASON_328")]
    [InlineData("Oops token:== SECRET_REASON_328")]
    [InlineData("Oops token=:= SECRET_REASON_328")]
    [InlineData("Oops token;; SECRET_REASON_328")]
    [InlineData("Oops token,, SECRET_REASON_328")]
    [InlineData("Oops password:: SECRET_REASON_328")]
    [InlineData("Oops api_key== SECRET_REASON_328")]
    [InlineData("Oops secret:= SECRET_REASON_328")]
    [InlineData("Oops Authorization== SECRET_REASON_328")]
    [InlineData("Oops Bearer== SECRET_REASON_328")]
    [InlineData("Oops Bearer:= SECRET_REASON_328")]
    [InlineData("Oops Basic:: SECRET_REASON_328")]
    [InlineData("Oops OAuth== SECRET_REASON_328")]
    // Encoded separator runs glued to the key, value spaced after them.
    [InlineData("Oops token%3D%3D SECRET_REASON_328")]
    [InlineData("Oops token%3A%3A SECRET_REASON_328")]
    [InlineData("Oops token%253D%253D SECRET_REASON_328")]
    [InlineData("Oops token%25253D%25253D SECRET_REASON_328")]
    [InlineData("Oops token=%3D SECRET_REASON_328")]
    [InlineData("Oops token%3D= SECRET_REASON_328")]
    [InlineData("Oops token:== Bearer SECRET_REASON_328")]
    [InlineData("Oops token== Bearer SECRET_REASON_328")]
    // Separator runs spanning a segment delimiter ("token;== <value>").
    [InlineData("Oops token;== SECRET_REASON_328")]
    [InlineData("Oops token;= SECRET_REASON_328")]
    [InlineData("Oops token,== SECRET_REASON_328")]
    [InlineData("Oops Bearer;== SECRET_REASON_328")]
    [InlineData("Oops token;==Bearer SECRET_REASON_328")]
    [InlineData("Oops token==; SECRET_REASON_328")]
    [InlineData("Oops token==;== SECRET_REASON_328")]
    // Continuation shapes (#339): a multi-segment credential consumed as an
    // empty assignment's spaced value, or glued after a bare sensitive key,
    // still expects its own spaced value when it ends in a separator run or
    // a wrapped bare scheme. These leaked before the #339 fix.
    [InlineData("Oops Authorization: token;== SECRET_REASON_328")]
    [InlineData("Oops Authorization: token;==Bearer SECRET_REASON_328")]
    [InlineData("Oops Authorization: token;Bearer== SECRET_REASON_328")]
    [InlineData("Oops token: token;== SECRET_REASON_328")]
    [InlineData("Oops token :token;== SECRET_REASON_328")]
    [InlineData("Oops token =token;==Bearer SECRET_REASON_328")]
    [InlineData("Oops token :=token;== SECRET_REASON_328")]
    // Glued separator run + glued value (value inside the same token).
    [InlineData("Oops token==SECRET_REASON_328")]
    [InlineData("Oops token:=SECRET_REASON_328")]
    [InlineData("Oops token::SECRET_REASON_328")]
    [InlineData("Oops token%3D%3DSECRET_REASON_328")]
    [InlineData("Oops Bearer==SECRET_REASON_328")]
    [InlineData("Oops Bearer:SECRET_REASON_328")]
    public void Scrub_GluedSeparatorRunValue_RedactsSecret(string reason)
    {
        var scrubbed = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_328", scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    // Only the credential value is dropped; trailing benign words survive.
    // The glued-value cases pin the counterexample: a fix must not turn a
    // run before a glued value into a skip of the following benign token.
    [InlineData("Oops token== SECRET_REASON_328 trailing")]
    [InlineData("Oops token:= SECRET_REASON_328 trailing")]
    [InlineData("Oops token==SECRET_REASON_328 trailing")]
    [InlineData("Oops Bearer:SECRET_REASON_328 trailing")]
    [InlineData("Oops Bearer==SECRET_REASON_328 trailing")]
    [InlineData("Oops token== Bearer SECRET_REASON_328 trailing")]
    [InlineData("Oops token;== SECRET_REASON_328 trailing")]
    [InlineData("Oops token;==SECRET_REASON_328 trailing")]
    // Probed multi-segment runs (#339): repeated segment delimiters, several
    // run segments, trailing delimiters, encoded delimiters/runs, '&'/','.
    [InlineData("Oops token;Bearer== SECRET_REASON_328 trailing")]
    [InlineData("Oops token;;== SECRET_REASON_328 trailing")]
    [InlineData("Oops token;==;== SECRET_REASON_328 trailing")]
    [InlineData("Oops token,;== SECRET_REASON_328 trailing")]
    [InlineData("Oops token;==; SECRET_REASON_328 trailing")]
    [InlineData("Oops Bearer;;== SECRET_REASON_328 trailing")]
    [InlineData("Oops Bearer;==;== SECRET_REASON_328 trailing")]
    [InlineData("Oops token;%3D%3D SECRET_REASON_328 trailing")]
    [InlineData("Oops token%3B== SECRET_REASON_328 trailing")]
    [InlineData("Oops token&== SECRET_REASON_328 trailing")]
    [InlineData("Oops token&Bearer SECRET_REASON_328 trailing")]
    [InlineData("Oops token==;Bearer SECRET_REASON_328 trailing")]
    [InlineData("Oops token;Bearer;== SECRET_REASON_328 trailing")]
    [InlineData("Oops token;;Bearer SECRET_REASON_328 trailing")]
    // Probed separator-wrapped scheme segments (#339), glued and spaced-key.
    [InlineData("Oops token;==Bearer== SECRET_REASON_328 trailing")]
    [InlineData("Oops Authorization;==Bearer SECRET_REASON_328 trailing")]
    [InlineData("Oops Authorization;Bearer== SECRET_REASON_328 trailing")]
    [InlineData("Oops token;==Basic SECRET_REASON_328 trailing")]
    [InlineData("Oops token;Basic== SECRET_REASON_328 trailing")]
    [InlineData("Oops token,==Bearer SECRET_REASON_328 trailing")]
    [InlineData("Oops token==Bearer SECRET_REASON_328 trailing")]
    [InlineData("Oops token:=Bearer SECRET_REASON_328 trailing")]
    [InlineData("Oops token==Bearer== SECRET_REASON_328 trailing")]
    [InlineData("Oops token ==Bearer SECRET_REASON_328 trailing")]
    [InlineData("Oops token ==Bearer== SECRET_REASON_328 trailing")]
    [InlineData("Oops token ;==Bearer SECRET_REASON_328 trailing")]
    [InlineData("Oops token ;== SECRET_REASON_328 trailing")]
    // Continuations while an empty assignment's skip is armed (#339).
    // These leaked before the #339 fix; trailing-word preservation pins
    // that the re-armed skip stops at the real value.
    [InlineData("Oops Authorization: token;== SECRET_REASON_328 trailing")]
    [InlineData("Oops Authorization: token;==Bearer SECRET_REASON_328 trailing")]
    [InlineData("Oops Authorization: token;Bearer== SECRET_REASON_328 trailing")]
    [InlineData("Oops token: token;== SECRET_REASON_328 trailing")]
    [InlineData("Oops token :token;== SECRET_REASON_328 trailing")]
    [InlineData("Oops token =token;==Bearer SECRET_REASON_328 trailing")]
    [InlineData("Oops token :=token;== SECRET_REASON_328 trailing")]
    [InlineData("Oops Authorization: == SECRET_REASON_328 trailing")]
    [InlineData("Oops Authorization: ;== SECRET_REASON_328 trailing")]
    [InlineData("Oops Authorization: ==Bearer SECRET_REASON_328 trailing")]
    [InlineData("Oops Authorization: Bearer== SECRET_REASON_328 trailing")]
    [InlineData("Oops Authorization:token;== SECRET_REASON_328 trailing")]
    // Glued-value counterexamples: the consumed token already holds the
    // credential, so the following benign word must survive (#339).
    [InlineData("Oops Authorization: token==SECRET_REASON_328 trailing")]
    [InlineData("Oops Authorization: Bearer:SECRET_REASON_328 trailing")]
    public void Scrub_GluedSeparatorRun_RedactsOnlyTheValue(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_328", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }

    [Theory]
    // Benign phrases unchanged, including non-sensitive separator runs.
    [InlineData("Token Expired")]
    [InlineData("Key Not Found")]
    [InlineData("Bad Request: missing field")]
    [InlineData("Bad==Request")]
    [InlineData("Bad:=Request")]
    [InlineData("Bad == Request")]
    [InlineData("foo;== bar")]
    [InlineData("Oops foo;==;== bar")]
    [InlineData("Oops Bad;==;== Request")]
    [InlineData("Oops foo;;== bar")]
    public void Scrub_BenignPhrases_AreUnchanged(string reason)
        => Assert.Equal(reason, ReasonPhraseScrubber.Scrub(reason));

    [Fact]
    public async Task Webhook_PlainTextBody_GluedSeparatorRunValue_IsScrubbed()
    {
        // Webhook plain-text fallback shape (#249): a non-JSON body is the
        // description itself, scrubbed before it is surfaced. A glued
        // separator-run credential in that body must not leak either.
        const string webhookUrl = "https://example.com:8443/lights";
        var handler = new RecordingHandler((_, _) => new HttpResponseMessage(
            HttpStatusCode.InternalServerError)
        {
            Content = new StringContent(
                "upstream failed token== SECRET_REASON_328 trailing",
                Encoding.UTF8, "text/plain"),
        });
        var client = new WebhookLightsClient(
            () => Task.FromResult((webhookUrl, (string?)null)), handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.StartsWith("❌", result);
        Assert.Contains("500", result, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_REASON_328", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }
}
