using System;
using VyralBot.Core.Services.Security;
using VyralBot.Integrations.Lights;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #369: three remaining evasion classes beyond the quadruple
/// percent-decode bound (#354/#307) — (1) Unicode whitespace (\u00A0,
/// \u2003, \u202F, and percent-encoded UTF-8 %C2%A0) is not a token
/// separator in <c>ScrubBareCredentials</c> (ASCII space only), so
/// glued scheme/key + value survives verbatim; (2) the ?/# delimiter
/// search only matches single-encoded %3F/%23 and encoded '@' (%40…)
/// never acts as the userinfo delimiter, so multi-encoded forms leak;
/// (3) literal \uXXXX escapes are unrecognised for separators
/// (= : ; space) and for letters inside bare keys/schemes.
/// Recognition-only and bounded like the existing decode ladder:
/// quintuple encoding stays past the accepted-risk bound.
/// </summary>
public class ReasonPhraseScrubbing369Tests
{
    [Theory]
    // (1) Unicode whitespace glued inside one ASCII token.
    [InlineData("Oops Bearer\u00A0CREDVAL369")]
    [InlineData("Oops Bearer\u2003CREDVAL369")]
    [InlineData("Oops Bearer\u202FCREDVAL369")]
    [InlineData("Oops Bearer\u3000CREDVAL369")]
    [InlineData("Oops token\u2003CREDVAL369")]
    // Percent-encoded UTF-8 NBSP.
    [InlineData("Oops Bearer%C2%A0CREDVAL369")]
    [InlineData("Oops Bearer%c2%a0CREDVAL369")]
    [InlineData("Oops token%C2%A0CREDVAL369")]
    [InlineData("Oops Bearer %C2%A0 CREDVAL369")]
    [InlineData("Oops Bearer%25C2%25A0CREDVAL369")]
    [InlineData("Oops Bearer%252525C2%252525A0CREDVAL369")]
    [InlineData("Oops Bearer \u2003 CREDVAL369")]
    [InlineData("Oops token \u2003 CREDVAL369")]
    [InlineData("Oops Bearer \u00A0 CREDVAL369")]
    public void Scrub_UnicodeWhitespaceCredential_RedactsValue(string reason)
    {
        var scrubbed = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("CREDVAL369", scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Oops Bearer\u00A0CREDVAL369 trailing")]
    [InlineData("Oops token\u2003CREDVAL369 trailing")]
    [InlineData("Oops Bearer%C2%A0CREDVAL369 trailing")]
    public void Scrub_UnicodeWhitespaceCredential_RedactsOnlyTheValue(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("CREDVAL369", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }

    [Theory]
    // Benign unicode-space phrases between non-sensitive words are
    // normalised to single ASCII spaces, words not dropped.
    [InlineData("Bad\u00A0Request", "Bad Request")]
    [InlineData("Not\u2003Found", "Not Found")]
    [InlineData("Bad Request: missing field", "Bad Request: missing field")]
    [InlineData("Token Expired", "Token Expired")]
    [InlineData("Token\u00A0Expired", "Token Expired")]
    public void Scrub_BenignUnicodeWhitespacePhrase_IsNormalisedNotDropped(string reason, string expected)
        => Assert.Equal(expected, ReasonPhraseScrubber.Scrub(reason));

    [Theory]
    // (2) Multi-encoded ?/# delimiters in URL tokens and bare text.
    [InlineData("Oops https://example.com/path%253FSECRET369")]
    [InlineData("Oops https://example.com/path%25253FSECRET369")]
    [InlineData("Oops https://example.com/path%2525253FSECRET369")]
    [InlineData("Oops https://example.com/path%2523SECRET369")]
    [InlineData("Oops https://example.com/path%252523SECRET369")]
    [InlineData("Oops https://example.com/path%25252523SECRET369")]
    [InlineData("Oops something%253FSECRET369")]
    [InlineData("Oops something%25252523SECRET369")]
    // Encoded '@' as userinfo delimiter (single..quadruple).
    [InlineData("Oops https://user:CREDVAL369%40example.com/path")]
    [InlineData("Oops https://user:CREDVAL369%2540example.com/path")]
    [InlineData("Oops https://user:CREDVAL369%252540example.com/path")]
    [InlineData("Oops https://user:CREDVAL369%25252540example.com/path")]
    [InlineData("Oops user:CREDVAL369%40host")]
    [InlineData("Oops user:CREDVAL369%2540host")]
    [InlineData("Oops user:CREDVAL369%25252540host")]
    [InlineData("Oops user%2525253ACREDVAL369%40host")]
    public void Scrub_MultiEncodedDelimiter_RedactsAfterDelimiter(string reason)
    {
        var scrubbed = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET369", scrubbed, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CREDVAL369", scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Oops https://user:CREDVAL369%40example.com/path", "example.com")]
    [InlineData("Oops user:CREDVAL369%40host", "host")]
    public void Scrub_EncodedAt_KeepsHost(string reason, string host)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.Contains(host, result);
        Assert.DoesNotContain("CREDVAL369", result, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    // #423 item 2: ScrubDescription %40 pins. Bare forms keep the host
    // exactly like Scrub (the scrubbed token carries no '/' or '\\',
    // so the LightsFailureSanitizer token filter keeps it) — pinned
    // here because the ScrubDescription theory below previously had
    // no %40 forms at all.
    [InlineData("Oops user:CREDVAL369%40host", "host")]
    [InlineData("Oops user:CREDVAL369%2540host", "host")]
    [InlineData("Oops user:CREDVAL369%25252540host", "host")]
    [InlineData("Oops user%2525253ACREDVAL369%40host", "host")]
    public void ScrubDescription_EncodedAtBare_KeepsHostWithoutLeak(string reason, string host)
    {
        var result = LightsFailureSanitizer.ScrubDescription(reason);
        Assert.Contains(host, result);
        Assert.DoesNotContain("CREDVAL369", result, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    // #423 item 2 divergence, pinned explicitly: Scrub keeps the host
    // after %40, but ScrubDescription drops any token containing
    // "://" or '/' whole (LightsFailureSanitizer token filter), so a
    // URL-form %40 credential loses its host along with the token.
    // Safe direction (nothing leaks; host loss only) — pinned so a
    // future token-filter change cannot silently flip either way.
    [InlineData("Oops https://user:CREDVAL369%40example.com/path")]
    [InlineData("Oops https://user:CREDVAL369%2540example.com/path")]
    [InlineData("Oops https://user:CREDVAL369%252540example.com/path")]
    [InlineData("Oops https://user:CREDVAL369%25252540example.com/path")]
    public void ScrubDescription_EncodedAtUrl_DropsTokenWholeWithoutLeak(string reason)
    {
        var result = LightsFailureSanitizer.ScrubDescription(reason);
        Assert.DoesNotContain("CREDVAL369", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("example.com", result, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    // (3) \uXXXX separator escapes (either hex case, %5C variant).
    [InlineData("Oops token\\u003DCREDVAL369")]
    [InlineData("Oops token\\u003dCREDVAL369")]
    [InlineData("Oops token\\u003ACREDVAL369")]
    [InlineData("Oops token\\u003aCREDVAL369")]
    [InlineData("Oops token\\u003BCREDVAL369")]
    [InlineData("Oops Bearer\\u0020CREDVAL369")]
    [InlineData("Oops Basic\\u0020CREDVAL369")]
    [InlineData("Oops Authorization\\u003ABearer\\u0020CREDVAL369")]
    [InlineData("Oops token%5Cu003DCREDVAL369")]
    [InlineData("Oops token%5cu003dCREDVAL369")]
    [InlineData("Oops token \\u003D CREDVAL369")]
    [InlineData("Oops token \\u003DCREDVAL369")]
    [InlineData("Oops Bearer \\u0020 CREDVAL369")]
    [InlineData("Oops token\\u0020CREDVAL369")]
    [InlineData("Oops token\\u002CCREDVAL369")]
    [InlineData("Oops token\\u0026CREDVAL369")]
    [InlineData("Oops token\\U003DCREDVAL369")]
    [InlineData("Oops token%5CU003DCREDVAL369")]
    [InlineData("Oops token%255Cu003DCREDVAL369")]
    [InlineData("Oops token%2525255Cu003DCREDVAL369")]
    [InlineData("Oops Bearer%5Cu0020CREDVAL369")]
    [InlineData("Oops token%5Cu003BCREDVAL369")]
    [InlineData("Oops Authorization\\u003ABearer CREDVAL369")]
    [InlineData("Oops token \\u003D\\u003D CREDVAL369")]
    [InlineData("Oops Authorization: token\\u003D CREDVAL369")]
    public void Scrub_UnicodeEscapeSeparator_RedactsValue(string reason)
    {
        var scrubbed = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("CREDVAL369", scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Oops token\\u003DCREDVAL369 trailing")]
    [InlineData("Oops Bearer\\u0020CREDVAL369 trailing")]
    // Glued-value counterexample: following benign word must survive.
    [InlineData("Oops Bearer\\u003ACREDVAL369 trailing")]
    public void Scrub_UnicodeEscapeSeparator_RedactsOnlyTheValue(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("CREDVAL369", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }

    [Theory]
    // (3) \uXXXX-escaped letters in bare/spaced keys and schemes.
    [InlineData("Oops Bear\\u0065r CREDVAL369")]
    [InlineData("Oops tok\\u0065n CREDVAL369")]
    [InlineData("Oops foo:\\u0074oken CREDVAL369")]
    [InlineData("Oops Bear%5Cu0065r CREDVAL369")]
    [InlineData("Oops token: Bear\\u0065r CREDVAL369")]
    [InlineData("Oops Authorization: Bear\\u0065r CREDVAL369")]
    [InlineData("Oops tok\\u0065n=CREDVAL369")]
    [InlineData("Oops pass\\u0077ord=CREDVAL369")]
    [InlineData("Oops api\\u005Fkey=CREDVAL369")]
    [InlineData("Oops \\u0042earer CREDVAL369")]
    [InlineData("Oops Bear\\U0065r CREDVAL369")]
    [InlineData("Oops foo:tok\\u0065n CREDVAL369")]
    [InlineData("Oops token :Bear\\u0065r CREDVAL369")]
    [InlineData("Oops foo:access\\u005Ftoken CREDVAL369")]
    public void Scrub_UnicodeEscapeLettersSpaced_RedactsFollowingValue(string reason)
    {
        var scrubbed = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("CREDVAL369", scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Oops Bear\\u0065r CREDVAL369 trailing")]
    [InlineData("Oops tok\\u0065n CREDVAL369 trailing")]
    [InlineData("Oops foo:\\u0074oken CREDVAL369 trailing")]
    // Glued-value counterexamples keep the following benign word.
    [InlineData("Oops Bear\\u0065r:CREDVAL369 trailing")]
    public void Scrub_UnicodeEscapeLettersSpaced_RedactsOnlyTheValue(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("CREDVAL369", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }

    [Theory]
    // ScrubDescription delegates to Scrub.
    [InlineData("Oops Bearer\u00A0CREDVAL369")]
    [InlineData("Oops Bearer%C2%A0CREDVAL369")]
    [InlineData("Oops https://example.com/path%253FSECRET369")]
    [InlineData("Oops token\\u003DCREDVAL369")]
    [InlineData("Oops token\\u003D CREDVAL369")]
    [InlineData("Oops Bearer\\u0020 CREDVAL369")]
    [InlineData("Oops Bearer \\u003D CREDVAL369")]
    [InlineData("Oops Bear\\u0065r CREDVAL369")]
    [InlineData("Oops tok\\u0065n CREDVAL369")]
    [InlineData("Oops foo:\\u0074oken CREDVAL369")]
    public void ScrubDescription_EvasionShapes_RedactValue(string reason)
    {
        var scrubbed = LightsFailureSanitizer.ScrubDescription(reason);
        Assert.DoesNotContain("CREDVAL369", scrubbed, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SECRET369", scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    // Benign \u text between non-sensitive words stays untouched.
    [InlineData("Bad\\u003DRequest")]
    [InlineData("Bad\\u0020Request")]
    [InlineData("Bad\\u0065Request here")]
    [InlineData("Bad%40Request")]
    // ACCEPTED RISK (quadruple bound): quintuple-encoded delimiters
    // and quintuple percent-encoded backslash stay untouched.
    [InlineData("Oops https://example.com/path%252525253FSECRET369")]
    [InlineData("Oops user:CREDVAL369%2525252540host")]
    [InlineData("Oops token%252525255Cu003DCREDVAL369")]
    public void Scrub_BenignOrBeyondCap369Forms_AreUnchanged(string reason)
        => Assert.Equal(reason, ReasonPhraseScrubber.Scrub(reason));
}
