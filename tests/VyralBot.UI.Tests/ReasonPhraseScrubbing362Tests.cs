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
/// Issue #362 (follow-ups from PR #360 / #344 review): (1) a sensitive
/// bare tail immediately after a separator run ("foo==access_token
/// &lt;value&gt;") still leaks its spaced value, and (2) contains-based
/// sensitive-key matching over-scrubs tokenizer-like benign stems
/// ("foo:tokenizer failed", "auth-tokenize=…"). Started as the
/// reproduction probe for #362 — the run-adjacent and tokenizer-like
/// cases fail before the fix; glued-value counterexamples, trailing
/// benign words, and benign phrases must stay correct either way.
/// Note: this worktree is based on main, where PR #360 (#344 compound
/// bare tails) is not yet merged, so the plain compound bare-tail
/// shapes below also fail here and must pass in the final state.
/// </summary>
public class ReasonPhraseScrubbing362Tests
{
    [Theory]
    // Item 1: sensitive tail immediately after a separator run (no
    // space), value spaced in the following token.
    [InlineData("Oops foo==access_token SECRET_REASON_362")]
    [InlineData("Oops foo:=access_token SECRET_REASON_362")]
    [InlineData("Oops foo::access_token SECRET_REASON_362")]
    [InlineData("Oops foo:==access_token SECRET_REASON_362")]
    [InlineData("Oops foo%3D%3Daccess_token SECRET_REASON_362")]
    [InlineData("Oops foo%253D%253Daccess_token SECRET_REASON_362")]
    [InlineData("Oops foo==client_secret SECRET_REASON_362")]
    [InlineData("Oops foo==api_key SECRET_REASON_362")]
    [InlineData("Oops foo==accessToken SECRET_REASON_362")]
    [InlineData("Oops foo==accesstoken SECRET_REASON_362")]
    [InlineData("Oops foo==token SECRET_REASON_362")]
    [InlineData("Oops foo==auth_token SECRET_REASON_362")]
    [InlineData("Oops foo==access%5Ftoken SECRET_REASON_362")]
    [InlineData("Oops foo==Bearer SECRET_REASON_362")]
    [InlineData("Oops foo;==access_token SECRET_REASON_362")]
    [InlineData("Oops token;==access_token SECRET_REASON_362")]
    // Item 1, single-separator compound bare tails (#344 semantics,
    // preserved; also leaking on this base where #344 is unmerged).
    [InlineData("Oops foo:access_token SECRET_REASON_362")]
    [InlineData("Oops foo:password_hint SECRET_REASON_362")]
    [InlineData("Oops foo:accessToken SECRET_REASON_362")]
    public void Scrub_RunAdjacentBareTail_RedactsSecret(string reason)
    {
        var scrubbed = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_362", scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    // Only the credential value is dropped; trailing benign words
    // survive — including the #328 glued-value counterexamples where
    // the token already holds the value.
    [InlineData("Oops foo==access_token SECRET_REASON_362 trailing")]
    [InlineData("Oops foo;==access_token SECRET_REASON_362 trailing")]
    [InlineData("Oops foo:access_token SECRET_REASON_362 trailing")]
    [InlineData("Oops token;==SECRET_REASON_362 trailing")]
    [InlineData("Oops token==SECRET_REASON_362 trailing")]
    [InlineData("Oops Bearer:SECRET_REASON_362 trailing")]
    // Empty-assignment / spaced-key continuations of a run-adjacent
    // bare tail (#339 sites): the consumed token still expects its
    // own spaced value, so the skip continues through it.
    [InlineData("Oops Authorization: foo==access_token SECRET_REASON_362 trailing")]
    [InlineData("Oops token :foo==access_token SECRET_REASON_362 trailing")]
    // Boundary-aware assignment / bare-key counterparts at the other
    // recognition sites (preceding-run key, multi-segment bare key).
    [InlineData("Oops access_token=SECRET_REASON_362 trailing")]
    [InlineData("Oops accesstoken=SECRET_REASON_362 trailing")]
    [InlineData("Oops access_token;SECRET_REASON_362 trailing")]
    [InlineData("Oops foo;password_hint SECRET_REASON_362 trailing")]
    [InlineData("Oops token;access_token SECRET_REASON_362 trailing")]
    [InlineData("Oops access_token : SECRET_REASON_362 trailing")]
    public void Scrub_RunAdjacentBareTail_RedactsOnlyTheValue(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_362", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }

    [Theory]
    // Item 2: tokenizer-like benign stems must not trigger scrubbing.
    // Pinned both ways against access_token (sensitive, above):
    // "tokenizer"/"auth-tokenize" contain "token" only as a stem
    // prefix with no word/segment boundary after it, and "auth" in
    // "auth-tokenize" is not the whole key name.
    [InlineData("Oops foo:tokenizer failed")]
    [InlineData("Oops foo:auth-tokenize failed")]
    [InlineData("Oops tokenizer failed")]
    [InlineData("Oops auth-tokenize failed")]
    [InlineData("Oops tokenizer: failed")]
    [InlineData("Oops tokenizer=failedvalue trailing")]
    [InlineData("Oops auth-tokenize=failedvalue trailing")]
    [InlineData("Oops secretary=failedvalue trailing")]
    [InlineData("Oops foo==tokenizer failed")]
    [InlineData("Oops tokenizer;failedvalue trailing")]
    [InlineData("Oops tokenizer.\"foo\"=failedvalue trailing")]
    [InlineData("Oops tokenizer : failed")]
    [InlineData("Token Expired")]
    [InlineData("Bad Request: missing field")]
    public void Scrub_TokenizerLikeBenignPhrases_AreUnchanged(string reason)
        => Assert.Equal(reason, ReasonPhraseScrubber.Scrub(reason));

    [Fact]
    public async Task Webhook_PlainTextBody_RunAdjacentBareTail_IsScrubbed()
    {
        // Webhook plain-text fallback shape (#249): a non-JSON body is
        // the description itself, scrubbed before it is surfaced. A
        // run-adjacent compound bare-tail credential in that body
        // must not leak either.
        const string webhookUrl = "https://example.com:8443/lights";
        var handler = new RecordingHandler((_, _) => new HttpResponseMessage(
            HttpStatusCode.InternalServerError)
        {
            Content = new StringContent(
                "upstream failed foo==access_token SECRET_REASON_362 trailing",
                Encoding.UTF8, "text/plain"),
        });
        var client = new WebhookLightsClient(
            () => Task.FromResult((webhookUrl, (string?)null)), handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.StartsWith("❌", result);
        Assert.Contains("500", result, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_REASON_362", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }
}
