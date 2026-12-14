using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VyralBot.UI.Services;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression tests for issue #449: MarketplaceService must not buffer whole
/// HTTP bodies. Downloads (command/rating files), the GitHub contents listing
/// and rating-SHA responses are read through a capped stream read that stops
/// at a documented ceiling; the BotGhost error body is read bounded and
/// truncated before logging. Over-ceiling downloads are unreadable (null),
/// exactly like other fetch failures.
/// </summary>
public class MarketplaceCappedReadTests
{
    /// <summary>A stream that generates bytes without storing them and counts how much was pulled.</summary>
    private sealed class GeneratingStream : Stream
    {
        private readonly byte _fill;
        private readonly long _total;
        private long _remaining;
        public long BytesProduced { get; private set; }

        public GeneratingStream(long totalBytes, byte fill = (byte)'a')
        {
            _total = totalBytes;
            _remaining = totalBytes;
            _fill = fill;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _total;
        public override long Position { get => BytesProduced; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = (int)Math.Min(count, _remaining);
            Array.Fill(buffer, _fill, offset, n);
            _remaining -= n;
            BytesProduced += n;
            return n;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            int n = (int)Math.Min(buffer.Length, _remaining);
            buffer.Span[..n].Fill(_fill);
            _remaining -= n;
            BytesProduced += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static string MarketplaceServiceSource()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "VyralBot", "src", "VyralBot.UI", "Services", "MarketplaceService.cs");
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }
            dir = dir.Parent;
        }
        Assert.Fail("Could not locate MarketplaceService.cs above " + AppContext.BaseDirectory);
        return string.Empty;
    }

    [Fact]
    public void Source_has_no_unbounded_body_reads()
    {
        // Deterministic pin paired with the behavioural tests below: the
        // whole-body string read and the streaming JsonDocument parse must
        // not come back, and every send must request headers-only completion
        // so SendAsync itself cannot buffer the body unbounded.
        string source = MarketplaceServiceSource();
        Assert.False(source.Contains("ReadAsStringAsync", StringComparison.Ordinal),
            "MarketplaceService must use the capped stream read, not ReadAsStringAsync (issue #449).");
        Assert.False(source.Contains("JsonDocument.ParseAsync", StringComparison.Ordinal),
            "MarketplaceService must capped-read listing bytes before parsing (issue #449).");
        Assert.False(source.Contains("ReadAsStreamAsync(cancellationToken)", StringComparison.Ordinal),
            "The token ReadAsStreamAsync overload buffers the whole body (issue #449).");
        Assert.Contains("HttpCompletionOption.ResponseHeadersRead", source);
    }

    [Fact]
    public void Download_ceiling_sits_comfortably_above_the_flow_ceiling()
    {
        // Issue #493: the ceiling must cover the worst-case \\uXXXX-escaped
        // transport of a largest-legitimate flow (6 bytes/char), not merely
        // exceed the decoded char ceiling.
        Assert.True(MarketplaceService.MaxDownloadBytes >= MarketplaceService.MaxFlowJsonChars * 6,
            "MaxDownloadBytes must cover worst-case 6-bytes-per-char escaping of MaxFlowJsonChars.");
        Assert.True(MarketplaceService.MaxListingBytes > 0);
    }

    [Fact]
    public async Task Capped_read_rejects_oversized_stream_without_draining_it()
    {
        // 64 MiB of hostile body behind a 1 MiB cap: the read must stop at the
        // cap (plus at most one detection byte / chunk slack), not drain it.
        var stream = new GeneratingStream(64L * 1024 * 1024);
        const int cap = 1024 * 1024;

        string? text = await MarketplaceService.ReadCappedStringAsync(stream, cap, CancellationToken.None);

        Assert.Null(text);
        Assert.True(stream.BytesProduced <= cap + 81920,
            $"Capped read drained {stream.BytesProduced} bytes for a {cap}-byte cap.");
    }

    [Fact]
    public async Task Capped_read_returns_under_cap_content_verbatim()
    {
        string expected = "{\"sharecode\":\"VYRAL-7K3F9M2Q4D\"}";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(expected));

        string? text = await MarketplaceService.ReadCappedStringAsync(stream, 1024 * 1024, CancellationToken.None);

        Assert.Equal(expected, text);
    }

    [Fact]
    public async Task Capped_read_accepts_exactly_at_cap_and_rejects_one_byte_over()
    {
        const int cap = 4096;

        using (var exact = new MemoryStream(new byte[cap]))
        {
            byte[]? bytes = await MarketplaceService.ReadCappedBytesAsync(exact, cap, CancellationToken.None);
            Assert.NotNull(bytes);
            Assert.Equal(cap, bytes!.Length);
        }

        using (var over = new MemoryStream(new byte[cap + 1]))
        {
            byte[]? bytes = await MarketplaceService.ReadCappedBytesAsync(over, cap, CancellationToken.None);
            Assert.Null(bytes);
        }
    }

    [Fact]
    public async Task Capped_read_strips_a_utf8_bom()
    {
        byte[] payload = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("hello")).ToArray();
        using var stream = new MemoryStream(payload);

        string? text = await MarketplaceService.ReadCappedStringAsync(stream, 1024, CancellationToken.None);

        Assert.Equal("hello", text);
    }

    [Fact]
    public async Task BotGhost_error_body_is_bounded_and_truncated_for_the_log()
    {
        // 1 MiB error body: only MaxErrorBodyBytes may be pulled and only
        // MaxErrorBodyChars reach the log line.
        var stream = new GeneratingStream(1024 * 1024);
        using var response = new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StreamContent(stream)
        };

        string body = await MarketplaceService.ReadErrorBodyAsync(response, CancellationToken.None);

        Assert.Equal(MarketplaceService.MaxErrorBodyChars, body.Length);
        Assert.True(stream.BytesProduced <= MarketplaceService.MaxErrorBodyBytes,
            $"Error-body read pulled {stream.BytesProduced} bytes, cap is {MarketplaceService.MaxErrorBodyBytes}.");
    }

    [Fact]
    public async Task BotGhost_error_body_returns_short_bodies_verbatim()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("relay exploded", Encoding.UTF8)
        };

        string body = await MarketplaceService.ReadErrorBodyAsync(response, CancellationToken.None);

        Assert.Equal("relay exploded", body);
    }

    // ── Issue #493 follow-ups from the #480 review ─────────────────────────

    /// <summary>Mirrors the production transport options (SubmitShareAsync / WebJson).</summary>
    private static readonly JsonSerializerOptions TransportJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static string SerializeTransport(ShareDocument document) =>
        JsonSerializer.Serialize(document, TransportJson);

    [Fact]
    public async Task LargestLegitFlow_atWorstCaseEscaping_fits_the_download_ceiling()
    {
        // Issue #493.1: the post-decode ceiling accepts a flow of exactly
        // MaxFlowJsonChars chars, but when every char escapes to \uXXXX
        // (6 transport bytes — '<' is HTML-sensitive in the default encoder)
        // the transport body is ~24 MB, over the old 16 MiB download cap, so
        // a largest-legitimate flow was rejected as unreadable by the cap.
        string flow = new string('<', MarketplaceService.MaxFlowJsonChars);
        var document = new ShareDocument
        {
            Sharecode = "VYRAL-7K3F9M2Q4D",
            Name = "Largest legit flow",
            Category = MarketplaceCategories.Other,
            CreatedAt = "2026-09-08T00:00:00.0000000Z",
            SchemaVersion = MarketplaceService.CurrentSchemaVersion,
            Flow = flow
        };

        string json = SerializeTransport(document);
        byte[] bytes = Encoding.UTF8.GetBytes(json);

        // The decoded-shape ceiling accepts this document (flow at its max)...
        Assert.NotNull(MarketplaceService.ParseShareDocument(json));
        // ...so the transport cap must too, with the documented worst-case math.
        Assert.True(bytes.Length <= MarketplaceService.MaxDownloadBytes,
            $"worst-case escaped largest-legit document is {bytes.Length} transport bytes, over the {MarketplaceService.MaxDownloadBytes}-byte download cap.");

        string? roundTripped = await MarketplaceService.ReadCappedStringAsync(
            new MemoryStream(bytes), MarketplaceService.MaxDownloadBytes, CancellationToken.None);
        Assert.Equal(json, roundTripped);
    }

    [Fact]
    public void OverCeilingFlow_is_rejected_post_decode()
    {
        // Attacker bound preserved: a flow one char over the decoded ceiling
        // is refused even though its (unescaped) transport fits easily.
        var document = new ShareDocument
        {
            Sharecode = "VYRAL-7K3F9M2Q4D",
            Name = "Too big",
            Category = MarketplaceCategories.Other,
            CreatedAt = "2026-09-08T00:00:00.0000000Z",
            SchemaVersion = MarketplaceService.CurrentSchemaVersion,
            Flow = new string('a', MarketplaceService.MaxFlowJsonChars + 1)
        };

        Assert.Null(MarketplaceService.ParseShareDocument(SerializeTransport(document)));
    }

    [Fact]
    public async Task TransportOverCeiling_is_still_rejected_at_the_real_cap()
    {
        var stream = new GeneratingStream((long)MarketplaceService.MaxDownloadBytes + 1024 * 1024);

        string? text = await MarketplaceService.ReadCappedStringAsync(
            stream, MarketplaceService.MaxDownloadBytes, CancellationToken.None);

        Assert.Null(text);
        Assert.True(stream.BytesProduced <= (long)MarketplaceService.MaxDownloadBytes + 81920,
            $"Capped read drained {stream.BytesProduced} bytes for a {MarketplaceService.MaxDownloadBytes}-byte cap.");
    }

    [Fact]
    public void EverySend_shares_one_deadline_cts_with_its_body_read()
    {
        // Issue #493.2 (same class as Hue #424): each marketplace request
        // must run under ONE linked deadline CTS created before the send and
        // passed to both SendAsync and the body read. The old shape sent
        // with the caller token / Http.Timeout, then started a fresh
        // body-read CancelAfter(Http.Timeout) after the headers — stacking
        // ~2x the intended bound.
        string source = MarketplaceServiceSource();

        Assert.DoesNotContain("CreateBodyReadDeadline", source);
        Assert.Contains("CreateRequestDeadlineCts", source);

        string[] sendLines = source.Split('\n')
            .Where(line => line.Contains("Http.SendAsync", StringComparison.Ordinal))
            .ToArray();
        Assert.True(sendLines.Length >= 4,
            $"expected at least 4 marketplace sends (listing, SHA, download, BotGhost), found {sendLines.Length}.");
        Assert.All(sendLines, line =>
            Assert.True(line.Contains("deadlineCts.Token", StringComparison.Ordinal),
                $"send is not driven by the shared deadline token: {line.Trim()}"));
    }

    /// <summary>A body stream that never yields data and honours its read token (mirrors the Hue #424 trickle stream).</summary>
    private sealed class TrickleStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0; // unreachable unless the delay completes without cancellation
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task HeadersNearBound_thenTrickleBody_aborts_at_the_single_total_deadline()
    {
        // Issue #493.2 behavioural companion to the source pin: headers
        // consume most of the ONE total window, then the body trickles
        // forever. The shared deadline aborts the read at ~5s total; the
        // stacked shape (fresh body window after headers) would wait ~9s.
        // Margins mirror the Hue #424 test so the timing stays robust under
        // full-suite parallel load.
        using var deadlineCts = MarketplaceService.CreateRequestDeadlineCts(
            CancellationToken.None, TimeSpan.FromSeconds(5));

        var watch = Stopwatch.StartNew();
        await Task.Delay(4000, deadlineCts.Token); // headers phase, inside the window
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MarketplaceService.ReadCappedBytesAsync(new TrickleStream(), 1024 * 1024, deadlineCts.Token));
        watch.Stop();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8),
            $"request took {watch.ElapsedMilliseconds}ms; one shared 5s deadline aborts at ~5000ms, a stacked fresh body window would take ~9000ms.");
    }

    [Fact]
    public async Task BotGhostErrorBody_trickle_aborts_within_the_total_deadline_not_a_fresh_window()
    {
        // The BotGhost error-body read is governed by the request's total
        // deadline token: a never-yielding body collapses to empty (status
        // still logged by the caller) at the total bound, never after a
        // fresh post-headers window.
        using var response = new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StreamContent(new TrickleStream())
        };
        using var deadlineCts = MarketplaceService.CreateRequestDeadlineCts(
            CancellationToken.None, TimeSpan.FromMilliseconds(400));

        var watch = Stopwatch.StartNew();
        string body = await MarketplaceService.ReadErrorBodyAsync(response, deadlineCts.Token);
        watch.Stop();

        Assert.Equal(string.Empty, body);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2),
            $"error-body read took {watch.ElapsedMilliseconds}ms; the linked total deadline (400ms) must cut it, not a fresh 5s window.");
    }
}
