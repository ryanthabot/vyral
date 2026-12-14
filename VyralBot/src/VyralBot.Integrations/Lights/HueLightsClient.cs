using System.Globalization;
using System.Text;
using System.Text.Json;

namespace VyralBot.Integrations.Lights;

/// <summary>
/// Controls Philips Hue lights over the local bridge API (no SDK).
/// Bridge credentials are re-read through <c>config</c> on every call so
/// settings changes apply without a restart. The optional
/// <c>shouldAbort</c> check is polled between flash toggles (and in ≤50ms
/// slices of the inter-cycle delay) so a mid-flash provider kill aborts the
/// loop promptly and restores the pre-flash state (issue #139); the
/// pre-flash snapshot GETs are likewise abort-polled (in-flight GETs are
/// cancelled when the check fires) under the same overall deadline as the
/// mid-SetPower priors snapshot (issue #309), and both snapshots read with
/// bounded concurrency (issue #351). The flash cycle PUTs and the
/// finally-restores likewise run with the same bounded concurrency
/// (issue #394) so a multi-light, multi-cycle flash does not stagger
/// across sequential bridge RTTs, preserving first-in-target-order
/// failure reporting, abort precedence and the exact restore count.
/// The SetPower PUTs likewise run with the same bounded concurrency
/// (issue #403) under the same abort/failure semantics, preserving the
/// issue #191 switched/restored/not-attempted counts for the lights
/// actually switched.
/// Every bridge response body is read
/// through a bounded stream copy (issue #351) so a buggy/hostile bridge
/// cannot make the client buffer an unbounded body. Flash/SetPower return result
/// strings for those failures — and for a cancelled caller token, which
/// the abort poll reports as a stopped string (an
/// <see cref="OperationCanceledException"/> from an in-flight request
/// is re-probed for an abort reason: with one it reports the stopped
/// string, without one — e.g. an HttpClient timeout — the sanitized
/// failure string) — rather
/// than throwing; <see cref="GetLightsAsync"/> is the throwing member
/// (sanitized <see cref="InvalidOperationException"/>).
/// </summary>
public sealed class HueLightsClient(
    Func<Task<(string? BridgeIp, string? AppKey, IReadOnlyList<string> LightIds)>> config,
    HttpMessageHandler? handler = null,
    Func<int>? defaultFlashTimes = null,
    Func<Task<bool>>? shouldAbort = null) : ILightsClient
{
    public const string UnconfiguredMessage = "⚠️ Hue bridge is not configured (set it in Settings → Stream FX).";

    /// <summary>Fail-fast refusal when the configured bridge address is not a bare host/IP (issue #108).</summary>
    public const string InvalidBridgeIpMessage = "⚠️ Hue bridge address invalid — set a bare IP or hostname (no http://, path or port) in Settings → Stream FX.";

    /// <summary>Allow-list refusal: an empty Hue light selection controls nothing — never every light on the bridge.</summary>
    public const string NoLightsSelectedMessage =
        "⚠️ No lights selected for Stream FX — pick lights in Settings → Stream FX (an empty selection controls nothing).";

    /// <summary>
    /// Dot-segment refusal (issue #260): a light id that is — or decodes to —
    /// a "." / ".." (all-dots) path segment must never reach the bridge path,
    /// where it would be normalized away and steer the credentialed request
    /// off <c>/lights/{id}</c>. Escaping alone cannot stop this: dots are
    /// unreserved, so <c>Uri.EscapeDataString(".")</c> is still ".".
    /// </summary>
    public const string InvalidLightIdMessage =
        "⚠️ Hue light id invalid — dot-segment light ids ('.', '..') are refused; pick lights in Settings → Stream FX.";

    /// <summary>
    /// Generic failure reason for transport/parse failures (issue #216):
    /// the raw exception message is never echoed into a result string (and
    /// from there into chat or logs) because it routinely embeds the
    /// request URI — with the app key in a path segment — plus credentials,
    /// local paths and control chars, the same material the lights gate
    /// stopped echoing in issue #191. Only Hue error-in-200 bridge
    /// descriptions are surfaced, and only after scrubbing (see
    /// <see cref="SanitizeBridgeDescription"/>).
    /// </summary>
    internal const string BridgeUnreachableReason =
        "the Hue bridge could not be reached (check the bridge IP and app key in Settings → Stream FX)";

    /// <summary>
    /// Bounded concurrency shared by the snapshot reads (the mid-SetPower
    /// priors snapshot, issue #216; the pre-flash originals snapshot,
    /// issue #351), the flash cycle PUTs and finally-restores (issue
    /// #394) and — since issue #403 — the SetPower PUTs, so bridge load
    /// on the write paths is identical to what the snapshot reads
    /// already shipped.
    /// </summary>
    internal const int MaxConcurrentPriorReads = 4;

    /// <summary>
    /// Byte cap for a Hue bridge response body (issue #351): legitimate
    /// bridge payloads are tiny (a single light's state is a few hundred
    /// bytes; the full <c>/lights</c> list for every light on a bridge
    /// fits comfortably in tens of KB), so 1 MiB is generous headroom.
    /// A body past the cap aborts the read and throws, which the callers'
    /// existing sanitization collapses to the generic bridge-unreachable
    /// failure — the body is never buffered whole first.
    /// </summary>
    internal const int MaxResponseBodyBytes = 1024 * 1024;

    /// <summary>
    /// Per-request deadline covering BOTH the send (headers) and the
    /// bounded body read (issues #351/#424): one linked CTS per request
    /// (<see cref="CreateRequestDeadlineCts"/>) so a bridge that answers
    /// headers at 4.9s and then trickles the body cannot stack a fresh
    /// body window on top of the send window (&asymp;9.9s/request before
    /// #424). This also bounds the <see cref="CancellationToken.None"/>
    /// restore PUTs, whose caller token never fires.
    /// </summary>
    private static readonly TimeSpan ResponseBodyReadTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The one deadline CTS for a single bridge request (issue #424):
    /// linked to the caller's token (or a snapshot deadline token) with
    /// <see cref="ResponseBodyReadTimeout"/> applied ONCE, at request
    /// start. The same token drives the send and the body read, so the
    /// total wait per request is one window, never send-window plus
    /// body-window. Callers dispose it when the request (send + body)
    /// is done.
    /// </summary>
    private static CancellationTokenSource CreateRequestDeadlineCts(CancellationToken ct)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ResponseBodyReadTimeout);
        return deadline;
    }

    /// <summary>
    /// Overall deadline for a whole snapshot (issues #216/#309): one
    /// dead-bridge timeout's worth of waiting, never one per light. Bounds
    /// both the mid-SetPower priors snapshot and the pre-flash originals
    /// snapshot in <see cref="FlashAsync"/>.
    /// </summary>
    internal static readonly TimeSpan PriorSnapshotDeadline = TimeSpan.FromSeconds(5);

    // A missing bridge / wrong IP must fail fast — the default HttpClient
    // timeout is 100s, and stacked triggers against a dead bridge would pile
    // up hung requests for minutes.
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(5) };
    private readonly HttpClient _http = handler is null
        ? SharedHttp
        : new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

    public async Task<string> FlashAsync(string? hexColor, int times, int intervalMs, CancellationToken ct = default, bool settingsManualTest = false)
    {
        var (bridgeIp, appKey, lightIds) = await config().ConfigureAwait(false);
        bridgeIp = bridgeIp?.Trim();
        if (!IsConfigured(bridgeIp, appKey)) return UnconfiguredMessage;
        if (!IsValidBridgeIp(bridgeIp)) return InvalidBridgeIpMessage;
        try
        {
            // Validate before touching the network so bad colors never flash halfway.
            double[]? xy = hexColor is null ? null : RgbToXy(hexColor);

            var targets = await ResolveTargetsAsync(bridgeIp!, appKey!, lightIds, ct, settingsManualTest).ConfigureAwait(false);
            if (targets.Count == 0) return NoLightsSelectedMessage;
            // Dot-segment ids are refused before any per-light HTTP call
            // (issue #260) — the whole batch, so a mixed selection never
            // flashes the valid lights first and then hits the bad id.
            if (targets.Any(IsDotSegmentLightId)) return InvalidLightIdMessage;

            times = Math.Clamp(times <= 0 ? (defaultFlashTimes ?? (() => 5))() : times, 1, 20);
            intervalMs = Math.Clamp(intervalMs < 50 ? 250 : intervalMs, 50, 5000);

            // Snapshot each target's raw state so the original look can be restored.
            // Abort-polled under an overall deadline (issue #309), like the
            // mid-SetPower priors snapshot: a provider flip mid-snapshot
            // cancels the in-flight GET instead of sitting out the rest of
            // the sequential reads. Nothing has been toggled yet at this
            // point, so an abort here needs no restore PUTs.
            var (originals, snapshotAbortReason) =
                await SnapshotOriginalsForFlashAsync(bridgeIp!, appKey!, targets, ct).ConfigureAwait(false);
            if (snapshotAbortReason is not null)
                return $"⚠️ Hue flash stopped — {snapshotAbortReason}; no lights were toggled.";

            var restoreFailureCount = 0;
            // Mid-flash kill (issue #139): the abort check is polled between
            // toggles — before each cycle and inside each cycle PUT task
            // (issue #394), and in ≤50ms slices of the inter-cycle delay —
            // so saving Provider=None aborts the running flash promptly
            // with no further toggles. LightsManager supplies the live
            // provider check via shouldAbort; a caller cancellation (ct)
            // aborts the same way. The finally restore below runs on
            // every path.
            string? abortReason = null;
            try
            {
                for (var cycle = 0; cycle < times && abortReason is null; cycle++)
                {
                    abortReason = await GetAbortReasonAsync(ct).ConfigureAwait(false);
                    if (abortReason is not null) break;

                    var body = FlashBody(xy);
                    // Bounded-parallel cycle PUTs (issue #394), mirroring
                    // the snapshot reads (#351): semaphore
                    // MaxConcurrentPriorReads keeps bridge load identical
                    // to the snapshot reads, and results land in indexed
                    // slots so target order — not completion order —
                    // decides the reported failure/abort. Each task
                    // re-probes the abort check after acquiring its slot,
                    // so a kill landing mid-cycle is honoured by every
                    // queued PUT (never issued) while in-flight PUTs
                    // complete, exactly as the sequential per-PUT probe
                    // behaved for the lights it had not reached yet.
                    var failures = new Exception?[targets.Count];
                    var abortReasons = new string?[targets.Count];
                    using var semaphore = new SemaphoreSlim(MaxConcurrentPriorReads);
                    var puts = targets.Select(async (id, index) =>
                    {
                        try
                        {
                            await semaphore.WaitAsync(ct).ConfigureAwait(false);
                            try
                            {
                                if (await GetAbortReasonAsync(ct).ConfigureAwait(false) is { } reason)
                                {
                                    abortReasons[index] = reason;
                                    return;
                                }
                                await PutStateAsync(bridgeIp!, appKey!, id, body, ct).ConfigureAwait(false);
                            }
                            finally
                            {
                                semaphore.Release();
                            }
                        }
                        catch (Exception ex)
                        {
                            // Recorded per-index instead of thrown
                            // immediately so target order decides which
                            // failure the flash reports.
                            failures[index] = ex;
                        }
                    }).ToArray();
                    await Task.WhenAll(puts).ConfigureAwait(false);

                    // Abort precedence (issue #394, mirroring the
                    // snapshot): a mid-cycle abort wins over any PUT
                    // failure recorded in the same cycle — the kill
                    // switch reporting takes precedence, and no further
                    // cycles run.
                    abortReason = abortReasons.FirstOrDefault(reason => reason is not null);
                    if (abortReason is not null) break;

                    var firstFailureIndex = Array.FindIndex(failures, failure => failure is not null);
                    if (firstFailureIndex >= 0)
                    {
                        // Caller cancellation (or a probe flip) surfacing
                        // only as OCEs from queued/in-flight PUTs wins
                        // the same way the snapshot's abort-poll
                        // cancellation does; a timeout-shaped OCE with
                        // no abort reason falls through to the first
                        // failure in target order, exactly as a timed-out
                        // sequential PUT reported before.
                        if (failures.Any(failure => failure is OperationCanceledException)
                            && await GetAbortReasonAsync(ct).ConfigureAwait(false) is { } lateAbortReason)
                        {
                            abortReason = lateAbortReason;
                            break;
                        }

                        throw failures[firstFailureIndex]!;
                    }

                    if (cycle < times - 1)
                        abortReason = await DelayUnlessAbortedAsync(intervalMs, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                // Best-effort restore even when a mid-loop PUT fails (or the
                // flash was cancelled) — otherwise the lights stay stuck in
                // the flash color/on state. One failed restore must not leave
                // the remaining lights stuck either. Restores run with the
                // same bounded concurrency as the cycle PUTs (issue #394):
                // every original is attempted on every path, failures are
                // counted per-index so the count stays exact, and no ct is
                // used — restore should run even while unwinding.
                var restoreFailures = new bool[originals.Count];
                using var restoreSemaphore = new SemaphoreSlim(MaxConcurrentPriorReads);
                var restores = originals.Select(async (entry, index) =>
                {
                    try
                    {
                        await restoreSemaphore.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                        try
                        {
                            await PutStateAsync(bridgeIp!, appKey!, entry.Id, RestoreBody(entry.State), CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            restoreSemaphore.Release();
                        }
                    }
                    catch (Exception)
                    {
                        // Count only (issue #216): the raw exception text
                        // must never be retained for display/logging — it
                        // may embed the request URI/app key.
                        restoreFailures[index] = true;
                    }
                }).ToArray();
                await Task.WhenAll(restores).ConfigureAwait(false);
                restoreFailureCount = restoreFailures.Count(failed => failed);
            }

            if (abortReason is not null)
            {
                var stopped = $"⚠️ Hue flash stopped — {abortReason}; previous light state restored.";
                return restoreFailureCount > 0
                    ? $"{stopped} ({restoreFailureCount} restore(s) failed)"
                    : stopped;
            }

            var message = $"💡 Flashed {targets.Count} light(s) {times}x.";
            return restoreFailureCount > 0
                ? $"{message} ({restoreFailureCount} restore(s) failed)"
                : message;
        }
        catch (FormatException)
        {
            return $"❌ Invalid color '{hexColor}'. Use #RRGGBB (for example #FF00AA).";
        }
        catch (Exception ex)
        {
            return $"❌ Hue flash failed: {SafeFailureReason(ex, bridgeIp, appKey)}";
        }
    }

    /// <summary>
    /// Batch power switch with mid-batch partial-state handling
    /// (issue #191): pre-batch power is snapshotted per light
    /// (best-effort), then the power PUTs run with bounded concurrency
    /// (issue #403, the same semaphore-<see cref="MaxConcurrentPriorReads"/>
    /// shape as the flash cycle PUTs in issue #394), each task re-probing
    /// the abort check after acquiring its slot so queued PUTs never
    /// issue after a mid-batch kill while in-flight PUTs complete. An
    /// abort/failure restores every light actually switched to its
    /// pre-batch power, lights never issued are not attempted, and the
    /// result counts switched / restored / not-attempted honestly — it
    /// never claims "Lights on/off." for a batch that did not complete.
    /// The reported failure is the first in target order (sanitized); a
    /// mid-batch abort wins over same-batch PUT failures, mirroring the
    /// flash cycle.
    /// </summary>
    public async Task<string> SetPowerAsync(bool on, CancellationToken ct = default, bool settingsManualTest = false)
    {
        var (bridgeIp, appKey, lightIds) = await config().ConfigureAwait(false);
        bridgeIp = bridgeIp?.Trim();
        if (!IsConfigured(bridgeIp, appKey)) return UnconfiguredMessage;
        if (!IsValidBridgeIp(bridgeIp)) return InvalidBridgeIpMessage;

        // Partial-state tracking (issue #191): every light actually
        // switched is recorded with its pre-batch power so a mid-batch
        // abort/failure can restore exactly those lights and report
        // honest switched/restored/not-attempted counts. Declared
        // outside the try so the catch path can restore too.
        var toggled = new List<(string Id, bool? PriorOn)>();
        var total = 0;
        try
        {
            var targets = await ResolveTargetsAsync(bridgeIp!, appKey!, lightIds, ct, settingsManualTest).ConfigureAwait(false);
            if (targets.Count == 0) return NoLightsSelectedMessage;
            // Same dot-segment refusal as flash (issue #260): before any
            // snapshot GET or power PUT touches the bridge.
            if (targets.Any(IsDotSegmentLightId)) return InvalidLightIdMessage;
            total = targets.Count;

            // Snapshot each target's pre-batch power BEFORE any toggle
            // (best-effort: a failed snapshot read records an unknown
            // prior instead of failing a batch that previously needed
            // no reads at all — see TryGetPriorOnAsync). Reads run with
            // bounded concurrency under an overall deadline (issue #216):
            // a dead bridge costs one deadline, not one timeout per light.
            var priors = await SnapshotPriorsAsync(bridgeIp!, appKey!, targets, ct).ConfigureAwait(false);

            var body = on ? "{\"on\":true}" : "{\"on\":false}";
            // Bounded-parallel power PUTs (issue #403), mirroring the
            // flash cycle PUTs (issue #394) and the snapshot reads
            // (#216/#351): the semaphore keeps bridge load identical to
            // the write paths that already shipped, and results land in
            // indexed slots so target order — not completion order —
            // decides the reported failure/abort and the #191 counts.
            // Each task re-probes the abort check after acquiring its
            // slot (the same mid-effect kill as the sequential loop,
            // issue #139): a provider flip landing mid-batch is honoured
            // by every queued PUT (never issued) while in-flight PUTs
            // complete, exactly as the sequential per-PUT probe behaved
            // for the lights it had not reached yet.
            var failures = new Exception?[priors.Count];
            var abortReasons = new string?[priors.Count];
            var switched = new bool[priors.Count];
            using var semaphore = new SemaphoreSlim(MaxConcurrentPriorReads);
            var puts = priors.Select(async (entry, index) =>
            {
                try
                {
                    await semaphore.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (await GetAbortReasonAsync(ct).ConfigureAwait(false) is { } reason)
                        {
                            abortReasons[index] = reason;
                            return;
                        }
                        await PutStateAsync(bridgeIp!, appKey!, entry.Id, body, ct).ConfigureAwait(false);
                        switched[index] = true;
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }
                catch (Exception ex)
                {
                    // Recorded per-index instead of thrown immediately so
                    // target order decides which failure is reported.
                    failures[index] = ex;
                }
            }).ToArray();
            await Task.WhenAll(puts).ConfigureAwait(false);

            // Every light actually switched, in target order (issue #191):
            // this is the restore set and the switched count for every
            // report below — the same counts the sequential batch
            // reported for the lights it had switched.
            for (var i = 0; i < priors.Count; i++)
                if (switched[i]) toggled.Add(priors[i]);

            // Abort precedence (issue #403, mirroring the #394 flash
            // cycle): a mid-batch abort wins over any PUT failure
            // recorded in the same batch — the kill switch reporting
            // takes precedence. Lights already switched are restored to
            // their pre-batch power (issue #191) — never silently left
            // half-applied, and the counts say exactly what happened.
            var abortReason = abortReasons.FirstOrDefault(reason => reason is not null);
            if (abortReason is not null)
            {
                var (restored, restoreFailures, unknownPriors) =
                    await RestoreToggledPowerAsync(bridgeIp!, appKey!, toggled).ConfigureAwait(false);
                return PowerStoppedMessage(abortReason, toggled.Count, total, restored, restoreFailures, unknownPriors);
            }

            var firstFailureIndex = Array.FindIndex(failures, failure => failure is not null);
            if (firstFailureIndex >= 0)
            {
                // Caller cancellation (or a probe flip) surfacing only as
                // OCEs from queued/in-flight PUTs wins the same way the
                // flash cycle does; a timeout-shaped OCE with no abort
                // reason falls through to the first failure in target
                // order, exactly as a timed-out sequential PUT reported
                // before.
                if (failures.Any(failure => failure is OperationCanceledException)
                    && await GetAbortReasonAsync(ct).ConfigureAwait(false) is { } lateAbortReason)
                {
                    var (restoredLate, restoreFailuresLate, unknownPriorsLate) =
                        await RestoreToggledPowerAsync(bridgeIp!, appKey!, toggled).ConfigureAwait(false);
                    return PowerStoppedMessage(lateAbortReason, toggled.Count, total, restoredLate, restoreFailuresLate, unknownPriorsLate);
                }

                // Failure mid-batch gets the same partial-state honesty
                // as the sequential catch path: restore the lights
                // already switched, then report the counts alongside the
                // sanitized first failure in target order — never a bare
                // failure that hides a half-applied batch. With nothing
                // switched the bare failure stands alone, as before.
                var message = $"❌ Hue power switch failed: {SafeFailureReason(failures[firstFailureIndex]!, bridgeIp, appKey)}";
                if (toggled.Count > 0)
                {
                    var (restored, restoreFailures, unknownPriors) =
                        await RestoreToggledPowerAsync(bridgeIp!, appKey!, toggled).ConfigureAwait(false);
                    message += PartialCountsSuffix(toggled.Count, total, restored, restoreFailures, unknownPriors);
                }
                return message;
            }

            return on ? "💡 Lights on." : "💡 Lights off.";
        }
        catch (Exception ex)
        {
            // Failure mid-batch gets the same partial-state honesty:
            // restore the lights already switched, then report counts
            // alongside the failure — never a bare failure that hides a
            // half-applied batch.
            var message = $"❌ Hue power switch failed: {SafeFailureReason(ex, bridgeIp, appKey)}";
            if (toggled.Count > 0)
            {
                var (restored, restoreFailures, unknownPriors) =
                    await RestoreToggledPowerAsync(bridgeIp!, appKey!, toggled).ConfigureAwait(false);
                message += PartialCountsSuffix(toggled.Count, total, restored, restoreFailures, unknownPriors);
            }
            return message;
        }
    }

    /// <summary>
    /// Pre-flash originals snapshot (issues #309/#351): per-light GETs read
    /// with bounded concurrency (<see cref="MaxConcurrentPriorReads"/>) under
    /// one overall deadline (<see cref="PriorSnapshotDeadline"/>), the same
    /// pattern and bound as the mid-SetPower priors snapshot, so a dead/slow
    /// bridge costs a single deadline instead of one HttpClient timeout per
    /// light — and a merely slow bridge costs ~N/4 rounds of latency instead
    /// of N. A background poll of the abort check (50ms slices, the same
    /// cadence as the inter-cycle delay poll) cancels the linked snapshot
    /// token, so a provider flip mid-snapshot stops promptly — even inside a
    /// single hanging GET — instead of after the remaining reads. Reads land
    /// in indexed slots so target order is preserved, and the first failure
    /// in target order throws exactly as the plain sequential snapshot did,
    /// keeping the flash failure reporting (issues #73/#216) unchanged; when
    /// the abort poll cancelled the reads, the abort reason is returned
    /// instead (nothing has been toggled yet, so the caller needs no restore).
    /// </summary>
    private async Task<(List<(string Id, JsonElement State)> Originals, string? AbortReason)>
        SnapshotOriginalsForFlashAsync(
            string bridgeIp, string appKey, IReadOnlyList<string> targets, CancellationToken ct)
    {
        using var snapshotCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        snapshotCts.CancelAfter(PriorSnapshotDeadline);
        var abortPoll = PollAbortIntoSnapshotAsync(snapshotCts, ct);
        try
        {
            // Already aborted before the snapshot starts: no GETs at all,
            // exactly as the sequential snapshot's pre-read probe did.
            if (await GetAbortReasonAsync(ct).ConfigureAwait(false) is { } preAbortReason)
                return ([], preAbortReason);

            var results = new JsonElement[targets.Count];
            var failures = new Exception?[targets.Count];
            using var semaphore = new SemaphoreSlim(MaxConcurrentPriorReads);
            var reads = targets.Select(async (id, index) =>
            {
                try
                {
                    await semaphore.WaitAsync(snapshotCts.Token).ConfigureAwait(false);
                    try
                    {
                        results[index] = await GetStateAsync(bridgeIp, appKey, id, snapshotCts.Token)
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }
                catch (Exception ex)
                {
                    // Recorded per-index instead of thrown immediately so
                    // target order — not completion order — decides which
                    // failure the flash reports.
                    failures[index] = ex;
                }
            }).ToArray();
            await Task.WhenAll(reads).ConfigureAwait(false);

            var firstFailureIndex = Array.FindIndex(failures, failure => failure is not null);
            if (firstFailureIndex >= 0)
            {
                // Abort-poll cancellation wins: when the snapshot token
                // fired because the abort check flipped (or the caller
                // cancelled), the reason is read back from the probe and
                // returned, mirroring the catch below. A deadline expiry
                // with no abort falls through to the first failure in
                // target order, which rethrows to FlashAsync's failure
                // string exactly like a timed-out GET did before.
                if (failures.Any(failure => failure is OperationCanceledException)
                    && await GetAbortReasonAsync(ct).ConfigureAwait(false) is { } abortReason)
                {
                    return ([], abortReason);
                }

                throw failures[firstFailureIndex]!;
            }

            var originals = new List<(string Id, JsonElement State)>(targets.Count);
            for (var i = 0; i < targets.Count; i++)
                originals.Add((targets[i], results[i]));
            return (originals, null);
        }
        catch (OperationCanceledException)
        {
            // The snapshot token fired: either the abort poll cancelled it
            // (provider flip / caller cancellation — rechecked here so the
            // reason is read from the probe, not from poll-shared state) or
            // the deadline expired, which rethrows to FlashAsync's failure
            // string exactly like a timed-out GET did before.
            if (await GetAbortReasonAsync(ct).ConfigureAwait(false) is { } abortReason)
                return ([], abortReason);
            throw;
        }
        finally
        {
            // Stop the poll before the token source is disposed at scope
            // exit. The poll is fully guarded, so awaiting it cannot mask
            // the snapshot outcome.
            snapshotCts.Cancel();
            try { await abortPoll.ConfigureAwait(false); }
            catch (Exception) { /* the poll never faults out */ }
        }
    }

    /// <summary>
    /// Snapshot abort poll (issue #309): probes the abort check in 50ms
    /// slices and cancels the snapshot token when it fires, interrupting
    /// an in-flight snapshot GET. The probe itself is the same single
    /// provider-only check the flash loop uses (issue #191) — never the
    /// full settings snapshot. All token touches stay inside the try so a
    /// dispose race ends the poll quietly instead of faulting it.
    /// </summary>
    private async Task PollAbortIntoSnapshotAsync(CancellationTokenSource snapshotCts, CancellationToken ct)
    {
        try
        {
            while (!snapshotCts.IsCancellationRequested)
            {
                if (await GetAbortReasonAsync(ct).ConfigureAwait(false) is not null)
                {
                    snapshotCts.Cancel();
                    return;
                }

                await Task.Delay(50, snapshotCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Snapshot token fired (deadline, caller cancellation, or the
            // finally-Cancel after a completed snapshot) while delaying.
        }
        catch (Exception)
        {
            // GetAbortReasonAsync already fail-closes probe faults into an
            // abort reason; anything reaching here (e.g. a disposed token)
            // simply stops the poll.
        }
    }

    /// <summary>
    /// Pre-batch power snapshot for every target (issues #191/#216):
    /// per-light priors read with bounded concurrency
    /// (<see cref="MaxConcurrentPriorReads"/>) under one overall deadline
    /// (<see cref="PriorSnapshotDeadline"/>), so a dead or slow bridge
    /// costs a single deadline instead of one HttpClient timeout per
    /// light before toggling starts. Best-effort per light exactly as
    /// the sequential snapshot was: a read that fails, is cancelled, or
    /// misses the deadline records an unknown prior (null), target order
    /// is preserved, and a cancelled caller still yields unknown priors
    /// (the toggle loop's abort check then reports the stop honestly).
    /// </summary>
    private async Task<List<(string Id, bool? PriorOn)>> SnapshotPriorsAsync(
        string bridgeIp, string appKey, IReadOnlyList<string> targets, CancellationToken ct)
    {
        var results = new bool?[targets.Count];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(PriorSnapshotDeadline);
        using var semaphore = new SemaphoreSlim(MaxConcurrentPriorReads);
        var reads = targets.Select(async (id, index) =>
        {
            try
            {
                await semaphore.WaitAsync(deadline.Token).ConfigureAwait(false);
                try
                {
                    results[index] = await TryGetPriorOnAsync(bridgeIp, appKey, id, deadline.Token)
                        .ConfigureAwait(false);
                }
                finally
                {
                    semaphore.Release();
                }
            }
            catch (Exception)
            {
                // Queued past the deadline (or caller cancelled): the
                // prior stays unknown rather than failing the batch.
                results[index] = null;
            }
        }).ToArray();
        await Task.WhenAll(reads).ConfigureAwait(false);

        var priors = new List<(string Id, bool? PriorOn)>(targets.Count);
        for (var i = 0; i < targets.Count; i++)
            priors.Add((targets[i], results[i]));
        return priors;
    }

    /// <summary>
    /// Best-effort pre-batch power snapshot for one light (issue #191):
    /// the light's current <c>on</c> state, or null when it cannot be
    /// read (bridge error, malformed/absent state, cancellation during
    /// the read). null means "previous state unknown" — such a light,
    /// if switched before an abort, is left as switched and counted as
    /// such instead of guessed at.
    /// </summary>
    private async Task<bool?> TryGetPriorOnAsync(string bridgeIp, string appKey, string id, CancellationToken ct)
    {
        try
        {
            var state = await GetStateAsync(bridgeIp, appKey, id, ct).ConfigureAwait(false);
            if (state.ValueKind == JsonValueKind.Object
                && state.TryGetProperty("on", out var onEl)
                && (onEl.ValueKind == JsonValueKind.True || onEl.ValueKind == JsonValueKind.False))
            {
                return onEl.ValueKind == JsonValueKind.True;
            }
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Restores every already-toggled light to its pre-batch power
    /// (issue #191), mirroring the flash finally-restore: no caller ct
    /// (restore runs even while unwinding a cancellation), one light's
    /// failed restore never blocks the remaining restores. Lights whose
    /// prior state was unknown are left as switched and counted
    /// separately. Returns (restored, failures, unknownPriors).
    /// </summary>
    private async Task<(int Restored, int Failures, int UnknownPriors)> RestoreToggledPowerAsync(
        string bridgeIp, string appKey, IReadOnlyList<(string Id, bool? PriorOn)> toggled)
    {
        // Bounded-parallel restore (issue #424), mirroring the flash
        // finally-restore (issue #394): the sequential loop paid one bridge
        // RTT per toggled light while unwinding a failed/aborted batch.
        // Unknown priors are counted without any PUT (exactly as before);
        // known priors restore under the same semaphore bound, failures
        // land in indexed slots, and the (restored, failures, unknown)
        // counts stay exact — every known prior is attempted exactly once,
        // and one failed restore never blocks the remaining restores.
        var unknown = toggled.Count(entry => entry.PriorOn is null);
        var known = toggled.Where(entry => entry.PriorOn is not null).ToList();
        var failures = new bool[known.Count];
        using var semaphore = new SemaphoreSlim(MaxConcurrentPriorReads);
        var restores = known.Select(async (entry, index) =>
        {
            try
            {
                await semaphore.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    var restoreBody = entry.PriorOn!.Value ? "{\"on\":true}" : "{\"on\":false}";
                    await PutStateAsync(bridgeIp, appKey, entry.Id, restoreBody, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                finally
                {
                    semaphore.Release();
                }
            }
            catch (Exception)
            {
                failures[index] = true;
            }
        }).ToArray();
        await Task.WhenAll(restores).ConfigureAwait(false);

        var failureCount = failures.Count(failed => failed);
        return (known.Count - failureCount, failureCount, unknown);
    }

    /// <summary>Honest mid-batch stop report (issue #191): switched/restored/not-attempted counts, never a success claim.</summary>
    private static string PowerStoppedMessage(
        string abortReason, int switched, int total, int restored, int restoreFailures, int unknownPriors) =>
        $"⚠️ Hue power switch stopped — {abortReason}." +
        PartialCountsSuffix(switched, total, restored, restoreFailures, unknownPriors);

    /// <summary>Shared partial-batch count tail for the stop/failure reports (issue #191).</summary>
    private static string PartialCountsSuffix(
        int switched, int total, int restored, int restoreFailures, int unknownPriors)
    {
        var suffix =
            $" {switched} of {total} light(s) switched before the stop; " +
            $"{restored} restored to their previous state; {total - switched} not attempted.";
        if (restoreFailures > 0)
            suffix += $" ({restoreFailures} restore(s) failed)";
        if (unknownPriors > 0)
            suffix += $" ({unknownPriors} switched light(s) left as switched — previous state unknown)";
        return suffix;
    }

    public async Task<List<LightInfo>> GetLightsAsync(CancellationToken ct = default)
    {
        var (bridgeIp, appKey, _) = await config().ConfigureAwait(false);
        bridgeIp = bridgeIp?.Trim();
        if (!IsConfigured(bridgeIp, appKey))
            throw new InvalidOperationException(UnconfiguredMessage);
        if (!IsValidBridgeIp(bridgeIp))
            throw new InvalidOperationException(InvalidBridgeIpMessage);
        try
        {
            return await GetLightsCoreAsync(bridgeIp!, appKey!, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Sanitized message and NO inner exception (issue #216): the
            // caller surfaces/logs this exception (Settings status +
            // LogError), and the raw transport exception embeds the
            // request URI with the app key in its message chain.
            throw new InvalidOperationException(
                $"❌ Could not load Hue lights: {SafeFailureReason(ex, bridgeIp, appKey)}");
        }
    }

    private static bool IsConfigured(string? bridgeIp, string? appKey) =>
        !string.IsNullOrWhiteSpace(bridgeIp) && !string.IsNullOrWhiteSpace(appKey);

    /// <summary>
    /// Bare-host/IP validation (issue #108): every Hue URL is built as
    /// <c>http://{bridgeIp}/api/…</c>, so a scheme, path, query, fragment,
    /// user-info (<c>@</c>) or port (<c>:</c>) in the configured value would
    /// steer credentialed requests off the intended bridge. Anything but a
    /// single host/IP token — one that round-trips as the URI host — is
    /// rejected before any request is sent. Surrounding whitespace is
    /// trimmed by callers first.
    /// </summary>
    internal static bool IsValidBridgeIp(string? bridgeIp)
    {
        var host = bridgeIp?.Trim();
        if (string.IsNullOrEmpty(host)) return false;
        if (host.IndexOfAny(['/','?','#','@',':','\\','%','[',']']) >= 0) return false;
        if (host.Any(char.IsWhiteSpace) || host.Any(char.IsControl)) return false;
        return Uri.TryCreate($"http://{host}", UriKind.Absolute, out var uri)
            && uri.Host.Length > 0
            && string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Dot-segment light-id check (issue #260): true when the id — at the raw
    /// form or after repeatedly percent-decoding it (so "%2e%2e",
    /// ".%2e" and double-encoded "%252e%252e" all count) — contains a path
    /// segment made only of dots (".", "..", "...", "....", …) when split on
    /// '/' or '\'. That covers pure dot-segments ("." / "..") and
    /// traversal-style ids ("....//", "a/../b", "%2e%2e%2f…") that could
    /// alter bridge path resolution if a server or intermediary decoded or
    /// normalized them. Normal ids are unaffected: real Hue ids are numeric,
    /// and dotted ids whose segments merely contain dots alongside other
    /// characters ("my.light.1", ".hidden", "1.2") are not dot-segments and
    /// keep escaping through as before (issue #108).
    /// </summary>
    internal static bool IsDotSegmentLightId(string? lightId)
    {
        if (string.IsNullOrEmpty(lightId)) return false;

        var decoded = lightId;
        for (var depth = 0; depth < 5; depth++)
        {
            if (ContainsDotSegment(decoded)) return true;

            string next;
            try
            {
                next = Uri.UnescapeDataString(decoded);
            }
            catch (UriFormatException)
            {
                return false;
            }

            if (string.Equals(next, decoded, StringComparison.Ordinal)) return false;
            decoded = next;
        }

        return ContainsDotSegment(decoded);
    }

    private static bool ContainsDotSegment(string value) =>
        value.Split('/', '\\')
            .Any(segment => segment.Length > 0 && segment.All(static c => c == '.'));

    /// <summary>
    /// Defense in depth at the per-light URL sites (issue #260): targets are
    /// validated before any snapshot/PUT, but an id must never be
    /// interpolated into a bridge path if it somehow reaches these helpers
    /// unchecked (e.g. a dot-segment id returned in bridge JSON).
    /// </summary>
    private static void ThrowIfDotSegmentLightId(string id)
    {
        if (IsDotSegmentLightId(id))
            throw new InvalidOperationException(InvalidLightIdMessage);
    }

    /// <summary>
    /// Mid-effect abort check (issue #139): null means keep going; otherwise
    /// the returned phrase completes "stopped — …". Caller cancellation wins
    /// first. The injected <c>shouldAbort</c> check (LightsManager re-reads
    /// the live provider each time) is fail-closed: if the check itself
    /// faults, the effect aborts and restores rather than flashing on
    /// unchecked.
    /// </summary>
    private async Task<string?> GetAbortReasonAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return "cancelled";
        if (shouldAbort is null) return null;
        try
        {
            return await shouldAbort().ConfigureAwait(false) ? "provider changed mid-effect" : null;
        }
        catch (Exception)
        {
            return "abort check failed";
        }
    }

    /// <summary>
    /// Inter-cycle delay in ≤50ms slices, polling the abort check between
    /// slices so a long interval (up to the 5000ms clamp) still aborts
    /// promptly instead of sitting out the whole pause.
    /// </summary>
    private async Task<string?> DelayUnlessAbortedAsync(int intervalMs, CancellationToken ct)
    {
        var remainingMs = intervalMs;
        while (remainingMs > 0)
        {
            var sliceMs = Math.Min(remainingMs, 50);
            try
            {
                await Task.Delay(sliceMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return "cancelled";
            }

            remainingMs -= sliceMs;
            if (await GetAbortReasonAsync(ct).ConfigureAwait(false) is { } abortReason)
                return abortReason;
        }

        return null;
    }

    /// <summary>
    /// The explicit allow-list: only the configured ids are ever controlled.
    /// An empty selection resolves to no targets (callers refuse with
    /// <see cref="NoLightsSelectedMessage"/>) — it must never fall back to
    /// every reachable light on the bridge (issue #89: inverted allow-list).
    /// The single exception is the Settings-page manual test
    /// (<paramref name="settingsManualTest"/>), which may use the configured
    /// selection as today: empty there falls back to every reachable light,
    /// reachable only from the streamer's own local test button through
    /// <see cref="LightsManager"/>. Discovery (<see cref="GetLightsAsync"/>)
    /// is unaffected: listing lights to pick from is read-only.
    /// </summary>
    private async Task<List<string>> ResolveTargetsAsync(
        string bridgeIp, string appKey, IReadOnlyList<string> lightIds, CancellationToken ct, bool settingsManualTest)
    {
        if (lightIds.Count > 0) return [.. lightIds];
        if (!settingsManualTest) return [];
        var lights = await GetLightsCoreAsync(bridgeIp, appKey, ct).ConfigureAwait(false);
        return [.. lights.Where(l => l.Reachable).Select(l => l.Id)];
    }

    private async Task<List<LightInfo>> GetLightsCoreAsync(string bridgeIp, string appKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{bridgeIp}/api/{Uri.EscapeDataString(appKey)}/lights");
        // One per-request deadline for send + body (issue #424); see
        // CreateRequestDeadlineCts.
        using var deadlineCts = CreateRequestDeadlineCts(ct);
        // ResponseHeadersRead is load-bearing for the bounded body read
        // (issue #351, mirroring WebhookLightsClient): the default
        // ResponseContentRead buffers the ENTIRE body inside SendAsync
        // before ReadBoundedBodyAsync ever runs.
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadlineCts.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await ReadBoundedBodyAsync(response, deadlineCts.Token).ConfigureAwait(false);

        var lights = new List<LightInfo>();
        using var doc = JsonDocument.Parse(json);
        // The bridge answers HTTP 200 with an error array for a bad app key
        // etc. — that is a failure, not "no lights".
        ThrowIfHueError(doc.RootElement);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException(
                $"Unexpected Hue lights response (expected object, got {doc.RootElement.ValueKind}).");
        foreach (var entry in doc.RootElement.EnumerateObject())
        {
            var name = entry.Value.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                ? nameEl.GetString() : null;
            var on = false;
            var reachable = true;
            if (entry.Value.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.Object)
            {
                on = state.TryGetProperty("on", out var onEl) && onEl.ValueKind == JsonValueKind.True;
                reachable = !state.TryGetProperty("reachable", out var reachEl) || reachEl.ValueKind != JsonValueKind.False;
            }
            var product = entry.Value.TryGetProperty("productname", out var productEl) && productEl.ValueKind == JsonValueKind.String
                ? productEl.GetString() : null;
            lights.Add(new LightInfo(entry.Name, name ?? entry.Name, on, reachable, product));
        }
        return lights;
    }

    private async Task<JsonElement> GetStateAsync(string bridgeIp, string appKey, string id, CancellationToken ct)
    {
        ThrowIfDotSegmentLightId(id);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{bridgeIp}/api/{Uri.EscapeDataString(appKey)}/lights/{Uri.EscapeDataString(id)}");
        // One per-request deadline for send + body (issue #424).
        using var deadlineCts = CreateRequestDeadlineCts(ct);
        // ResponseHeadersRead: see GetLightsCoreAsync (issue #351).
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadlineCts.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await ReadBoundedBodyAsync(response, deadlineCts.Token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        ThrowIfHueError(doc.RootElement);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException(
                $"Unexpected Hue light response (expected object, got {doc.RootElement.ValueKind}).");
        return doc.RootElement.TryGetProperty("state", out var state) ? state.Clone() : default;
    }

    private async Task PutStateAsync(string bridgeIp, string appKey, string id, string body, CancellationToken ct)
    {
        ThrowIfDotSegmentLightId(id);
        using var request = new HttpRequestMessage(HttpMethod.Put, $"http://{bridgeIp}/api/{Uri.EscapeDataString(appKey)}/lights/{Uri.EscapeDataString(id)}/state")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        // One per-request deadline for send + body (issue #424): restore
        // PUTs pass CancellationToken.None from the caller, so this linked
        // deadline is the only thing bounding their trickle either.
        using var deadlineCts = CreateRequestDeadlineCts(ct);
        // ResponseHeadersRead: see GetLightsCoreAsync (issue #351).
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadlineCts.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        // HTTP 200 is not success on the Hue bridge: a wrong app key or a
        // rejected state comes back as [{"error":{...}}]. Throwing here is
        // what makes FlashAsync report failure (and still restore) instead
        // of claiming "Flashed", and SetPowerAsync report failure instead of
        // "Lights on/off.".
        // The bounded read (issue #351) sits OUTSIDE the JsonException catch
        // below on purpose: an oversized body throws from the read itself
        // and must fail the call, never be swallowed here as a benign
        // non-JSON 200.
        var json = await ReadBoundedBodyAsync(response, deadlineCts.Token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json)) return;
        try
        {
            using var doc = JsonDocument.Parse(json);
            ThrowIfHueError(doc.RootElement);
        }
        catch (JsonException)
        {
            // Non-JSON 200 body: EnsureSuccessStatusCode already passed;
            // there is no Hue error array to surface.
        }
    }

    /// <summary>
    /// Bounded bridge-response body read (issue #351, mirroring
    /// <c>WebhookLightsClient.ReadErrorBodyAsync</c> from issue #270): pull
    /// at most <see cref="MaxResponseBodyBytes"/> from the content stream
    /// and stop there — never buffering the whole body as one string, which
    /// let a buggy/hostile bridge response allocate unboundedly on the
    /// lights path before parsing even began. The parameterless
    /// <c>ReadAsStreamAsync()</c> is load-bearing: the CancellationToken
    /// overload buffers the entire content into memory to honour the token,
    /// which would defeat the cap before the loop starts — <paramref name="ct"/>
    /// (the per-request deadline token, so a headers-first response cannot
    /// trickle past the one shared window) is instead passed to our own
    /// clamped reads. One byte past the cap is read so a body of exactly
    /// the cap still passes while anything longer throws; the throw is a
    /// plain <see cref="InvalidOperationException"/> with a fixed message,
    /// which every caller collapses through the existing sanitized failure
    /// reporting (issue #216). <paramref name="ct"/> is the per-request
    /// deadline token from <see cref="CreateRequestDeadlineCts"/> (issue
    /// #424): the deadline window started at request initiation and is
    /// deliberately NOT restarted here — restarting it stacked a second
    /// 5s on top of the send window (&asymp;9.9s/request).
    /// </summary>
    private static async Task<string> ReadBoundedBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        var buffer = new byte[4096];
        using var body = new MemoryStream();
        while (body.Length <= MaxResponseBodyBytes)
        {
            var toRead = (int)Math.Min(buffer.Length, (long)MaxResponseBodyBytes + 1 - body.Length);
            var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read == 0) break;
            body.Write(buffer, 0, read);
        }

        if (body.Length > MaxResponseBodyBytes)
            throw new InvalidOperationException("Hue bridge response exceeded the maximum size.");

        var bytes = body.ToArray();
        var encoding = GetResponseBodyEncoding(response);
        // Skip a byte-order mark the way the previous whole-body string
        // reader did, so a BOM'd body decodes identically.
        var preamble = encoding.GetPreamble();
        var offset = preamble.Length > 0
            && bytes.Length >= preamble.Length
            && bytes.AsSpan(0, preamble.Length).SequenceEqual(preamble)
            ? preamble.Length
            : 0;
        return encoding.GetString(bytes, offset, bytes.Length - offset);
    }

    /// <summary>
    /// Decoding for the bounded body read: the response charset when
    /// declared (as the previous whole-body string read honoured it), else UTF-8. An
    /// unrecognised charset label falls back to UTF-8.
    /// </summary>
    private static Encoding GetResponseBodyEncoding(HttpResponseMessage response)
    {
        var charSet = response.Content.Headers.ContentType?.CharSet;
        if (!string.IsNullOrWhiteSpace(charSet))
        {
            try { return Encoding.GetEncoding(charSet.Trim('"')); }
            catch (ArgumentException) { /* fall through to UTF-8 */ }
        }

        return Encoding.UTF8;
    }

    /// <summary>
    /// Throws with the bridge's own error description when a Hue v1 response
    /// is an error array ([{"error":{"type":1,"description":"..."}}]) instead
    /// of the expected success shape. Success arrays ([{"success":{...}}]),
    /// empty arrays and plain objects pass through untouched.
    /// </summary>
    private static void ThrowIfHueError(JsonElement root)
    {
        JsonElement? error = null;
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("error", out var itemError)
                    && itemError.ValueKind == JsonValueKind.Object)
                {
                    error = itemError;
                    break;
                }
            }
        }
        else if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("error", out var objectError)
            && objectError.ValueKind == JsonValueKind.Object)
        {
            error = objectError;
        }

        if (error is { } err)
        {
            // Numeric types only: the raw text of a non-numeric "type" is
            // bridge-controlled and must never be interpolated verbatim.
            var type = err.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.Number
                ? typeEl.GetRawText()
                : "?";
            var description =
                err.TryGetProperty("description", out var descEl) && descEl.ValueKind == JsonValueKind.String
                    ? descEl.GetString()
                    : err.GetRawText();
            // Sanitized at throw time (issue #216) so even the exception
            // Message itself is safe if a caller ever logs it: bridge
            // descriptions are preserved (#73) after scrubbing.
            throw new HueBridgeException(type, SanitizeBridgeDescription(description));
        }
    }

    /// <summary>
    /// Hue error-in-200 failure (issue #73/#216): carries the bridge's
    /// type + (already sanitized) description so the failure-string
    /// builders can surface the bridge's own reason without ever
    /// echoing raw transport exception text.
    /// </summary>
    private sealed class HueBridgeException(string type, string description)
        : InvalidOperationException($"Hue bridge error {type}: {description}")
    {
        public string Type { get; } = type;

        public string Description { get; } = description;
    }

    /// <summary>
    /// Chat/log-safe failure reason for a Hue failure (issue #216),
    /// mirroring the lights-gate rule from issue #191: bridge error
    /// descriptions are preserved after scrubbing; an HTTP status is
    /// safe (numeric only); everything else — transport, timeout, parse
    /// and any other exception — collapses to the generic
    /// <see cref="BridgeUnreachableReason"/> because its Message may
    /// embed the request URI (app key in a path segment), credentials,
    /// local paths or control chars. As a final belt, the configured
    /// bridge IP/app key are stripped verbatim if they ever appear.
    /// </summary>
    private static string SafeFailureReason(Exception ex, string? bridgeIp, string? appKey)
    {
        string reason;
        if (ex is HueBridgeException hue)
        {
            var description = SanitizeBridgeDescription(hue.Description);
            reason = description.Length > 0
                ? $"Hue bridge error {hue.Type}: {description}"
                : "the Hue bridge rejected the request";
        }
        else if (ex is HttpRequestException { StatusCode: { } statusCode })
        {
            reason = $"the Hue bridge responded {(int)statusCode}";
        }
        else
        {
            reason = BridgeUnreachableReason;
        }

        return LightsFailureSanitizer.StripSecrets(reason, appKey, bridgeIp);
    }

    /// <summary>
    /// Scrubs one bridge-supplied error description for display
    /// (issue #216): delegates to the shared
    /// <see cref="LightsFailureSanitizer.ScrubDescription"/> (also used by
    /// the webhook client and the service adapter, issue #249) — control
    /// chars, URL user-info/query/fragment and credential-shaped
    /// assignments are stripped, remaining URL/path-shaped tokens are
    /// dropped whole, and benign descriptions ("unauthorized user",
    /// "invalid value, 255, for parameter, xy") pass through.
    /// </summary>
    private static string SanitizeBridgeDescription(string? description) =>
        LightsFailureSanitizer.ScrubDescription(description);

    private static string FlashBody(double[]? xy) =>
        xy is null
            ? "{\"alert\":\"select\"}"
            : $"{{\"on\":true,\"xy\":[{Format(xy[0])},{Format(xy[1])}],\"alert\":\"select\"}}";

    private static string RestoreBody(JsonElement state)
    {
        var on = state.ValueKind == JsonValueKind.Object
            && state.TryGetProperty("on", out var onEl)
            && onEl.ValueKind == JsonValueKind.True;
        if (state.ValueKind == JsonValueKind.Object
            && state.TryGetProperty("xy", out var xy)
            && xy.ValueKind == JsonValueKind.Array
            && xy.GetArrayLength() == 2)
        {
            return $"{{\"on\":{(on ? "true" : "false")},\"xy\":[{Format(xy[0].GetDouble())},{Format(xy[1].GetDouble())}],\"alert\":\"none\"}}";
        }
        return $"{{\"on\":{(on ? "true" : "false")},\"alert\":\"none\"}}";
    }

    private static string Format(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>Converts a #RRGGBB color to Hue CIE xy chromaticity. Throws FormatException on bad input.</summary>
    internal static double[] RgbToXy(string hexColor)
    {
        var hex = hexColor.Trim();
        if (hex.StartsWith('#')) hex = hex[1..];
        byte r, g, b;
        try
        {
            if (hex.Length != 6) throw new FormatException();
            r = byte.Parse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            g = byte.Parse(hex[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            b = byte.Parse(hex[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            throw new FormatException($"'{hexColor}' is not a #RRGGBB color.");
        }

        // sRGB -> linear (standard gamma).
        double lr = r / 255.0, lg = g / 255.0, lb = b / 255.0;
        lr = lr > 0.04045 ? Math.Pow((lr + 0.055) / 1.055, 2.4) : lr / 12.92;
        lg = lg > 0.04045 ? Math.Pow((lg + 0.055) / 1.055, 2.4) : lg / 12.92;
        lb = lb > 0.04045 ? Math.Pow((lb + 0.055) / 1.055, 2.4) : lb / 12.92;

        var x = lr * 0.664511 + lg * 0.154324 + lb * 0.162028;
        var y = lr * 0.283881 + lg * 0.668433 + lb * 0.047685;
        var z = lr * 0.000088 + lg * 0.072310 + lb * 0.986039;

        var sum = x + y + z;
        return sum <= 0 ? [0.3, 0.3] : [x / sum, y / sum];
    }
}
