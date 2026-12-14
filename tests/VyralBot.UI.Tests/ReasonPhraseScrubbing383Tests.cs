using System;
using VyralBot.Core.Services.Security;
using VyralBot.Integrations.Lights;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #383 (held follow-up from the PR #375 review): quadruple-encoded
/// "%5C" (backslash) letter forms exceed the scrubber's 4-operation
/// bounded decode budget. A "\uXXXX"-escaped letter whose backslash is
/// percent-encoded needs one decode pass per encoding layer plus the
/// final unicode pass, so the quadruple form ("%2525255CuXXXX") needs
/// five operations in total: the four percent passes of the #307
/// quadruple bound reveal "\uXXXX", and decoding that is a fifth
/// operation. Under PR #375's shared 4-operation budget the lesser
/// forms (plain "\uXXXX", "%5CuXXXX", "%255CuXXXX", "%25255CuXXXX")
/// are recognised while the quadruple form is not, so a sensitive key
/// or auth scheme spelled that way leaks its value
/// ("tok%2525255Cu0065n=...", "Bear%2525255Cu0065r ...") exactly like
/// the lesser forms did before #369/#350. The fix must cover %5C
/// consistently with the #307 quadruple bound — four percent passes
/// plus the unicode pass — with no unbounded decode loop, and
/// quintuple-encoded backslash forms ("%252525255CuXXXX", five
/// percent passes) stay past the accepted-risk bound, pinned
/// unchanged below from the other side.
/// </summary>
public class ReasonPhraseScrubbing383Tests
{
    [Theory]
    // Lesser %5C-u letter forms (controls: already recognised under
    // PR #375's budget; on main, where \u recognition does not exist
    // yet, these leak too and pin the same decode path).
    [InlineData("Oops tok%5Cu0065n=CREDVAL383")]
    [InlineData("Oops tok%255Cu0065n=CREDVAL383")]
    [InlineData("Oops tok%25255Cu0065n=CREDVAL383")]
    [InlineData("Oops Bear%5Cu0065r CREDVAL383")]
    [InlineData("Oops Bear%255Cu0065r CREDVAL383")]
    [InlineData("Oops Bear%25255Cu0065r CREDVAL383")]
    [InlineData("Oops tok\\u0065n=CREDVAL383")]
    // Quadruple-encoded backslash letters in a sensitive key (glued
    // assignment, preceding-run key / leading-run key sites).
    [InlineData("Oops tok%2525255Cu0065n=CREDVAL383")]
    [InlineData("Oops tok%2525255Cu0065n:CREDVAL383")]
    [InlineData("Oops t%2525255Cu006Fken=CREDVAL383")]
    [InlineData("Oops %2525255Cu0074oken=CREDVAL383")]
    [InlineData("Oops api%2525255Cu005Fkey=CREDVAL383")]
    [InlineData("Oops pass%2525255Cu0077ord=CREDVAL383")]
    [InlineData("Oops secr%2525255Cu0065t=CREDVAL383")]
    [InlineData("Oops foo:tok%2525255Cu0065n=CREDVAL383")]
    [InlineData("Oops tok%2525255cu0065n=CREDVAL383")]
    // Quadruple %5C-u key via segment / bare-key-with-separator sites.
    [InlineData("Oops tok%2525255Cu0065n;CREDVAL383")]
    [InlineData("Oops tok%2525255Cu0065n = CREDVAL383")]
    // Quadruple %5C-u key as a bare tail after a separator (spaced value).
    [InlineData("Oops foo:tok%2525255Cu0065n CREDVAL383")]
    [InlineData("Oops foo:%2525255Cu0074oken CREDVAL383")]
    [InlineData("Oops foo:access%2525255Cu005Ftoken CREDVAL383")]
    // Quadruple %5C-u bare key with a plain spaced value: the escaped
    // letter is the deliberate-obfuscation signal (PR #375 gate).
    [InlineData("Oops tok%2525255Cu0065n CREDVAL383")]
    // Quadruple %5C-u letters in an auth scheme (spaced value).
    [InlineData("Oops Bear%2525255Cu0065r CREDVAL383")]
    [InlineData("Oops %2525255Cu0042earer CREDVAL383")]
    [InlineData("Oops B%2525255Cu0061sic CREDVAL383")]
    [InlineData("Oops OA%2525255Cu0075th CREDVAL383")]
    // Quadruple %5C-u scheme as the spaced value of an empty
    // assignment (#205 continuation): its own value must drop too.
    [InlineData("Oops token: Bear%2525255Cu0065r CREDVAL383")]
    [InlineData("Oops Authorization: Bear%2525255Cu0065r CREDVAL383")]
    [InlineData("Oops Authorization: %2525255Cu0042earer CREDVAL383")]
    public void Scrub_QuadrupleBackslashEscapedKeyOrScheme_RedactsValue(string reason)
    {
        var scrubbed = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("CREDVAL383", scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    // Spaced forms keep the trailing benign word.
    [InlineData("Oops Bear%2525255Cu0065r CREDVAL383 trailing")]
    [InlineData("Oops token: Bear%2525255Cu0065r CREDVAL383 trailing")]
    [InlineData("Oops Authorization: Bear%2525255Cu0065r CREDVAL383 trailing")]
    [InlineData("Oops tok%2525255Cu0065n=CREDVAL383 trailing")]
    [InlineData("Oops foo:tok%2525255Cu0065n CREDVAL383 trailing")]
    [InlineData("Oops tok%2525255Cu0065n CREDVAL383 trailing")]
    // Glued-value counterexamples: the value is inside the scheme
    // token, so only that token is dropped and the following benign
    // word must NOT be over-skipped.
    [InlineData("Oops Bear%2525255Cu0065r:CREDVAL383 trailing")]
    [InlineData("Oops Bear%2525255Cu0065r=CREDVAL383 trailing")]
    public void Scrub_QuadrupleBackslashEscapedKeyOrScheme_RedactsOnlyTheValue(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("CREDVAL383", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }

    [Theory]
    // ScrubDescription (lights failure text) delegates to Scrub, so
    // the same quadruple-backslash shapes must not leak there either.
    [InlineData("Oops tok%2525255Cu0065n=CREDVAL383")]
    [InlineData("Oops Bear%2525255Cu0065r CREDVAL383")]
    [InlineData("Oops Authorization: Bear%2525255Cu0065r CREDVAL383")]
    public void ScrubDescription_QuadrupleBackslashEscaped_RedactsValue(string reason)
    {
        var scrubbed = LightsFailureSanitizer.ScrubDescription(reason);
        Assert.DoesNotContain("CREDVAL383", scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    // Benign: bare sensitive word with a literal space stays benign,
    // and words merely containing escaped text are not sensitive
    // keys (decoding is recognition-only, so text is untouched).
    [InlineData("Token Expired")]
    [InlineData("Bad%2525255Cu0065Request")]
    [InlineData("Bad\\u0065Request here")]
    [InlineData("Oops Bad%2525255Cu0065Request trailing")]
    // ACCEPTED RISK (quadruple bound, consistent with #307/#350/#369):
    // quintuple-encoded backslash letters need five percent passes
    // plus the unicode pass, beyond the budget, and pass through
    // untouched even next to a sensitive key / scheme. Pinned from
    // both sides: quadruple forms above redact, quintuple forms
    // here stay unchanged, so extending or shrinking the %5C bound
    // signals in this suite instead of silently changing behaviour.
    [InlineData("Oops tok%252525255Cu0065n=CREDVAL383")]
    [InlineData("Oops Bear%252525255Cu0065r CREDVAL383")]
    [InlineData("Oops %252525255Cu0042earer CREDVAL383")]
    [InlineData("Oops api%252525255Cu005Fkey=CREDVAL383")]
    [InlineData("Oops tok%252525255Cu0065n CREDVAL383")]
    [InlineData("Bad%252525255Cu0065Request")]
    public void Scrub_BenignOrBeyondCapQuintupleBackslashForms_AreUnchanged(string reason)
        => Assert.Equal(reason, ReasonPhraseScrubber.Scrub(reason));
}
