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
/// loop promptly and restores the pre-flash state (issue #139).
/// </summary>
public sealed class HueLightsClient(
    Func<Task<(string? BridgeIp, string? AppKey, IReadOnlyList<string> LightIds)>> config,
    HttpMessageHandler? handler = null,
    Func<int>? defaultFlashTimes = null,
    Func<Task<bool>>? shouldAbort = null) : ILightsClient
{
    public const string UnconfiguredMessage = "⚠️ Hue bridge is not configured (set it in Settings → Stream FX).";

    /// <summary>Allow-list refusal: an empty Hue light selection controls nothing — never every light on the bridge.</summary>
    public const string NoLightsSelectedMessage =
        "⚠️ No lights selected for Stream FX — pick lights in Settings → Stream FX (an empty selection controls nothing).";

    // A missing bridge / wrong IP must fail fast — the default HttpClient
    // timeout is 100s, and stacked triggers against a dead bridge would pile
    // up hung requests for minutes.
    // Mid-SetPower prior snapshot (issue #216): bounded concurrency so a
    // dead bridge cannot multiply its 5s timeout sequentially per light,
    // plus an overall deadline matching that per-request timeout.
    private const int MaxConcurrentPriorGets = 4;
    private static readonly TimeSpan PriorSnapshotDeadline = TimeSpan.FromSeconds(5);

    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(5) };
    private readonly HttpClient _http = handler is null
        ? SharedHttp
        : new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

    public async Task<string> FlashAsync(string? hexColor, int times, int intervalMs, CancellationToken ct = default, bool settingsManualTest = false)
    {
        var (bridgeIp, appKey, lightIds) = await config().ConfigureAwait(false);
        if (!IsConfigured(bridgeIp, appKey)) return UnconfiguredMessage;
        try
        {
            // Validate before touching the network so bad colors never flash halfway.
            double[]? xy = hexColor is null ? null : RgbToXy(hexColor);

            var targets = await ResolveTargetsAsync(bridgeIp!, appKey!, lightIds, ct, settingsManualTest).ConfigureAwait(false);
            if (targets.Count == 0) return NoLightsSelectedMessage;

            times = Math.Clamp(times <= 0 ? (defaultFlashTimes ?? (() => 5))() : times, 1, 20);
            intervalMs = Math.Clamp(intervalMs < 50 ? 250 : intervalMs, 50, 5000);

            // Snapshot each target's raw state so the original look can be restored.
            var originals = new List<(string Id, JsonElement State)>();
            foreach (var id in targets)
                originals.Add((id, await GetStateAsync(bridgeIp!, appKey!, id, ct).ConfigureAwait(false)));

            var restoreFailures = new List<string>();
            // Mid-flash kill (issue #139): the abort check is polled between
            // toggles — before each cycle and each PUT, and in ≤50ms slices
            // of the inter-cycle delay — so saving Provider=None aborts the
            // running flash promptly with no further toggles. LightsManager
            // supplies the live provider check via shouldAbort; a caller
            // cancellation (ct) aborts the same way. The finally restore
            // below runs on every path.
            string? abortReason = null;
            try
            {
                for (var cycle = 0; cycle < times && abortReason is null; cycle++)
                {
                    abortReason = await GetAbortReasonAsync(ct).ConfigureAwait(false);
                    if (abortReason is not null) break;

                    var body = FlashBody(xy);
                    foreach (var id in targets)
                    {
                        abortReason = await GetAbortReasonAsync(ct).ConfigureAwait(false);
                        if (abortReason is not null) break;
                        await PutStateAsync(bridgeIp!, appKey!, id, body, ct).ConfigureAwait(false);
                    }

                    if (abortReason is not null) break;
                    if (cycle < times - 1)
                        abortReason = await DelayUnlessAbortedAsync(intervalMs, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                // Best-effort restore even when a mid-loop PUT fails (or the
                // flash was cancelled) — otherwise the lights stay stuck in
                // the flash color/on state. One failed restore must not leave
                // the remaining lights stuck either. No ct: restore is two
                // bounded PUTs and should run even while unwinding.
                foreach (var (id, state) in originals)
                {
                    try
                    {
                        await PutStateAsync(bridgeIp!, appKey!, id, RestoreBody(state), CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        restoreFailures.Add($"{id}: {SafeFailureReason(ex, bridgeIp, appKey)}");
                    }
                }
            }

            if (abortReason is not null)
            {
                var stopped = $"⚠️ Hue flash stopped — {abortReason}; previous light state restored.";
                return restoreFailures.Count > 0
                    ? $"{stopped} ({restoreFailures.Count} restore(s) failed)"
                    : stopped;
            }

            var message = $"💡 Flashed {targets.Count} light(s) {times}x.";
            return restoreFailures.Count > 0
                ? $"{message} ({restoreFailures.Count} restore(s) failed)"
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
    /// (best-effort), an abort/failure between lights restores every
    /// already-switched light to its pre-batch power, remaining lights
    /// are never attempted, and the result counts switched / restored /
    /// not-attempted honestly — it never claims "Lights on/off." for a
    /// batch that did not complete.
    /// </summary>
    public async Task<string> SetPowerAsync(bool on, CancellationToken ct = default, bool settingsManualTest = false)
    {
        var (bridgeIp, appKey, lightIds) = await config().ConfigureAwait(false);
        if (!IsConfigured(bridgeIp, appKey)) return UnconfiguredMessage;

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
            total = targets.Count;

            // Snapshot each target's pre-batch power BEFORE any toggle
            // (best-effort: a failed snapshot read records an unknown
            // prior instead of failing a batch that previously needed
            // no reads at all — see TryGetPriorOnAsync). Bounded-parallel
            // with an overall deadline (issue #216): a dead bridge must
            // not multiply its per-request timeout sequentially per light.
            var priors = await SnapshotPriorsAsync(targets, bridgeIp!, appKey!, ct).ConfigureAwait(false);

            var body = on ? "{\"on\":true}" : "{\"on\":false}";
            foreach (var (id, priorOn) in priors)
            {
                // Same mid-effect kill as the flash loop (issue #139): a
                // provider flip between lights stops the remaining
                // toggles. Lights already switched are restored to their
                // pre-batch power (issue #191) — never silently left
                // half-applied, and the counts say exactly what happened.
                if (await GetAbortReasonAsync(ct).ConfigureAwait(false) is { } abortReason)
                {
                    var (restored, restoreFailures, unknownPriors) =
                        await RestoreToggledPowerAsync(bridgeIp!, appKey!, toggled).ConfigureAwait(false);
                    return PowerStoppedMessage(abortReason, toggled.Count, total, restored, restoreFailures, unknownPriors);
                }
                await PutStateAsync(bridgeIp!, appKey!, id, body, ct).ConfigureAwait(false);
                toggled.Add((id, priorOn));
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
    /// Pre-batch power snapshot for every target (issue #216): per-light
    /// GETs run with bounded concurrency (<see cref="MaxConcurrentPriorGets"/>)
    /// under an overall deadline (<see cref="PriorSnapshotDeadline"/>) on a
    /// token linked to the caller's, so a dead/slow bridge bounds the
    /// snapshot at ~one timeout instead of one timeout per light. Order
    /// matches <paramref name="targets"/>; a light whose read fails, is
    /// cancelled, or misses the deadline records an unknown prior (null) —
    /// same semantics as the sequential version, preserved per light.
    /// </summary>
    private async Task<List<(string Id, bool? PriorOn)>> SnapshotPriorsAsync(
        IReadOnlyList<string> targets, string bridgeIp, string appKey, CancellationToken ct)
    {
        if (targets.Count == 0) return [];

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(PriorSnapshotDeadline);
        using var gate = new SemaphoreSlim(MaxConcurrentPriorGets, MaxConcurrentPriorGets);

        return [.. await Task.WhenAll(targets.Select(FetchPriorAsync)).ConfigureAwait(false)];

        async Task<(string Id, bool? PriorOn)> FetchPriorAsync(string id)
        {
            try
            {
                await gate.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return (id, null); // deadline/caller cancellation before this read started
            }

            try
            {
                return (id, await TryGetPriorOnAsync(bridgeIp, appKey, id, deadline.Token).ConfigureAwait(false));
            }
            finally
            {
                gate.Release();
            }
        }
    }

    /// <summary>
    /// Chat-safe failure reason for a Hue failure (issue #216, mirroring
    /// the lights-gate generic reason from #191): raw exception text is
    /// NEVER echoed — it routinely embeds the Hue app key in a URL path
    /// segment, query tokens, local paths and control chars. The one
    /// exception is the bridge's own Hue error-in-200 description (#73:
    /// useful, bridge-supplied) which is scrubbed of app-key/IP/URL/path/
    /// credential tokens and control chars and length-capped. Everything
    /// else collapses to a generic reason from the exception's safe
    /// shape only (HTTP status code / timeout / unreachable bridge).
    /// </summary>
    private static string SafeFailureReason(Exception ex, string? bridgeIp = null, string? appKey = null)
    {
        switch (ex)
        {
            case HueBridgeErrorException bridge:
            {
                var type = int.TryParse(bridge.BridgeType, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t)
                    ? t.ToString(CultureInfo.InvariantCulture)
                    : "?";
                var description = SanitizeBridgeDescription(bridge.BridgeDescription, bridgeIp, appKey);
                return description.Length == 0
                    ? $"Hue bridge error {type}"
                    : $"Hue bridge error {type}: {description}";
            }
            case HttpRequestException hre when hre.StatusCode is { } status:
                return $"the bridge returned HTTP {(int)status}";
            case OperationCanceledException:
                return "the request timed out or was cancelled";
            case HttpRequestException:
                return "the bridge could not be reached";
            default:
                return "an unexpected error occurred";
        }
    }

    /// <summary>Scrubs a bridge error description for chat: drops the configured app key / bridge IP, URL/path/credential-shaped tokens and control chars, caps length.</summary>
    private static string SanitizeBridgeDescription(string? description, string? bridgeIp, string? appKey)
    {
        if (string.IsNullOrWhiteSpace(description)) return "";

        var text = description;
        foreach (var secret in new[] { appKey, bridgeIp })
        {
            if (!string.IsNullOrWhiteSpace(secret))
                text = text.Replace(secret, "", StringComparison.OrdinalIgnoreCase);
        }

        // Token filter: drop URL/path/credential-shaped tokens, and the
        // token following a credential keyword ("Bearer <tok>", "token: <tok>").
        string[] credentialWords = ["bearer", "authorization", "basic", "password", "passwd", "pwd", "token", "apikey", "api-key", "secret", "credential", "credentials"];
        var kept = new List<string>();
        var skipNext = false;
        foreach (var token in text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (skipNext)
            {
                skipNext = false;
                continue;
            }

            if (credentialWords.Contains(token.TrimEnd(':', '='), StringComparer.OrdinalIgnoreCase))
            {
                skipNext = true;
                continue;
            }

            if (token.Contains("://", StringComparison.Ordinal)
                || token.Contains('\\')
                || token.Contains('/')
                || token.Contains('=')
                || token.Contains('@')
                || token.Contains(':'))
            {
                continue;
            }

            var clean = new string(token.Where(c => !char.IsControl(c)).ToArray());
            if (clean.Length > 0) kept.Add(clean);
        }

        var cleaned = string.Join(" ", kept);
        return cleaned.Length <= 120 ? cleaned : cleaned[..120].TrimEnd();
    }

    /// <summary>Bridge error-in-200 (issue #73/#216): carries the bridge's type + description so <see cref="SafeFailureReason"/> can surface the description scrubbed instead of raw exception text.</summary>
    private sealed class HueBridgeErrorException(string type, string description)
        : InvalidOperationException($"Hue bridge error {type}: {description}")
    {
        public string BridgeType => type;
        public string BridgeDescription => description;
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
        var restored = 0;
        var failures = 0;
        var unknown = 0;
        foreach (var (id, priorOn) in toggled)
        {
            if (priorOn is null)
            {
                unknown++;
                continue;
            }
            try
            {
                var restoreBody = priorOn.Value ? "{\"on\":true}" : "{\"on\":false}";
                await PutStateAsync(bridgeIp, appKey, id, restoreBody, CancellationToken.None).ConfigureAwait(false);
                restored++;
            }
            catch (Exception)
            {
                failures++;
            }
        }
        return (restored, failures, unknown);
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
        if (!IsConfigured(bridgeIp, appKey))
            throw new InvalidOperationException(UnconfiguredMessage);
        try
        {
            return await GetLightsCoreAsync(bridgeIp!, appKey!, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Sanitized reason only (issue #216); the raw exception is not
            // attached as InnerException — its message may embed the app
            // key / URL / path material and would re-leak via ToString().
            throw new InvalidOperationException(
                $"❌ Could not load Hue lights: {SafeFailureReason(ex, bridgeIp, appKey)}");
        }
    }

    private static bool IsConfigured(string? bridgeIp, string? appKey) =>
        !string.IsNullOrWhiteSpace(bridgeIp) && !string.IsNullOrWhiteSpace(appKey);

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
        using var response = await _http.GetAsync($"http://{bridgeIp}/api/{appKey}/lights", ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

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
        using var response = await _http.GetAsync($"http://{bridgeIp}/api/{appKey}/lights/{id}", ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        ThrowIfHueError(doc.RootElement);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException(
                $"Unexpected Hue light response (expected object, got {doc.RootElement.ValueKind}).");
        return doc.RootElement.TryGetProperty("state", out var state) ? state.Clone() : default;
    }

    private async Task PutStateAsync(string bridgeIp, string appKey, string id, string body, CancellationToken ct)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await _http.PutAsync($"http://{bridgeIp}/api/{appKey}/lights/{id}/state", content, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        // HTTP 200 is not success on the Hue bridge: a wrong app key or a
        // rejected state comes back as [{"error":{...}}]. Throwing here is
        // what makes FlashAsync report failure (and still restore) instead
        // of claiming "Flashed", and SetPowerAsync report failure instead of
        // "Lights on/off.".
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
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
            var type = err.TryGetProperty("type", out var typeEl) ? typeEl.GetRawText() : "?";
            var description =
                err.TryGetProperty("description", out var descEl) && descEl.ValueKind == JsonValueKind.String
                    ? descEl.GetString()
                    : err.GetRawText();
            throw new HueBridgeErrorException(type, description);
        }
    }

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
