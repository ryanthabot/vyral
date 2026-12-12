using System;
using VyralBot.Core.Services.Security;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #205 (follow-up to the #202 review): a spaced auth-scheme value
/// after an empty sensitive assignment leaked the final value —
/// "Authorization: Bearer &lt;value&gt;" and "token: Bearer &lt;value&gt;".
/// The assignment token consumed "Bearer" as its (empty) value and
/// stopped, leaving the real credential token in the scrubbed phrase.
/// </summary>
public class ReasonPhraseScrubbing205Tests
{
    [Theory]
    [InlineData("Oops Authorization: Bearer SECRET_REASON_205")]
    [InlineData("Oops token: Bearer SECRET_REASON_205")]
    [InlineData("Oops Authorization: Basic SECRET_REASON_205")]
    [InlineData("Oops token: bearer SECRET_REASON_205")]
    [InlineData("Oops token = Bearer SECRET_REASON_205")]
    [InlineData("Oops Authorization: Bearer: SECRET_REASON_205")]
    [InlineData("Oops Authorization:Bearer: SECRET_REASON_205")]
    [InlineData("Oops token :Bearer SECRET_REASON_205")]
    public void Scrub_SpacedAuthSchemeValue_AfterEmptyAssignment_IsRedacted(string reason)
        => Assert.DoesNotContain("SECRET_REASON_205", ReasonPhraseScrubber.Scrub(reason), StringComparison.OrdinalIgnoreCase);

    [Theory]
    [InlineData("Authorization: Bearer SECRET_REASON_205 trailing")]
    [InlineData("token: Bearer SECRET_REASON_205 trailing")]
    public void Scrub_SpacedAuthSchemeValue_RedactsOnlyTheValue(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_205", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }
}
