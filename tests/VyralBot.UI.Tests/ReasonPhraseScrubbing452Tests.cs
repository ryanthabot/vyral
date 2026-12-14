using System;
using VyralBot.Core.Services.Security;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #452 (follow-up from the independent review of #445/#432, low
/// severity): the junk-segment rule added for #432 treats a PLAIN glued
/// segment after a bare-sensitive-tail segment as benign junk, so the
/// bare tail arms its spaced-value skip through it — and a benign
/// following word is dropped even though the glued segment could be
/// the credential value carried inside the token
/// ("foo:access_token;hunter2 trailing" drops "trailing").
///
/// Decision (recorded in the PR): pin this as the accepted-risk bound,
/// mirroring the #307/#370 bound pins. A plain glued segment is
/// structurally indistinguishable from attacker-inserted junk hiding a
/// spaced credential ("foo:access_token;bar SECRET_X", #432): any
/// glued-segment shape rule (digit-containing, length, dictionary
/// word) is evadable by the hostile server that controls the phrase,
/// and narrowing junk to value-less segments only would reopen the
/// #432 leak. The scrubber fails closed: the glued segment and the
/// following word are both dropped, at the cost of one benign word in
/// an already-scrubbed error/log line. Both sides are pinned below —
/// the same glued segment drops a benign following word AND redacts a
/// spaced secret following it — so tightening or loosening the bound
/// signals here instead of silently changing security behaviour.
/// Started as the reproduction probe for #452 (the over-skip cases
/// failed against the benign-word expectation before the pin).
/// </summary>
public class ReasonPhraseScrubbing452Tests
{
    [Theory]
    // Exact shape named in #452: a plain glued segment ("hunter2")
    // after the bare-sensitive-tail segment is junk, so the following
    // benign word is dropped fail-closed (the pinned bound).
    [InlineData("Oops foo:access_token;hunter2 trailing")]
    [InlineData("Oops foo:access_token;hunter2 expired")]
    // Same plain-glued-segment shape with other delimiters / plain words.
    [InlineData("Oops foo:access_token;bar trailing")]
    [InlineData("Oops foo:access_token&hunter2 trailing")]
    [InlineData("Oops foo:access_token;bar;baz trailing")]
    // Consumed-token re-arm site (#432 ExpectsSpacedValueAfterConsumedToken
    // shares the same junk-segment scan): a consumed
    // "foo:access_token;hunter2" token chains the skip fail-closed
    // onto the following word the same way.
    [InlineData("Oops Authorization: foo:access_token;hunter2 trailing")]
    [InlineData("Oops token :foo:access_token;hunter2 trailing")]
    public void Scrub_PlainGluedSegmentAfterBareTail_PinsJunkOverSkipBound(string reason)
    {
        // Pinned bound (#452): credential token (incl. the plain glued
        // segment) and the following word are dropped; preceding
        // benign text survives.
        Assert.Equal("Oops", ReasonPhraseScrubber.Scrub(reason));
    }

    [Theory]
    // Other side of the same bound: with a spaced secret after the
    // plain glued segment, the secret is redacted and the benign word
    // after it survives (#432 acceptance). The glued segment alone
    // cannot distinguish these two shapes — that indistinguishability
    // is exactly the pinned bound.
    [InlineData("Oops foo:access_token;hunter2 SECRET_REASON_452 trailing")]
    [InlineData("Oops foo:access_token;bar SECRET_REASON_452 trailing")]
    [InlineData("Oops foo:access_token;bar;baz SECRET_REASON_452 trailing")]
    [InlineData("Oops foo:access_token&bar SECRET_REASON_452 trailing")]
    // Value-less junk (empty-value assignment segment) is junk under
    // every reading: it carries no glued value, secret still redacted.
    [InlineData("Oops foo:access_token;bar: SECRET_REASON_452 trailing")]
    public void Scrub_PlainGluedSegmentAfterBareTail_StillRedactsSpacedSecret(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_452", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }

    [Theory]
    // Glued-value counterexamples stay pinned alongside the bound so
    // any future tightening does not over-skip them: a glued value
    // inside the token never arms the skip onto the following benign
    // word (a sensitive-named glued segment is a value, not junk —
    // its key is sensitive, so IsBenignJunkSegment is false).
    [InlineData("Oops Authorization: Bearer:SECRET_REASON_452 trailing")]
    [InlineData("Oops foo:access_token;SECRET_REASON_452 trailing")]
    public void Scrub_GluedValue_NeverOverSkips(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.Equal("Oops trailing", result);
        Assert.DoesNotContain("SECRET_REASON_452", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Scrub_AssignmentBearingFollowingSegment_KeepsBenignWord()
    {
        // Assignment-bearing following segment is not junk either (#432 guard).
        Assert.Equal("Oops expired", ReasonPhraseScrubber.Scrub("Oops foo:access_token;bar=baz expired"));
    }
}
