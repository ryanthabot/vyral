using System.Net;
using System.Net.Http;
using System.Text;
using VyralBot.Integrations.Lights;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #394 — Hue flash cycle PUTs and restores are still strictly
/// sequential: <see cref="HueLightsClient.FlashAsync"/> awaits one PUT at
/// a time per target per cycle (abort-probed per PUT), and the
/// finally-restore is the same sequential shape (per-light failure
/// counting). #355/#351 parallelised only the snapshot GETs
/// (semaphore-4, one 5s deadline). With N lights x cycles+2 writes
/// (clamped at 20 cycles, so up to 200+ sequential bridge RTTs), the
/// flash visibly staggers across tiles.
///
/// These tests pin the required fix shape: bounded parallelism
/// (semaphore 4, reuse <c>MaxConcurrentPriorReads</c>) for both the
/// per-cycle PUTs and the restores, preserving exact semantics —
/// first-in-target-order failure string (even when a later target
/// fails first in wall-clock), abort precedence (probe still checked
/// before each cycle and honoured mid-cycle: queued PUTs never issue
/// after a flip, in-flight PUTs complete), exact
/// <c>restoreFailureCount</c>, and the finally-restore running for
/// every target on every path (success, flash failure, abort).
/// </summary>
public class HueIssue394ParallelFlashPutTests
{
    private const string BridgeIp = "192.168.1.2";
    private const string AppKey = "HUEAPPKEY99";

    private static Task<(string? BridgeIp, string? AppKey, IReadOnlyList<string> LightIds)> HueConfig(
        IReadOnlyList<string> ids) =>
        Task.FromResult<(string? BridgeIp, string? AppKey, IReadOnlyList<string> LightIds)>(
            (BridgeIp, AppKey, ids));

    private static bool IsFlash(string? body) =>
        body != null && body.Contains("\"alert\":\"select\"", StringComparison.Ordinal);

    private static bool IsRestore(string? body) =>
        body != null && body.Contains("\"alert\":\"none\"", StringComparison.Ordinal);

    // ── 1. per-cycle flash PUTs + restores are parallel and bounded ──────

    [Fact]
    public async Task Hue_Flash_GatedPuts_ProveParallelBoundedForCyclesAndRestores()
    {
        // Issue #417: the proof is a gated sentinel, not a wall-clock
        // window. 8 lights x 2 cycles (16 flash PUTs) + 8 restores. Each
        // phase's first bounded wave is held in flight (none can
        // complete) until the test observes it: exactly 4 PUTs issued
        // and in flight before any completes proves parallelism (>= 2)
        // and the bound (<= 4) deterministically for both phases,
        // however long scheduling took under full-suite load. A strictly
        // sequential client can never reach 4 in flight, so the waits
        // time out (diagnostic backstops only — no elapsed asserted).
        var ids = new[] { "1", "2", "3", "4", "5", "6", "7", "8" };
        var handler = new FakeHueHandler(
            flashDelayMs: 0, restoreDelayMs: 0, gateFlashPuts: true, gateRestorePuts: true);
        var client = new HueLightsClient(() => HueConfig(ids), handler);

        var flashTask = client.FlashAsync("#FF00AA", times: 2, intervalMs: 50);
        try
        {
            // Cycle-1 sentinel: bounded wave in flight, none completed,
            // no 5th flash PUT issued yet.
            await handler.FourthFlashPutStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(4, handler.FlashPuts.Count);
            Assert.Equal(4, handler.CurrentInFlightFlashPuts);
            Assert.True(handler.MaxConcurrentFlashPuts >= 2 && handler.MaxConcurrentFlashPuts <= 4,
                $"expected parallel-but-bounded flash PUTs, max in-flight was {handler.MaxConcurrentFlashPuts}");

            handler.ReleaseFlashPuts.TrySetResult();

            // Restore sentinel (finally-restore after both cycles): same
            // bounded wave, held before any restore completes.
            await handler.FourthRestorePutStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(4, handler.RestorePuts.Count);
            Assert.Equal(4, handler.CurrentInFlightRestorePuts);
            Assert.True(handler.MaxConcurrentRestores >= 2 && handler.MaxConcurrentRestores <= 4,
                $"expected parallel-but-bounded restore PUTs, max in-flight was {handler.MaxConcurrentRestores}");
        }
        finally
        {
            handler.ReleaseFlashPuts.TrySetResult();
            handler.ReleaseRestorePuts.TrySetResult();
        }

        var result = await flashTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Contains("Flashed 8 light(s) 2x", result, StringComparison.Ordinal);
        Assert.Equal(16, handler.FlashPuts.Count);
        Assert.Equal(8, handler.RestorePuts.Count);
        Assert.True(handler.MaxConcurrentFlashPuts >= 2 && handler.MaxConcurrentFlashPuts <= 4,
            $"expected parallel-but-bounded flash PUTs, max in-flight was {handler.MaxConcurrentFlashPuts}");
        Assert.True(handler.MaxConcurrentRestores >= 2 && handler.MaxConcurrentRestores <= 4,
            $"expected parallel-but-bounded restore PUTs, max in-flight was {handler.MaxConcurrentRestores}");
    }

    // ── 2. first failure in TARGET order wins, all restores still run ────

    [Fact]
    public async Task Hue_Flash_CycleFailures_ReportFirstInTargetOrderAndRestoreEveryLight()
    {
        // Lights 2 and 3 both fail the flash PUT with distinct bridge
        // descriptions; light 3 fails FIRST in wall-clock (light 2 is
        // delayed). The flash must report the first failure in target
        // order (light 2), sanitized, attempt the whole cycle, issue no
        // further cycles, and restore every light exactly once.
        var handler = new FakeHueHandler(
            flashDelayMs: 0,
            restoreDelayMs: 0,
            flashErrorById: new Dictionary<string, string>
            {
                ["2"] = "first target failure",
                ["3"] = "second target failure",
            },
            flashDelayById: new Dictionary<string, int> { ["2"] = 250 });
        var client = new HueLightsClient(() => HueConfig(["1", "2", "3"]), handler);

        var result = await client.FlashAsync("#FF00AA", times: 3, intervalMs: 50);

        Assert.StartsWith("❌", result);
        Assert.Contains("Hue flash failed", result, StringComparison.Ordinal);
        Assert.Contains("first target failure", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("second target failure", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Flashed", result, StringComparison.Ordinal);
        // The whole first cycle was attempted (all 3 lights), and the
        // failure stopped any further cycles despite times: 3.
        Assert.Equal(3, handler.FlashPuts.Count);
        // Finally-restore ran for every target, exactly once each.
        Assert.Equal(3, handler.RestorePuts.Count);
        Assert.Equal(
            ["1", "2", "3"],
            handler.RestorePuts.Select(p => LightIdOf(p.Url)).OrderBy(id => id, StringComparer.Ordinal).ToArray());
    }

    // ── 3. restore failure count is exact under parallel restores ────────

    [Fact]
    public async Task Hue_Flash_RestoreFailures_CountIsExactAndEveryRestoreAttempted()
    {
        // Restores for lights 2 and 4 are rejected; 1 and 3 succeed.
        // All 4 restores are attempted — proved parallel-but-bounded by
        // the gated sentinel (issue #417: all 4 held in flight before
        // any completes, never by a delay window) — and the reported
        // count is exactly 2.
        var handler = new FakeHueHandler(
            flashDelayMs: 0,
            restoreDelayMs: 0,
            restoreErrorIds: new HashSet<string> { "2", "4" },
            gateRestorePuts: true);
        var client = new HueLightsClient(() => HueConfig(["1", "2", "3", "4"]), handler);

        var flashTask = client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);
        try
        {
            await handler.FourthRestorePutStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(4, handler.RestorePuts.Count);
            Assert.Equal(4, handler.CurrentInFlightRestorePuts);
        }
        finally
        {
            handler.ReleaseRestorePuts.TrySetResult();
        }

        var result = await flashTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Contains("Flashed 4 light(s) 1x", result, StringComparison.Ordinal);
        Assert.Contains("(2 restore(s) failed)", result, StringComparison.Ordinal);
        Assert.Equal(4, handler.RestorePuts.Count);
        Assert.Equal(
            ["1", "2", "3", "4"],
            handler.RestorePuts.Select(p => LightIdOf(p.Url)).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.True(handler.MaxConcurrentRestores >= 2 && handler.MaxConcurrentRestores <= 4,
            $"expected parallel-but-bounded restore PUTs, max in-flight was {handler.MaxConcurrentRestores}");
    }

    // ── 4. abort honoured mid-cycle: queued PUTs never issue ─────────────

    [Fact]
    public async Task Hue_Flash_AbortFlippedMidCycle_QueuedPutsNeverIssueAndRestoresRun()
    {
        // 8 lights: the first bounded wave (4) flash PUTs are gated in
        // flight; the provider kill flips while they are in flight.
        // The 4 queued PUTs must never issue, no further cycles run,
        // the flash reports the stop (not "Flashed"), and the
        // finally-restore runs for every target.
        var handler = new FakeHueHandler(flashDelayMs: 0, restoreDelayMs: 0, gateFlashPuts: true);
        var aborted = false;
        var client = new HueLightsClient(
            () => HueConfig(["1", "2", "3", "4", "5", "6", "7", "8"]),
            handler,
            shouldAbort: () => Task.FromResult(aborted));

        var flashTask = client.FlashAsync("#FF00AA", times: 3, intervalMs: 50);
        try
        {
            // Wait until the bounded first wave is actually in flight
            // (a strictly sequential client can never get here: only
            // one PUT is ever in flight, so this wait times out).
            await handler.FourthFlashPutStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            aborted = true;
        }
        finally
        {
            handler.ReleaseFlashPuts.TrySetResult();
        }

        var result = await flashTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.StartsWith("⚠️", result);
        Assert.Contains("stopped", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Flashed", result, StringComparison.Ordinal);
        // Exactly the in-flight wave was issued; queued PUTs honoured
        // the mid-cycle abort and were never sent.
        Assert.Equal(4, handler.FlashPuts.Count);
        // Finally-restore still ran for every target.
        Assert.Equal(8, handler.RestorePuts.Count);
    }

    private static string LightIdOf(string url)
    {
        // .../lights/{id}/state
        var lightsAt = url.IndexOf("/lights/", StringComparison.Ordinal) + "/lights/".Length;
        var stateAt = url.IndexOf("/state", lightsAt, StringComparison.Ordinal);
        return url[lightsAt..stateAt];
    }

    // ── fake ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Thread-safe Hue fake: GETs answer immediately; PUTs are recorded,
    /// optionally delayed per phase/per light, optionally error-in-200
    /// per light, and optionally gated (flash and/or restore PUTs held
    /// until released — the #417 sentinel: a bounded wave accumulates
    /// in flight before any completes). In-flight maxima and current
    /// in-flight counts are tracked separately for flash vs restore PUTs.
    /// </summary>
    private sealed class FakeHueHandler : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<(string Url, string? Body)> _flashPuts = [];
        private readonly List<(string Url, string? Body)> _restorePuts = [];
        private readonly int _flashDelayMs;
        private readonly int _restoreDelayMs;
        private readonly IReadOnlyDictionary<string, string> _flashErrorById;
        private readonly IReadOnlyDictionary<string, int> _flashDelayById;
        private readonly HashSet<string> _restoreErrorIds;
        private readonly bool _gateFlashPuts;
        private readonly bool _gateRestorePuts;
        private int _inFlightFlash;
        private int _maxFlash;
        private int _inFlightRestore;
        private int _maxRestore;

        public FakeHueHandler(
            int flashDelayMs,
            int restoreDelayMs,
            IReadOnlyDictionary<string, string>? flashErrorById = null,
            IReadOnlyDictionary<string, int>? flashDelayById = null,
            HashSet<string>? restoreErrorIds = null,
            bool gateFlashPuts = false,
            bool gateRestorePuts = false)
        {
            _flashDelayMs = flashDelayMs;
            _restoreDelayMs = restoreDelayMs;
            _flashErrorById = flashErrorById ?? new Dictionary<string, string>();
            _flashDelayById = flashDelayById ?? new Dictionary<string, int>();
            _restoreErrorIds = restoreErrorIds ?? [];
            _gateFlashPuts = gateFlashPuts;
            _gateRestorePuts = gateRestorePuts;
        }

        public TaskCompletionSource ReleaseFlashPuts { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FourthFlashPutStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseRestorePuts { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FourthRestorePutStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int MaxConcurrentFlashPuts => Volatile.Read(ref _maxFlash);
        public int MaxConcurrentRestores => Volatile.Read(ref _maxRestore);

        public int CurrentInFlightFlashPuts => Volatile.Read(ref _inFlightFlash);
        public int CurrentInFlightRestorePuts => Volatile.Read(ref _inFlightRestore);

        public List<(string Url, string? Body)> FlashPuts
        {
            get { lock (_gate) return _flashPuts.Where(p => IsFlash(p.Body)).ToList(); }
        }

        public List<(string Url, string? Body)> RestorePuts
        {
            get { lock (_gate) return _restorePuts.Where(p => IsRestore(p.Body)).ToList(); }
        }

        private static void ObserveMax(ref int slot, int value)
        {
            int seen;
            while (value > (seen = Volatile.Read(ref slot)))
            {
                if (Interlocked.CompareExchange(ref slot, value, seen) == seen)
                    break;
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();

            if (request.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"state":{"on":true,"xy":[0.3,0.3],"bri":200}}""",
                        Encoding.UTF8, "application/json"),
                };
            }

            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var isRestore = IsRestore(body);
            var id = LightIdOf(url);

            if (isRestore)
            {
                var inFlightRestore = Interlocked.Increment(ref _inFlightRestore);
                ObserveMax(ref _maxRestore, inFlightRestore);
                lock (_gate)
                    _restorePuts.Add((url, body));
                if (inFlightRestore == 4)
                    FourthRestorePutStarted.TrySetResult();
            }
            else
            {
                var inFlight = Interlocked.Increment(ref _inFlightFlash);
                ObserveMax(ref _maxFlash, inFlight);
                lock (_gate)
                    _flashPuts.Add((url, body));
                if (inFlight == 4)
                    FourthFlashPutStarted.TrySetResult();
            }

            try
            {
                if (!isRestore && _gateFlashPuts)
                    await ReleaseFlashPuts.Task.ConfigureAwait(false);

                if (isRestore && _gateRestorePuts)
                    await ReleaseRestorePuts.Task.ConfigureAwait(false);

                var delayMs = isRestore
                    ? _restoreDelayMs
                    : (_flashDelayById.TryGetValue(id, out var perLight) ? perLight : _flashDelayMs);
                if (delayMs > 0)
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);

                if (!isRestore && _flashErrorById.TryGetValue(id, out var description))
                {
                    var json = "[{\"error\":{\"type\":1,\"description\":\"" + description + "\"}}]";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(json, Encoding.UTF8, "application/json"),
                    };
                }

                if (isRestore && _restoreErrorIds.Contains(id))
                {
                    var json = "[{\"error\":{\"type\":1,\"description\":\"restore rejected for light " + id + "\"}}]";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(json, Encoding.UTF8, "application/json"),
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", Encoding.UTF8, "application/json"),
                };
            }
            finally
            {
                if (isRestore)
                    Interlocked.Decrement(ref _inFlightRestore);
                else
                    Interlocked.Decrement(ref _inFlightFlash);
            }
        }
    }
}
