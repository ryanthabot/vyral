using VyralBot.Integrations.Restream;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #446: RestreamArgumentBuilder.Escape emitted an argument containing
/// a double-quote but no whitespace verbatim (e.g. a stream key
/// <c>abc"def</c>). CommandLineToArgvW treats that bare quote as opening a
/// quoted section, corrupting FFmpeg argv. Escape must quote when the
/// argument contains a double-quote, with canonical backslash handling
/// (2n+1 backslashes before an interior quote, 2n before the closing quote).
/// </summary>
public class Issue446RestreamEscapeQuoteTests
{
    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("", "\"\"")]
    [InlineData("a b", "\"a b\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    // Bare quote, no whitespace: must be quoted (the #446 bug).
    [InlineData("abc\"def", "\"abc\\\"def\"")]
    [InlineData("\"", "\"\\\"\"")]
    [InlineData("rtmp://host/app/abc\"def", "\"rtmp://host/app/abc\\\"def\"")]
    // Backslash immediately before an interior quote: 2n+1 backslashes.
    [InlineData("a\\\"b", "\"a\\\\\\\"b\"")]
    // Trailing backslash before the closing quote: doubled.
    [InlineData("a b\\", "\"a b\\\\\"")]
    [InlineData("a\"b\\", "\"a\\\"b\\\\\"")]
    // Trailing backslash with no space/quote stays unwrapped (no quote to escape).
    [InlineData("abc\\", "abc\\")]
    public void Escape_QuotesBareQuotesAndHandlesBackslashRuns(string argument, string expected)
    {
        Assert.Equal(expected, RestreamArgumentBuilder.Escape(argument));
    }

    [Fact]
    public void BuildCommandLine_StreamKeyWithBareQuote_IsQuotedNotRaw()
    {
        var source = new RestreamSourceConfig(RestreamOperationMode.SinglePC, 1935, "vyral");
        var destination = new RestreamDestination(
            Id: "d1",
            Name: "Twitch",
            Platform: "Twitch",
            ServerUrl: "rtmp://live.twitch.tv/app",
            StreamKey: "abc\"def",
            Resolution: RestreamResolution.Source,
            VideoBitrateKbps: 4000,
            EncoderPreset: "veryfast",
            AudioMode: RestreamAudioMode.Copy,
            Enabled: true);

        var commandLine = RestreamArgumentBuilder.BuildCommandLine(source, new[] { destination });

        // The publish URL is the final argument and must appear quoted, not raw.
        Assert.EndsWith("\"rtmp://live.twitch.tv/app/abc\\\"def\"", commandLine);
    }
}
