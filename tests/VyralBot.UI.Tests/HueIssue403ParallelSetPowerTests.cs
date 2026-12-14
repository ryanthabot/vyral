using System.Net;
using System.Net.Http;
using System.Text;
using VyralBot.Integrations.Lights;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #403 — follow-up from the PR #400 review: <see cref="HueLightsClient.SetPowerAsync"/>
/// still issues its per-light power PUTs strictly sequentially (one bridge
/// RTT at a time), even though #394 parallelised the flash cycle PUTs and
/// restores and #216/#351 parallelised the snapshot reads, all bounded at
/// <c>MaxConcurrentPriorReads</c> (4).
///
/// These tests pin the required fix shape: the SetPower PUTs run with the
/// same bounded concurrency (4, semaphore <c>MaxConcurrentPriorReads</c>),
/// preserving the issue #191 partial-state semantics exactly — the same
/// switched/restored/not-attempted count tail (<c>PartialCountsSuffix</c>),
/// every successfully switched light restored to its pre-batch power on
/// abort/failure, lights never yet issued never attempted after an abort,
/// the first failure in TARGET order reported (sanitized, via
/// <c>SafeFailureReason</c>) when a queued PUT failure is what surfaces,
/// and abort precedence mirroring the #394 flash cycle (a mid-batch abort
/// — provider flip, caller cancellation, or an OCE whose re-probe finds
/// an abort reason — wins over same-batch PUT failures; a timeout-shaped
/// OCE with no abort reason falls through to the first failure in target
/// order, exactly as a timed-out sequential PUT reported before).
/// </summary>
public class HueIssue403ParallelSetPowerTests
{
    private const string BridgeIp = "192.168.1.2";
    private const string AppKey = "HUEAPPKEY99";

    private static Task<(string? BridgeIp, string? AppKey, IReadOnlyList<string> LightIds)> HueConfig(
        IReadOnlyList<string> ids) =>
        Task.FromResult<(string? BridgeIp, string? AppKey, IReadOnlyList<string> LightIds)>(
            (BridgeIp, AppKey, ids));

    // ── 1. SetPower PUTs are parallel and bounded, not sequential ────────

    [Fact]
    public async Task Hue_SetPower_GatedPuts_ProveParallelBounded_NotSequential()
    {
        // Issue #417: the proof is a gated sentinel, not a wall-clock
        // window. The first bounded wave of switch PUTs is held in flight
        // (none can complete) until the test observes it: exactly 4 PUTs
        // issued and in flight before any completes proves parallelism
        // (>= 2) and the bound (<= 4) deterministically, however long
        // scheduling took to get there under full-suite load. A strictly
        // sequential client can never reach 4 in flight, so the wait
        // times out (diagnostic backstop only — no elapsed asserted).
        var ids = new[] { "1", "2", "3", "4", "5", "6", "7", "8" };
        var handler = new FakePowerHueHandler(switchDelayMs: 0, gateSwitchPuts: true);
        var client = new HueLightsClient(() => HueConfig(ids), handler);

        var powerTask = client.SetPowerAsync(true);
        try
        {
            await handler.FourthSwitchPutStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Sentinel moment: the bounded wave is in flight, nothing has
            // completed, and no 5th PUT has been issued yet.
            Assert.Equal(4, handler.SwitchPuts.Count);
            Assert.Equal(4, handler.CurrentInFlightSwitchPuts);
            Assert.True(handler.MaxConcurrentSwitchPuts >= 2 && handler.MaxConcurrentSwitchPuts <= 4,
                $"expected parallel-but-bounded SetPower PUTs, max in-flight was {handler.MaxConcurrentSwitchPuts}");
        }
        finally
        {
            handler.ReleaseSwitchPuts.TrySetResult();
        }

        var result = await powerTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("💡 Lights on.", result);
        Assert.Equal(8, handler.SwitchPuts.Count);
        Assert.True(handler.MaxConcurrentSwitchPuts >= 2 && handler.MaxConcurrentSwitchPuts <= 4,
            $"expected parallel-but-bounded SetPower PUTs, max in-flight was {handler.MaxConcurrentSwitchPuts}");
        Assert.Empty(handler.RestorePuts);
    }

    // ── 1b. #417 regression: gated proof survives staggered starts ────────

    [Fact]
    public async Task Hue_SetPower_GatedPutsUnderStaggeredStarts_ProveParallelBounded()
    {
        // Issue #417 regression: PUT handler entries are staggered 400ms
        // apart — wider than the old proof's 300ms slow-PUT window, under
        // which the max-in-flight/elapsed asserts failed (max = 1) even
        // though the client issued concurrently (see the reproduction
        // probe run for #417). The gated sentinel holds each PUT open
        // until released, so the staggered entries still accumulate to
        // 4 in flight before any completes: parallelism is proved by
        // overlap, never by a delay window expiring first.
        var handler = new FakePowerHueHandler(
            switchDelayMs: 0, gateSwitchPuts: true, switchEntryStaggerMs: 400);
        var client = new HueLightsClient(() => HueConfig(["1", "2", "3", "4"]), handler);

        var powerTask = client.SetPowerAsync(true);
        try
        {
            await handler.FourthSwitchPutStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(4, handler.SwitchPuts.Count);
            Assert.Equal(4, handler.CurrentInFlightSwitchPuts);
            Assert.True(handler.MaxConcurrentSwitchPuts >= 2 && handler.MaxConcurrentSwitchPuts <= 4,
                $"expected parallel-but-bounded SetPower PUTs, max in-flight was {handler.MaxConcurrentSwitchPuts}");
        }
        finally
        {
            handler.ReleaseSwitchPuts.TrySetResult();
        }

        var result = await powerTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("💡 Lights on.", result);
        Assert.Equal(4, handler.SwitchPuts.Count);
        Assert.Empty(handler.RestorePuts);
    }

    // ── 2. mixed success/failure: counts + first failure in target order ─

    [Fact]
    public async Task Hue_SetPower_MixedFailures_CountsSwitchedRestoredUnattemptedAndReportsFirstFailureInTargetOrder()
    {
        // Lights 2 and 4 fail with distinct bridge descriptions; light 4
        // fails FIRST in wall-clock (light 2 is delayed). Lights 1, 3, 5
        // switch successfully and must be restored to their pre-batch OFF
        // state. The report must name the first failure in TARGET order
        // (light 2), sanitized, with the exact #191 counts: 3 switched,
        // 3 restored, 2 not attempted (the two failed lights).
        var handler = new FakePowerHueHandler(
            switchDelayMs: 0,
            switchErrorById: new Dictionary<string, string>
            {
                ["2"] = "first target failure",
                ["4"] = "second target failure",
            },
            switchDelayById: new Dictionary<string, int> { ["2"] = 250 });
        var client = new HueLightsClient(() => HueConfig(["1", "2", "3", "4", "5"]), handler);

        var result = await client.SetPowerAsync(true);

        Assert.StartsWith("❌", result);
        Assert.Contains("Hue power switch failed", result, StringComparison.Ordinal);
        Assert.Contains("first target failure", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("second target failure", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Lights on.", result, StringComparison.Ordinal);
        Assert.Contains("3 of 5", result, StringComparison.Ordinal);
        Assert.Contains("3 restored", result, StringComparison.Ordinal);
        Assert.Contains("2 not attempted", result, StringComparison.Ordinal);

        // Every light was attempted exactly once under the bounded batch.
        Assert.Equal(
            ["1", "2", "3", "4", "5"],
            handler.SwitchPuts.Select(p => LightIdOf(p.Url)).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        // Exactly the successfully switched lights were restored, each once,
        // back to their pre-batch power (OFF).
        Assert.Equal(
            ["1", "3", "5"],
            handler.RestorePuts.Select(p => LightIdOf(p.Url)).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.All(handler.RestorePuts, p => Assert.Equal("{\"on\":false}", p.Body));
    }

    // ── 3. abort mid-batch: queued PUTs never issue, counts honest ───────

    [Fact]
    public async Task Hue_SetPower_AbortFlippedMidBatch_QueuedPutsNeverIssue_InFlightSwitchedRestoredAndCounted()
    {
        // 8 lights: the first bounded wave (4) switch PUTs are gated in
        // flight; the provider kill flips while they are in flight. The 4
        // queued PUTs must never issue (each re-probes the abort check
        // after acquiring its semaphore slot), the in-flight 4 complete
        // and are then restored, and the counts say exactly that: 4 of 8
        // switched, 4 restored, 4 not attempted.
        var handler = new FakePowerHueHandler(switchDelayMs: 0, gateSwitchPuts: true);
        var aborted = false;
        var client = new HueLightsClient(
            () => HueConfig(["1", "2", "3", "4", "5", "6", "7", "8"]),
            handler,
            shouldAbort: () => Task.FromResult(aborted));

        var powerTask = client.SetPowerAsync(true);
        try
        {
            // Wait until the bounded first wave is actually in flight
            // (a strictly sequential client can never get here: only one
            // PUT is ever in flight, so this wait times out).
            await handler.FourthSwitchPutStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            aborted = true;
        }
        finally
        {
            handler.ReleaseSwitchPuts.TrySetResult();
        }

        var result = await powerTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.StartsWith("⚠️", result);
        Assert.Contains("stopped", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Lights on.", result, StringComparison.Ordinal);
        Assert.Contains("4 of 8", result, StringComparison.Ordinal);
        Assert.Contains("4 restored", result, StringComparison.Ordinal);
        Assert.Contains("4 not attempted", result, StringComparison.Ordinal);

        // Exactly the in-flight wave was issued; queued lights 5-8 were
        // never attempted after the flip.
        Assert.Equal(4, handler.SwitchPuts.Count);
        Assert.DoesNotContain(handler.SwitchPuts,
            p => LightIdOf(p.Url) is "5" or "6" or "7" or "8");
        // The 4 switched lights were restored to their pre-batch OFF state.
        Assert.Equal(4, handler.RestorePuts.Count);
        Assert.All(handler.RestorePuts, p => Assert.Equal("{\"on\":false}", p.Body));
        Assert.Equal(
            handler.SwitchPuts.Select(p => LightIdOf(p.Url)).OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            handler.RestorePuts.Select(p => LightIdOf(p.Url)).OrderBy(id => id, StringComparer.Ordinal).ToArray());
    }

    // ── 4. caller cancellation mid-batch is honoured under the batch ─────

    [Fact]
    public async Task Hue_SetPower_CallerCancelledMidBatch_QueuedNeverIssueAndCountsHonest()
    {
        // 8 lights, first wave gated in flight (the gate awaits the caller
        // token, so cancellation faults the in-flight PUTs with OCEs and
        // the queued PUTs never issue). The batch must report the caller
        // cancellation as the stopped string (abort re-probe, mirroring
        // the #394 flash cycle), with 0 switched / 8 not attempted and no
        // restore PUTs — never a false "Lights on.".
        var handler = new FakePowerHueHandler(switchDelayMs: 0, gateSwitchPuts: true);
        var client = new HueLightsClient(
            () => HueConfig(["1", "2", "3", "4", "5", "6", "7", "8"]), handler);
        using var cts = new CancellationTokenSource();

        var powerTask = client.SetPowerAsync(true, cts.Token);
        try
        {
            await handler.FourthSwitchPutStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cts.Cancel();
        }
        finally
        {
            handler.ReleaseSwitchPuts.TrySetResult();
        }

        var result = await powerTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.StartsWith("⚠️", result);
        Assert.Contains("stopped", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cancelled", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("0 of 8", result, StringComparison.Ordinal);
        Assert.Contains("8 not attempted", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Lights on.", result, StringComparison.Ordinal);
        Assert.Equal(4, handler.SwitchPuts.Count);
        Assert.Empty(handler.RestorePuts);
    }

    // ── 5. every PUT fails: first failure in target order, no suffix ─────

    [Fact]
    public async Task Hue_SetPower_AllPutsFail_ReportsFirstFailureInTargetOrderWithoutPartialSuffixOrRestores()
    {
        // All three PUTs fail; light 1's description is the first in target
        // order even though lights 2 and 3 fail faster in wall-clock. With
        // zero lights switched there is no partial state to report: the
        // bare failure string (exactly as the sequential version reported
        // a first-PUT failure), no count suffix, and no restore PUTs.
        var handler = new FakePowerHueHandler(
            switchDelayMs: 0,
            switchErrorById: new Dictionary<string, string>
            {
                ["1"] = "first target failure",
                ["2"] = "later failure two",
                ["3"] = "later failure three",
            },
            switchDelayById: new Dictionary<string, int> { ["1"] = 200 });
        var client = new HueLightsClient(() => HueConfig(["1", "2", "3"]), handler);

        var result = await client.SetPowerAsync(true);

        Assert.StartsWith("❌", result);
        Assert.Contains("Hue power switch failed", result, StringComparison.Ordinal);
        Assert.Contains("first target failure", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("later failure", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not attempted", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Lights on.", result, StringComparison.Ordinal);
        Assert.Equal(3, handler.SwitchPuts.Count);
        Assert.Empty(handler.RestorePuts);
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
    /// Thread-safe Hue fake for power batches: GETs answer immediately with
    /// every light's pre-batch state OFF (<paramref name="priorOn"/> false),
    /// so for an on-batch the switch body is <c>{"on":true}</c> and every
    /// restore body is <c>{"on":false}</c> — the partition the assertions
    /// rely on. Switch PUTs are recorded, optionally delayed per
    /// light/effect-wide, optionally error-in-200 per light, and optionally
    /// gated (held until released; the gate honours the request token so a
    /// caller cancellation faults in-flight PUTs). Restore PUTs are
    /// recorded and succeed immediately. The switch in-flight maximum is
    /// tracked so tests can pin bounded parallelism.
    /// <paramref name="switchEntryStaggerMs"/> optionally delays each
    /// switch PUT's entry (issue #417 regression) so starts arrive
    /// staggered wider than any slow-PUT delay window — the gated
    /// sentinel must still prove overlap.
    /// </summary>
    private sealed class FakePowerHueHandler(
        int switchDelayMs,
        IReadOnlyDictionary<string, string>? switchErrorById = null,
        IReadOnlyDictionary<string, int>? switchDelayById = null,
        bool gateSwitchPuts = false,
        bool priorOn = false,
        int switchEntryStaggerMs = 0) : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<(string Url, string? Body)> _switchPuts = [];
        private readonly List<(string Url, string? Body)> _restorePuts = [];
        private readonly IReadOnlyDictionary<string, string> _switchErrorById =
            switchErrorById ?? new Dictionary<string, string>();
        private readonly IReadOnlyDictionary<string, int> _switchDelayById =
            switchDelayById ?? new Dictionary<string, int>();
        private int _inFlightSwitch;
        private int _maxSwitch;
        private int _switchArrivals;

        public TaskCompletionSource ReleaseSwitchPuts { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FourthSwitchPutStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int MaxConcurrentSwitchPuts => Volatile.Read(ref _maxSwitch);

        public int CurrentInFlightSwitchPuts => Volatile.Read(ref _inFlightSwitch);

        public List<(string Url, string? Body)> SwitchPuts
        {
            get { lock (_gate) return _switchPuts.Where(p => p.Body == "{\"on\":true}").ToList(); }
        }

        public List<(string Url, string? Body)> RestorePuts
        {
            get { lock (_gate) return _restorePuts.Where(p => p.Body == "{\"on\":false}").ToList(); }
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
                var json = priorOn
                    ? """{"state":{"on":true,"xy":[0.3,0.3],"bri":200}}"""
                    : """{"state":{"on":false,"xy":[0.3,0.3],"bri":200}}""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }

            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var isSwitch = body == "{\"on\":true}";
            var id = LightIdOf(url);

            if (isSwitch)
            {
                if (switchEntryStaggerMs > 0)
                {
                    var arrival = Interlocked.Increment(ref _switchArrivals) - 1;
                    await Task.Delay(arrival * switchEntryStaggerMs, ct).ConfigureAwait(false);
                }

                var inFlight = Interlocked.Increment(ref _inFlightSwitch);
                ObserveMax(ref _maxSwitch, inFlight);
                lock (_gate)
                    _switchPuts.Add((url, body));
                if (inFlight == 4)
                    FourthSwitchPutStarted.TrySetResult();
            }
            else
            {
                lock (_gate)
                    _restorePuts.Add((url, body));
            }

            try
            {
                if (isSwitch && gateSwitchPuts)
                    await ReleaseSwitchPuts.Task.WaitAsync(ct).ConfigureAwait(false);

                if (isSwitch)
                {
                    var delayMs = _switchDelayById.TryGetValue(id, out var perLight) ? perLight : switchDelayMs;
                    if (delayMs > 0)
                        await Task.Delay(delayMs, ct).ConfigureAwait(false);

                    if (_switchErrorById.TryGetValue(id, out var description))
                    {
                        var json = "[{\"error\":{\"type\":1,\"description\":\"" + description + "\"}}]";
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(json, Encoding.UTF8, "application/json"),
                        };
                    }
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", Encoding.UTF8, "application/json"),
                };
            }
            finally
            {
                if (isSwitch)
                    Interlocked.Decrement(ref _inFlightSwitch);
            }
        }
    }
}
