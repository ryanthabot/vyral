using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using VyralBot.Integrations.Lights;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #270 follow-up from the PR #265 review: the webhook error-body
/// handling slices to 4096 chars only AFTER the body has been read whole —
/// and <c>HttpClient.SendAsync</c>'s default <c>ResponseContentRead</c>
/// completion option buffers the entire body inside SendAsync itself
/// (LoadIntoBuffer), before the slice-after-read in ReadErrorBodyAsync even
/// runs. A huge/hostile webhook response is therefore fully buffered (OOM)
/// before any bound applies. The read itself must be bounded
/// (ResponseHeadersRead + streaming read with a byte cap, abort past the
/// cap) while the sanitized failure text and numeric status from #265 are
/// preserved. The byte-count assertions below pin BOTH halves: either
/// regression drains the whole ~1 MB body and fails.
/// </summary>
public class WebhookBoundedErrorReadIssue270Tests
{
    private const string TailSentinel = "TAIL_SENTINEL_SHOULD_NOT_SURFACE";

    /// <summary>Stream that counts every byte the consumer pulls from it.</summary>
    private sealed class ByteCountingStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data);
        public long BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            BytesRead += read;
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            BytesRead += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            BytesRead += read;
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Stream that yields a prefix then faults mid-read (handler/transport fault).</summary>
    private sealed class ThrowingStream(byte[] data, int bytesBeforeThrow) : Stream
    {
        private readonly MemoryStream _inner = new(data);
        private int _remaining = bytesBeforeThrow;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0) throw new IOException("simulated mid-body transport fault");
            var read = _inner.Read(buffer, offset, Math.Min(count, _remaining));
            _remaining -= read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0) throw new IOException("simulated mid-body transport fault");
            var read = await _inner.ReadAsync(buffer[..Math.Min(buffer.Length, _remaining)], cancellationToken).ConfigureAwait(false);
            _remaining -= read;
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static WebhookLightsClient Client(HttpMessageHandler handler) =>
        new(() => Task.FromResult(("http://example.com/lights", (string?)"tok123")), handler);

    private static HttpResponseMessage ErrorWithStream(Stream stream) =>
        new(HttpStatusCode.InternalServerError)
        {
            Content = new StreamContent(stream),
        };

    [Fact]
    public async Task Webhook_Flash_OversizedErrorBody_ReadIsBoundedAndSanitizedTextPreserved()
    {
        // ~1 MB hostile body: a benign description up front, then padding,
        // then a tail sentinel. The 4096-char slice applies to the start of
        // the body, so the result must still surface status + description —
        // but the client must stop pulling bytes shortly after the cap
        // instead of draining the whole megabyte first.
        var bodyBytes = Encoding.UTF8.GetBytes(
            "device offline " + new string('x', 1_000_000) + " " + TailSentinel);
        var stream = new ByteCountingStream(bodyBytes);
        var handler = new RecordingHandler((_, _) => ErrorWithStream(stream));
        var client = Client(handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.StartsWith("❌", result);
        Assert.Contains("500", result, StringComparison.Ordinal);
        Assert.Contains("device offline", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("triggered", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(TailSentinel, result, StringComparison.Ordinal);

        // The bound: at most a small overshoot past the 4096 cap (one read
        // chunk), never the whole ~1 MB body. Unbounded ReadAsStringAsync
        // drains all of it and fails here.
        Assert.True(
            stream.BytesRead <= 16_384,
            $"error body read was not bounded: {stream.BytesRead} bytes consumed from a {bodyBytes.Length}-byte body");
    }

    [Fact]
    public async Task Webhook_SetPower_OversizedErrorBody_ReadIsBounded()
    {
        // Same bounded path via the power verb (both verbs share PostAsync).
        var bodyBytes = Encoding.UTF8.GetBytes(
            "device offline " + new string('y', 1_000_000) + " " + TailSentinel);
        var stream = new ByteCountingStream(bodyBytes);
        var handler = new RecordingHandler((_, _) => ErrorWithStream(stream));
        var client = Client(handler);

        var result = await client.SetPowerAsync(false);

        Assert.StartsWith("❌", result);
        Assert.Contains("500", result, StringComparison.Ordinal);
        Assert.Contains("device offline", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Lights off.", result, StringComparison.Ordinal);
        Assert.DoesNotContain(TailSentinel, result, StringComparison.Ordinal);
        Assert.True(
            stream.BytesRead <= 16_384,
            $"error body read was not bounded: {stream.BytesRead} bytes consumed from a {bodyBytes.Length}-byte body");
    }

    [Fact]
    public async Task Webhook_Flash_ErrorBodyFaultsMidRead_StatusAloneSurfaces()
    {
        // Preserved #265 behaviour under the streaming loop: a body that
        // faults mid-read must not mask the numeric status (and the partial
        // prefix is discarded, exactly as the old catch-all returned null).
        var stream = new ThrowingStream(
            Encoding.UTF8.GetBytes("device offline " + new string('z', 100_000)),
            bytesBeforeThrow: 8192);
        var handler = new RecordingHandler((_, _) => ErrorWithStream(stream));
        var client = Client(handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.StartsWith("❌", result);
        Assert.Contains("500", result, StringComparison.Ordinal);
        Assert.DoesNotContain("device offline", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("triggered", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Webhook_Flash_SmallErrorBody_DescriptionPreserved()
    {
        // Control: the bounded read must not change small-body behaviour
        // (status + scrubbed description surface exactly as in #265).
        var handler = new RecordingHandler((_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("device offline", Encoding.UTF8, "text/plain"),
        });
        var client = Client(handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.StartsWith("❌", result);
        Assert.Contains("500", result, StringComparison.Ordinal);
        Assert.Contains("device offline", result, StringComparison.OrdinalIgnoreCase);
    }
}
