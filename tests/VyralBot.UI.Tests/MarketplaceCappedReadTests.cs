using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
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
        Assert.True(MarketplaceService.MaxDownloadBytes > MarketplaceService.MaxFlowJsonChars,
            "MaxDownloadBytes must exceed MaxFlowJsonChars so legitimate documents are unaffected.");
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

        string body = await MarketplaceService.ReadErrorBodyAsync(response);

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

        string body = await MarketplaceService.ReadErrorBodyAsync(response);

        Assert.Equal("relay exploded", body);
    }
}
