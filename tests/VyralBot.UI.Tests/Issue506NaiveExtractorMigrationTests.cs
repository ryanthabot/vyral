using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #506 — regression coverage for migrating the remaining naive
/// local extractors (<c>PerMessageChatLoggingTests.ExtractMethodBlock</c>,
/// <c>TwitchIrcSendFailure458Tests.ExtractBody</c>, and the other
/// brace-counting / slice-to-next-member helpers found by the same grep)
/// to the shared string/comment/char-aware <see cref="SourcePin"/>.
///
/// These are the exact synthetic shapes the naive helpers mis-extracted
/// (reproduced before the migration): a close brace in a string literal
/// truncating a body, slice-to-next-signature truncating at signature
/// text inside a string, and a slice attributing an intervening member's
/// <c>catch</c> to the preceding method. Against SourcePin they pass;
/// each is the mutation-sensitive counterpart of a migrated pin.
/// </summary>
public class Issue506NaiveExtractorMigrationTests
{
    [Fact]
    public void CloseBraceInString_DoesNotTruncateBodyBeforeLogInformation()
    {
        var source = """
            void OnMessageReceived(object s, object e)
            {
                var marker = "}";
                Logger.LogInformation("per message");
            }
            void NextMethod() { }
            """;

        var block = SourcePin.ExtractMethodBody(source, "void OnMessageReceived");

        Assert.Contains("LogInformation(", block);
    }

    [Fact]
    public void OpenBraceInString_DoesNotOverrunIntoNextMethod()
    {
        var source = """
            void OnMessageReceived(object s, object e)
            {
                var marker = "{";
                Logger.LogInformation("in handler");
            }
            void NextMethod() { Logger.LogInformation("in next"); }
            """;

        var block = SourcePin.ExtractMethodBody(source, "void OnMessageReceived");

        Assert.Contains("in handler", block);
        Assert.DoesNotContain("in next", block);
    }

    [Fact]
    public void SignatureTextInString_DoesNotTruncateBody()
    {
        var source = """
            public async Task SendMessageAsync(string message)
            {
                var marker = "private async Task KeepAliveAsync";
                throw new InvalidOperationException("Failed to send message to Twitch chat.", ex);
            }
            private async Task KeepAliveAsync() { }
            """;

        var body = SourcePin.ExtractMethodBody(source, "public async Task SendMessageAsync");

        Assert.Contains("Failed to send message to Twitch chat.", body);
    }

    [Fact]
    public void InterveningMemberCatch_IsNotAttributedToPrecedingMethod()
    {
        var source = """
            private async Task SendRawAsync(string line)
            {
                throw new InvalidOperationException("Not connected to Twitch IRC.");
            }
            private void InterveningHelper()
            {
                try { }
                catch (Exception) { }
            }
            private async Task SendRawBestEffortAsync(string line) { }
            """;

        var raw = SourcePin.ExtractMethodBody(source, "private async Task SendRawAsync");

        Assert.DoesNotContain("catch", raw);
    }
}
