using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using VyralBot.Integrations.Lights;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #351 — two Hue client defects:
///
///   1. SEQUENTIAL FLASH SNAPSHOT: <c>SnapshotOriginalsForFlashAsync</c>
///      awaited per-light GETs one at a time, so on a slow bridge the
///      flash snapshot cost N x RTT before the first toggle (and could
///      exhaust the 5s deadline on later lights), unlike the mid-SetPower
///      priors snapshot which already reads with bounded concurrency (4)
///      under the same deadline (#216). The flash snapshot must read in
///      parallel (bounded, target order preserved) while keeping the
///      abort-poll semantics (#309) and first-failure reporting.
///
///   2. UNBOUNDED RESPONSE READS: GetLightsCoreAsync, GetStateAsync and
///      PutStateAsync all buffered the whole body via
///      <c>ReadAsStringAsync(ct)</c> before parsing — a buggy/hostile
///      bridge response could allocate unboundedly. All three reads must
///      be bounded stream reads (1 MiB cap) that report the existing
///      sanitized failure when oversized, mirroring the webhook client's
///      bounded error-body read (#270).
/// </summary>
public class HueIssue351BoundedReadAndParallelSnapshotTests
{
    private const string BridgeIp = "192.168.1.2";
    private const string AppKey = "HUEAPPKEY99";
    private const string TailSentinel = "TAIL_SENTINEL_SHOULD_NOT_SURFACE";

    // The bounded-read cap pinned by this issue: at most the cap plus one
    // small read chunk may ever be pulled from the wire.
    private const int MaxBytesExpected = 1_048_576 + 8192;

    private static Task<(string? BridgeIp, string? AppKey, IReadOnlyList<string> LightIds)> HueConfig(
        IReadOnlyList<string> ids) =>
        Task.FromResult<(string? BridgeIp, string? AppKey, IReadOnlyList<string> LightIds)>(
            (BridgeIp, AppKey, ids));

    // ── 1a. flash snapshot GETs are parallel, bounded, order-preserved ───

    [Fact]
    public async Task Hue_Flash_GatedSnapshotGets_ProveParallelBoundedAndOrderPreserved()
    {
        // Issue #417 (same deflake as the #394/#403 PUT proofs): the
        // first bounded wave of snapshot GETs is held in flight (none
        // can complete) until the test observes it — exactly 4 GETs in
        // flight before any completes proves parallel-but-bounded
        // deterministically, with no elapsed/window assertion a loaded
        // runner could miss. A sequential snapshot can never reach 4,
        // so the wait times out (diagnostic backstop only).
        var ids = new[] { "1", "2", "3", "4", "5", "6", "7", "8" };
        var handler = new SlowFlashHueHandler(getDelayMs: 0, gateGets: true);
        var client = new HueLightsClient(() => HueConfig(ids), handler);

        var flashTask = client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);
        try
        {
            await handler.FourthGetStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(4, handler.CurrentInFlightGets);
            Assert.True(handler.MaxConcurrentGets >= 2 && handler.MaxConcurrentGets <= 4,
                $"expected parallel-but-bounded snapshot GETs, max in-flight was {handler.MaxConcurrentGets}");
        }
        finally
        {
            handler.ReleaseGets.TrySetResult();
        }

        var result = await flashTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Contains("Flashed 8 light(s) 1x", result, StringComparison.Ordinal);
        Assert.Equal(16, handler.PutCount); // 8 flash PUTs + 8 restores
        Assert.True(handler.MaxConcurrentGets >= 2 && handler.MaxConcurrentGets <= 4,
            $"expected parallel-but-bounded snapshot GETs, max in-flight was {handler.MaxConcurrentGets}");

        // Target order preserved: restore PUTs walk the originals in
        // configured order even though the reads completed out of order.
        var restores = handler.Puts.Where(p => p.Body != null
            && p.Body.Contains("\"alert\":\"none\"", StringComparison.Ordinal)).ToList();
        Assert.Equal(8, restores.Count);
        for (var i = 0; i < ids.Length; i++)
            Assert.EndsWith($"/lights/{ids[i]}/state", restores[i].Url);
    }

    [Fact]
    public async Task Hue_Flash_SnapshotFailures_FirstInTargetOrderFailsFlashWithNoPuts()
    {
        // Lights 2 and 3 both fail the snapshot with distinct bridge
        // descriptions. The flash must fail with the FIRST failure in
        // target order (light 2), sanitized, and issue no PUTs — exactly
        // the sequential snapshot's reporting.
        var handler = new ErrorOnLightsHueHandler(new Dictionary<string, string>
        {
            ["2"] = "first target failure",
            ["3"] = "second target failure",
        });
        var client = new HueLightsClient(() => HueConfig(["1", "2", "3"]), handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.StartsWith("❌", result);
        Assert.Contains("Hue flash failed", result, StringComparison.Ordinal);
        Assert.Contains("first target failure", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("second target failure", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Flashed", result, StringComparison.Ordinal);
        Assert.Equal(0, handler.PutCount);
    }

    [Fact]
    public async Task Hue_Flash_ProviderFlippedMidSnapshot_AbortsPromptlyWithNoPuts()
    {
        // #309 semantics under the parallel snapshot: every GET is gated
        // forever; the abort poll must cancel the in-flight reads so the
        // flash stops promptly with the abort reason and no toggles.
        var handler = new GatedSnapshotHueHandler();
        var aborted = false;
        var client = new HueLightsClient(
            () => HueConfig(["1", "2", "3"]),
            handler,
            shouldAbort: () => Task.FromResult(aborted));

        var flashTask = client.FlashAsync("#FF00AA", times: 3, intervalMs: 50);
        await handler.FirstGetStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        aborted = true;

        var result = await flashTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.StartsWith("⚠️", result);
        Assert.Contains("stopped", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Flashed", result, StringComparison.Ordinal);
        Assert.True(handler.GetCount <= 4,
            $"expected at most the bounded snapshot reads in flight, got {handler.GetCount} GETs");
        Assert.Equal(0, handler.PutCount);
    }

    // ── 2a. GetLights body read is bounded ────────────────────────────────

    [Fact]
    public async Task Hue_GetLights_OversizedBody_ReadIsBoundedAndSanitized()
    {
        var stream = new ByteCountingStream(OversizedBody());
        var handler = new OversizedBodyHueHandler(stream, oversizePuts: false);
        var client = new HueLightsClient(() => HueConfig([]), handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetLightsAsync());

        Assert.Contains("could not be reached", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(TailSentinel, ex.Message, StringComparison.Ordinal);
        Assert.True(stream.BytesRead <= MaxBytesExpected,
            $"lights body read was not bounded: {stream.BytesRead} bytes consumed from a ~2.2MB body");
    }

    // ── 2b. per-light state read (flash snapshot) is bounded ─────────────

    [Fact]
    public async Task Hue_Flash_GetStateOversizedBody_ReadIsBoundedAndFailsWithoutPuts()
    {
        var stream = new ByteCountingStream(OversizedBody());
        var handler = new OversizedBodyHueHandler(stream, oversizePuts: false);
        var client = new HueLightsClient(() => HueConfig(["1"]), handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.StartsWith("❌", result);
        Assert.Contains("Hue flash failed", result, StringComparison.Ordinal);
        Assert.Contains("could not be reached", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Flashed", result, StringComparison.Ordinal);
        Assert.DoesNotContain(TailSentinel, result, StringComparison.Ordinal);
        Assert.Equal(0, handler.PutCount);
        Assert.True(stream.BytesRead <= MaxBytesExpected,
            $"state body read was not bounded: {stream.BytesRead} bytes consumed from a ~2.2MB body");
    }

    // ── 2c. PUT response read is bounded (and oversized is a failure) ─────

    [Fact]
    public async Task Hue_SetPower_PutOversizedBody_ReadIsBoundedAndReportsFailure()
    {
        var stream = new ByteCountingStream(OversizedBody());
        var handler = new OversizedBodyHueHandler(stream, oversizePuts: true);
        var client = new HueLightsClient(() => HueConfig(["1"]), handler);

        var result = await client.SetPowerAsync(true);

        Assert.StartsWith("❌", result);
        Assert.Contains("Hue power switch failed", result, StringComparison.Ordinal);
        Assert.Contains("could not be reached", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Lights on.", result, StringComparison.Ordinal);
        Assert.DoesNotContain(TailSentinel, result, StringComparison.Ordinal);
        Assert.True(stream.BytesRead <= MaxBytesExpected,
            $"PUT response read was not bounded: {stream.BytesRead} bytes consumed from a ~2.2MB body");
    }

    private static byte[] OversizedBody() =>
        Encoding.UTF8.GetBytes(new string('x', 2_200_000) + " " + TailSentinel);

    // ── fakes ─────────────────────────────────────────────────────────────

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

    /// <summary>
    /// Delayed/gated-GET Hue fake for the flash snapshot: counts in-flight
    /// GETs, records every PUT (thread-safe), PUTs answer immediately.
    /// With <paramref name="gateGets"/> the GETs are held until released
    /// (the #417 sentinel: a bounded wave accumulates in flight before
    /// any completes).
    /// </summary>
    private sealed class SlowFlashHueHandler(int getDelayMs, bool gateGets = false) : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<(string Url, string? Body)> _puts = [];
        private int _inFlightGets;
        private int _maxConcurrentGets;

        public TaskCompletionSource ReleaseGets { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FourthGetStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int MaxConcurrentGets => Volatile.Read(ref _maxConcurrentGets);

        public int CurrentInFlightGets => Volatile.Read(ref _inFlightGets);

        public int PutCount
        {
            get { lock (_gate) return _puts.Count; }
        }

        public List<(string Url, string? Body)> Puts
        {
            get { lock (_gate) return _puts.ToList(); }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (request.Method == HttpMethod.Get)
            {
                var inFlight = Interlocked.Increment(ref _inFlightGets);
                try
                {
                    int seen;
                    while (inFlight > (seen = Volatile.Read(ref _maxConcurrentGets)))
                    {
                        if (Interlocked.CompareExchange(ref _maxConcurrentGets, inFlight, seen) == seen)
                            break;
                    }

                    if (inFlight == 4)
                        FourthGetStarted.TrySetResult();

                    if (gateGets)
                        await ReleaseGets.Task.WaitAsync(ct).ConfigureAwait(false);

                    if (getDelayMs > 0)
                        await Task.Delay(getDelayMs, ct).ConfigureAwait(false);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"state":{"on":true,"xy":[0.3,0.3],"bri":200}}""",
                            Encoding.UTF8, "application/json"),
                    };
                }
                finally
                {
                    Interlocked.Decrement(ref _inFlightGets);
                }
            }

            lock (_gate)
                _puts.Add((url, body));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json"),
            };
        }
    }

    /// <summary>Hue fake whose snapshot GET for configured ids returns an error-in-200.</summary>
    private sealed class ErrorOnLightsHueHandler(IReadOnlyDictionary<string, string> errorById) : HttpMessageHandler
    {
        private int _puts;

        public int PutCount => Volatile.Read(ref _puts);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content != null)
                await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (request.Method == HttpMethod.Get)
            {
                var url = request.RequestUri!.ToString();
                var id = url[(url.LastIndexOf('/') + 1)..];
                if (errorById.TryGetValue(id, out var description))
                {
                    var json = "[{\"error\":{\"type\":1,\"description\":\"" + description + "\"}}]";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(json, Encoding.UTF8, "application/json"),
                    };
                }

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

    /// <summary>
    /// Hue fake serving one oversized counting stream for GETs (or for PUTs
    /// when <paramref name="oversizePuts"/>); the other verb answers small.
    /// </summary>
    private sealed class OversizedBodyHueHandler(Stream oversized, bool oversizePuts) : HttpMessageHandler
    {
        private int _puts;

        public int PutCount => Volatile.Read(ref _puts);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content != null)
                await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            var isPut = request.Method == HttpMethod.Put;
            if (isPut)
                Interlocked.Increment(ref _puts);

            if (isPut == oversizePuts)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(oversized),
                };
            }

            var json = isPut
                ? "[]"
                : """{"state":{"on":true,"xy":[0.3,0.3],"bri":200}}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }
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
