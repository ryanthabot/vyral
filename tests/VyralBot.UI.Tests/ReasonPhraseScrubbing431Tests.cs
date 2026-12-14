using System;
using VyralBot.Core.Services.Security;
using VyralBot.Integrations.Lights;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #431: StripBareUserInfo picks the EARLIEST encoded '@', so an
/// encoded '@' inside the password wins over the real delimiter.
/// Input 'Oops user:%40CREDVAL369@host' (password is '%40CREDVAL369',
/// real delimiter is the trailing '@') returns the suffix after %40:
/// 'Oops CREDVAL369@host' — full password in the scrubbed reason phrase.
/// Same shape with more-encoded @ forms inside the password before the
/// real '@'. The URL form (ScrubUrlTokens/LastEncodedAt) already picks
/// the LAST '@' in the authority; the bare form must mirror that.
/// Benign encoded-@ words with no userinfo colon must stay unchanged.
/// </summary>
public class ReasonPhraseScrubbing431Tests
{
    [Theory]
    // Encoded '@' inside the password, real literal '@' delimiter.
    [InlineData("Oops user:%40CREDVAL431@host")]
    [InlineData("Oops user:%2540CREDVAL431@host")]
    [InlineData("Oops user:%252540CREDVAL431@host")]
    [InlineData("Oops user:%25252540CREDVAL431@host")]
    [InlineData("Oops user:prefix%40CREDVAL431@host")]
    [InlineData("Oops user:prefix%2540CREDVAL431@host")]
    // Encoded '@' inside the password, encoded '@' real delimiter.
    [InlineData("Oops user:%40CREDVAL431%40host")]
    [InlineData("Oops user:%2540CREDVAL431%40host")]
    [InlineData("Oops user:%40CREDVAL431%2540host")]
    [InlineData("Oops user:%252540CREDVAL431%25252540host")]
    [InlineData("Oops user:%25252540CREDVAL431%252540host")]
    public void Scrub_EncodedAtInsidePassword_DoesNotLeakPassword(string reason)
    {
        var scrubbed = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("CREDVAL431", scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Oops user:%40CREDVAL431@host", "host")]
    [InlineData("Oops user:%2540CREDVAL431@host", "host")]
    [InlineData("Oops user:%40CREDVAL431%40host", "host")]
    [InlineData("Oops user:%25252540CREDVAL431%252540host", "host")]
    public void Scrub_EncodedAtInsidePassword_KeepsHost(string reason, string host)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.Contains(host, result);
        Assert.DoesNotContain("CREDVAL431", result, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Oops user:%40CREDVAL431@host trailing")]
    [InlineData("Oops user:%252540CREDVAL431@host trailing")]
    public void Scrub_EncodedAtInsidePassword_RedactsOnlyPassword(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("CREDVAL431", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
        Assert.Contains("host", result);
    }

    [Theory]
    // ScrubDescription shares the helper via Scrub.
    [InlineData("Oops user:%40CREDVAL431@host")]
    [InlineData("Oops user:%2540CREDVAL431@host")]
    [InlineData("Oops user:%252540CREDVAL431@host")]
    [InlineData("Oops user:%25252540CREDVAL431@host")]
    [InlineData("Oops user:%40CREDVAL431%40host")]
    public void ScrubDescription_EncodedAtInsidePassword_DoesNotLeakPassword(string reason)
    {
        var scrubbed = LightsFailureSanitizer.ScrubDescription(reason);
        Assert.DoesNotContain("CREDVAL431", scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    // Controls: encoded '@' as the sole delimiter already redacts.
    [InlineData("Oops user:CREDVAL431%40host")]
    [InlineData("Oops user:CREDVAL431%2540host")]
    [InlineData("Oops user:CREDVAL431@host")]
    public void Scrub_EncodedAtSoleDelimiter_RedactsPassword(string reason)
    {
        var scrubbed = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("CREDVAL431", scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    // Benign encoded-@ words with no userinfo colon stay unchanged.
    [InlineData("Bad%40Request")]
    [InlineData("Oops Bad%40Request")]
    [InlineData("Oops meet%40noon")]
    [InlineData("Oops user%40host")]
    [InlineData("Oops user%2540host")]
    public void Scrub_BenignEncodedAtWithoutColon_IsUnchanged(string reason)
        => Assert.Equal(reason, ReasonPhraseScrubber.Scrub(reason));
}
