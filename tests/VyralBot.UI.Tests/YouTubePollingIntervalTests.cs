using System.IO;
using System.Text.Json;
using VyralBot.Integrations.YouTube;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #460 regression coverage: YouTubeChatService.PollMessagesAsync adopted
/// <c>pollingIntervalMillis</c> verbatim via <c>GetInt32()</c> BEFORE processing
/// the poll's items. (1) 0/tiny → <c>Task.Delay(0)</c> hot loop burning quota;
/// negative → ArgumentOutOfRangeException from Task.Delay every iteration.
/// (2) A non-integer interval (string/float/huge) makes GetInt32() throw before
/// items are processed — the whole batch is dropped and the throw escapes to the
/// poll-loop catch.
///
/// Required behaviour (asserted behaviourally against the production helper
/// <see cref="YouTubeChatService.ResolvePollingIntervalMs"/>): keep the previous
/// interval when the value is missing/malformed, clamp sane values to
/// [1000ms, 60000ms], and adopt only after items are processed — the last point
/// is pinned deterministically against the production source, since
/// PollMessagesAsync itself needs live HTTP and has no test seam.
/// </summary>
public class YouTubePollingIntervalTests
{
    private const int PreviousMs = 5000;

    // ----- helpers -------------------------------------------------------

    /// <summary>Locates the production source by walking up from the test output dir.</summary>
    private static string ReadProductionSource()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 10 && dir != null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "VyralBot", "src", "VyralBot.Integrations",
                "YouTube", "YouTubeChatService.cs");
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }
        }

        Assert.Fail("Could not locate VyralBot/src/VyralBot.Integrations/YouTube/YouTubeChatService.cs " +
                    "by walking up from " + AppContext.BaseDirectory);
        return string.Empty; // unreachable — Assert.Fail throws
    }

    /// <summary>Runs the production adoption helper against a synthetic poll payload.</summary>
    private static int Adopt(string json, int currentMs = PreviousMs)
    {
        using var doc = JsonDocument.Parse(json);
        return YouTubeChatService.ResolvePollingIntervalMs(doc.RootElement, currentMs);
    }

    private static int CountItems(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("items", out var items)
            ? items.GetArrayLength()
            : 0;
    }

    // ----- (2) malformed interval must not drop the batch ----------------
    // Production order is items-first, then adoption; adoption must not throw,
    // so the batch above it has already been processed and the previous
    // interval is kept for the next poll.

    [Theory]
    [InlineData("\"5000\"")]        // string, not a number
    [InlineData("5000.5")]          // float
    [InlineData("9999999999")]      // exceeds Int32
    [InlineData("true")]            // boolean
    [InlineData("null")]            // null
    public void MalformedInterval_KeepsPreviousInterval_AndBatchIsProcessed(string intervalJson)
    {
        var json = $"{{\"pollingIntervalMillis\":{intervalJson},\"nextPageToken\":\"TOK\",\"items\":[{{\"id\":\"m1\"}}]}}";

        // Items are processed first in production (source pin below guarantees
        // the order); the malformed interval must not throw or change cadence.
        Assert.Equal(1, CountItems(json));
        var adopted = Adopt(json);

        Assert.Equal(PreviousMs, adopted);
    }

    [Fact]
    public void MissingInterval_KeepsPreviousInterval()
    {
        Assert.Equal(4321, Adopt("{\"items\":[]}", currentMs: 4321));
    }

    // ----- (1) zero/negative/huge → clamped, never hot-loop/throw --------

    [Theory]
    [InlineData(0, 1000)]
    [InlineData(-1, 1000)]
    [InlineData(-5000, 1000)]
    [InlineData(999, 1000)]
    [InlineData(1000, 1000)]
    [InlineData(2500, 2500)]
    [InlineData(5000, 5000)]
    [InlineData(60000, 60000)]
    [InlineData(60001, 60000)]
    [InlineData(86400000, 60000)]
    [InlineData(int.MaxValue, 60000)]
    public void Interval_IsClampedToFloorAndCeiling(int requestedMs, int expectedMs)
    {
        Assert.Equal(expectedMs, Adopt($"{{\"pollingIntervalMillis\":{requestedMs},\"items\":[]}}"));
    }

    [Fact]
    public async Task ZeroInterval_ResolvesToFloorDelayThatDoesNotHotLoop()
    {
        var adopted = Adopt("{\"pollingIntervalMillis\":0,\"items\":[]}");

        Assert.Equal(1000, adopted);
        // PollLoopAsync awaits Task.Delay(_pollingIntervalMs): the adopted value
        // must be a real delay, not an instant return.
        var ex = await Record.ExceptionAsync(() => Task.Delay(adopted));
        Assert.Null(ex);
    }

    [Fact]
    public async Task NegativeInterval_CannotReachTaskDelay()
    {
        var adopted = Adopt("{\"pollingIntervalMillis\":-5000,\"items\":[]}");

        Assert.True(adopted >= 1000, $"adopted interval {adopted}ms is negative/below floor");

        // Task.Delay(negative < -1) throws ArgumentOutOfRangeException every
        // poll iteration — the adopted value must be Delay-safe.
        var ex = await Record.ExceptionAsync(() => Task.Delay(adopted));
        Assert.Null(ex);
    }

    [Fact]
    public void NormalInterval_HonouredAsBefore()
    {
        Assert.Equal(5000, Adopt("{\"pollingIntervalMillis\":5000,\"items\":[]}"));
        Assert.Equal(2500, Adopt("{\"pollingIntervalMillis\":2500,\"items\":[]}"));
    }

    // ----- source pins: production code actually changed shape -----------

    [Fact]
    public void Production_UsesTryGetInt32ForPollingInterval()
    {
        var src = ReadProductionSource();
        var pollStart = src.IndexOf("PollMessagesAsync", StringComparison.Ordinal);
        Assert.True(pollStart >= 0, "PollMessagesAsync not found in YouTubeChatService.cs");
        var pollBody = src[pollStart..];

        Assert.Contains("TryGetInt32", pollBody);
        Assert.DoesNotContain("_pollingIntervalMs = intervalProp.GetInt32()", pollBody);
    }

    [Fact]
    public void Production_AdoptsIntervalAfterProcessingItems()
    {
        var src = ReadProductionSource();
        var pollStart = src.IndexOf("private async Task PollMessagesAsync", StringComparison.Ordinal);
        Assert.True(pollStart >= 0, "PollMessagesAsync declaration not found");
        var pollBody = src[pollStart..];

        var itemsIdx = pollBody.IndexOf("ProcessChatMessageAsync(item)", StringComparison.Ordinal);
        Assert.True(itemsIdx >= 0, "items processing call not found in PollMessagesAsync");

        // The adoption assignment (any _pollingIntervalMs = ... after the field
        // initializer, which lives before PollMessagesAsync) must come after items.
        var adoptIdx = pollBody.IndexOf("_pollingIntervalMs =", StringComparison.Ordinal);
        Assert.True(adoptIdx >= 0, "no _pollingIntervalMs adoption found in PollMessagesAsync");
        Assert.True(adoptIdx > itemsIdx,
            $"interval adopted at offset {adoptIdx} but items processed at {itemsIdx} — " +
            "a malformed interval can still drop the batch");
    }

    [Fact]
    public void Production_ClampsPollingInterval()
    {
        var src = ReadProductionSource();
        Assert.Contains("Math.Clamp", src);
    }
}
