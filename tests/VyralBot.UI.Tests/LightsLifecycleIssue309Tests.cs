using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using VyralBot.Integrations.Lights;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #309 — Lights lifecycle gaps:
///
///   1. WEBHOOK CANCELLATION SWALLOW: <see cref="WebhookLightsClient"/>
///      Flash/SetPower catch-alls (and the error-body read catch-all)
///      convert an <see cref="OperationCanceledException"/> caused by the
///      caller's token into a "❌ … failed" string. That breaks
///      <see cref="LightsServiceAdapter"/>'s documented contract that
///      run-level cancellation propagates (the workflow engine rechecks
///      the run token per node, so the impact is log/results honesty),
///      and the adapter tests already pin propagation for a throwing
///      client. A cancelled webhook flash/power must therefore surface
///      OCE, not a failure string.
///
///   2. HUE FLASH SNAPSHOT GAP: the pre-flash snapshot GETs run
///      sequentially with no abort poll and no overall deadline, unlike
///      the mid-SetPower priors snapshot. Flipping the provider to None
///      mid-snapshot cannot stop the snapshot promptly — the flash then
///      sits in gated/slow GETs (and issues the remaining ones) before
///      the loop's first abort check. The snapshot must abort promptly
///      on the provider flip: no further GETs, no flash toggles.
/// </summary>
public class LightsLifecycleIssue309Tests
{
    private static WebhookLightsClient WebhookClient(HttpMessageHandler handler) =>
        new(() => Task.FromResult(("http://example.com/lights", (string?)"tok123")), handler);

    // ── 1a. cancelled webhook flash surfaces OCE, not a failure string ───

    [Fact]
    public async Task Webhook_Flash_CancelledMidRequest_PropagatesOperationCanceled()
    {
        var handler = new GatedWebhookHandler();
        var client = WebhookClient(handler);
        using var cts = new CancellationTokenSource();
        var token = cts.Token;

        var task = client.FlashAsync("#FF00AA", times: 1, intervalMs: 50, token);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Webhook_SetPower_CancelledMidRequest_PropagatesOperationCanceled()
    {
        var handler = new GatedWebhookHandler();
        var client = WebhookClient(handler);
        using var cts = new CancellationTokenSource();
        var token = cts.Token;

        var task = client.SetPowerAsync(true, token);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // ── 1b. cancellation during the non-2xx error-body read propagates ───

    [Fact]
    public async Task Webhook_Flash_CancelledDuringErrorBodyRead_PropagatesOperationCanceled()
    {
        // The error body is streamed after the 500 headers arrive; cancelling
        // while that read is in flight must surface OCE, not collapse to
        // "500 alone" (the mid-read fault behaviour for non-cancellation
        // faults, issue #270, is unchanged).
        var stream = new GatedReadStream();
        var handler = new ErrorResponseHandler(stream);
        var client = WebhookClient(handler);
        using var cts = new CancellationTokenSource();
        var token = cts.Token;

        var task = client.FlashAsync("#FF00AA", times: 1, intervalMs: 50, token);
        await stream.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // ── 1c. through the workflow adapter the cancellation still propagates ─

    [Fact]
    public async Task WebhookAdapter_Flash_CancelledMidRequest_PropagatesOperationCanceled()
    {
        var handler = new GatedWebhookHandler();
        var adapter = new LightsServiceAdapter(WebhookClient(handler));
        using var cts = new CancellationTokenSource();
        var token = cts.Token;

        var task = adapter.FlashAsync("#FF00AA", 1, 50, token);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // ── 2. provider flip mid-snapshot aborts the Hue flash promptly ─────

    [Fact]
    public async Task Hue_Flash_ProviderFlippedMidSnapshot_AbortsPromptlyWithoutFurtherGetsOrToggles()
    {
        // Every snapshot GET is gated and never released: a prompt abort on
        // the provider flip must complete without the gate being released.
        // (The pre-fix code sits in the gated GET sequence; the only thing
        // that would end it is the per-request HttpClient timeout.)
        var handler = new GatedSnapshotHueHandler();
        var aborted = false;
        var client = new HueLightsClient(
            () => Task.FromResult<(string? BridgeIp, string? AppKey, IReadOnlyList<string> LightIds)>(
                ("192.168.1.2", "appkey", ["1", "2", "3"])),
            handler,
            shouldAbort: () => Task.FromResult(aborted));

        var flashTask = client.FlashAsync("#FF00AA", times: 3, intervalMs: 50);

        await handler.FirstGetStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        aborted = true;

        // Prompt: must finish well inside the gated GETs' lifetime and
        // inside one HttpClient timeout — no gate release needed.
        var result = await flashTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.StartsWith("⚠️", result);
        Assert.Contains("stopped", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Flashed", result, StringComparison.Ordinal);
        // No post-kill work: the parallel snapshot (issue #351) issues at
        // most the bounded-concurrency GETs (4), so all 3 lights here, and
        // no PUT (flash toggle or restore) ever went out — nothing had
        // been toggled yet.
        Assert.True(handler.GetCount is >= 1 and <= 4,
            $"expected only the bounded in-flight snapshot GETs, got {handler.GetCount}");
        Assert.Equal(0, handler.PutCount);
    }

    // ── 1d. a timeout-shaped OCE (caller token NOT cancelled) still fails ──

    [Fact]
    public async Task Webhook_Flash_RequestTimeout_StillReturnsFailureString()
    {
        // HttpClient's own 5s timeout surfaces as a TaskCanceledException
        // whose caller token is not cancelled — that is a transport
        // failure (issue #249 generic reason), NOT run cancellation, and
        // must keep returning the failure string instead of throwing OCE
        // into the never-throws chat/deck callers.
        var handler = new ThrowingWebhookHandler(
            () => new TaskCanceledException("request timed out", new TimeoutException()));
        var client = WebhookClient(handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.StartsWith("❌", result);
        Assert.Contains("could not be reached", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("triggered", result, StringComparison.OrdinalIgnoreCase);
    }

    // ── 2b. snapshot deadline bounds a slow snapshot ────────────────────

    [Fact]
    public async Task Hue_Flash_SlowSnapshot_MissesDeadline_ReturnsFailureWithoutToggles()
    {
        // 20 lights x 1.5s GETs: even with the bounded-parallel snapshot
        // (issue #351, 4 at a time = 5 rounds) the reads would take 7.5s;
        // the 5s overall snapshot deadline must instead fail the flash
        // (no originals -> nothing safe to restore to) with no PUTs, and
        // never issue the remaining GETs.
        var ids = Enumerable.Range(1, 20).Select(i => i.ToString()).ToArray();
        var handler = new SlowGetsHueHandler(getDelayMs: 1500);
        var client = new HueLightsClient(
            () => Task.FromResult<(string? BridgeIp, string? AppKey, IReadOnlyList<string> LightIds)>(
                ("192.168.1.2", "appkey", ids)),
            handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50)
            .WaitAsync(TimeSpan.FromSeconds(7));

        Assert.StartsWith("❌", result);
        Assert.Contains("Hue flash failed", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Flashed", result, StringComparison.Ordinal);
        Assert.Equal(0, handler.PutCount);
        Assert.True(handler.GetCount < 20,
            $"expected the deadline to stop the snapshot before all 20 GETs, got {handler.GetCount}");
    }

    // ── fakes ────────────────────────────────────────────────────────────

    /// <summary>Webhook handler whose request hangs until the caller's token cancels it.</summary>
    private sealed class GatedWebhookHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json"),
            };
        }
    }

    /// <summary>Throws a configured exception for every request (timeout-shaped OCE pin).</summary>
    private sealed class ThrowingWebhookHandler(Func<Exception> exceptionFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw exceptionFactory();
    }

    /// <summary>Hue fake whose GETs each take a fixed delay (deadline pin); PUTs are counted.</summary>
    private sealed class SlowGetsHueHandler(int getDelayMs) : HttpMessageHandler
    {
        private int _gets;
        private int _puts;

        public int GetCount => Volatile.Read(ref _gets);

        public int PutCount => Volatile.Read(ref _puts);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                Interlocked.Increment(ref _gets);
                await Task.Delay(getDelayMs, ct).ConfigureAwait(false);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"state":{"on":true,"xy":[0.3,0.3],"bri":200}}""",
                        Encoding.UTF8, "application/json"),
                };
            }

            Interlocked.Increment(ref _puts);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json"),
            };
        }
    }

    /// <summary>Returns a 500 whose body stream hangs until the read token cancels it.</summary>
    private sealed class ErrorResponseHandler(Stream body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StreamContent(body),
            });
    }

    /// <summary>Stream whose reads hang until the reader's token cancels them.</summary>
    private sealed class GatedReadStream : Stream
    {
        public TaskCompletionSource ReadStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ReadStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// Hue fake whose snapshot GETs hang on a gate that the test never
    /// releases (the request token is the only way out). PUTs are counted.
    /// </summary>
    private sealed class GatedSnapshotHueHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _releaseGets =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _gets;
        private int _puts;

        public TaskCompletionSource FirstGetStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int GetCount => Volatile.Read(ref _gets);

        public int PutCount => Volatile.Read(ref _puts);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                Interlocked.Increment(ref _gets);
                FirstGetStarted.TrySetResult();
                await _releaseGets.Task.WaitAsync(ct).ConfigureAwait(false);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"state":{"on":true,"xy":[0.3,0.3],"bri":200}}""",
                        Encoding.UTF8, "application/json"),
                };
            }

            Interlocked.Increment(ref _puts);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json"),
            };
        }
    }
}
