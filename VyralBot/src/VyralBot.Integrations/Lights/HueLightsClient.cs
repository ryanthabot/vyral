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

    /// <summary>Fail-fast refusal when the configured bridge address is not a bare host/IP (issue #108).</summary>
    public const string InvalidBridgeIpMessage = "⚠️ Hue bridge address invalid — set a bare IP or hostname (no http://, path or port) in Settings → Stream FX.";

    /// <summary>Allow-list refusal: an empty Hue light selection controls nothing — never every light on the bridge.</summary>
    public const string NoLightsSelectedMessage =
        "⚠️ No lights selected for Stream FX — pick lights in Settings → Stream FX (an empty selection controls nothing).";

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
                        restoreFailures.Add($"{id}: {ex.Message}");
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
            return $"❌ Hue flash failed: {ex.Message}";
        }
    }

    public async Task<string> SetPowerAsync(bool on, CancellationToken ct = default, bool settingsManualTest = false)
    {
        var (bridgeIp, appKey, lightIds) = await config().ConfigureAwait(false);
        bridgeIp = bridgeIp?.Trim();
        if (!IsConfigured(bridgeIp, appKey)) return UnconfiguredMessage;
        if (!IsValidBridgeIp(bridgeIp)) return InvalidBridgeIpMessage;
        try
        {
            var targets = await ResolveTargetsAsync(bridgeIp!, appKey!, lightIds, ct, settingsManualTest).ConfigureAwait(false);
            if (targets.Count == 0) return NoLightsSelectedMessage;

            var body = on ? "{\"on\":true}" : "{\"on\":false}";
            foreach (var id in targets)
            {
                // Same mid-effect kill as the flash loop (issue #139): a
                // provider flip between lights stops the remaining toggles.
                if (await GetAbortReasonAsync(ct).ConfigureAwait(false) is { } abortReason)
                    return $"⚠️ Hue power switch stopped — {abortReason}.";
                await PutStateAsync(bridgeIp!, appKey!, id, body, ct).ConfigureAwait(false);
            }
            return on ? "💡 Lights on." : "💡 Lights off.";
        }
        catch (Exception ex)
        {
            return $"❌ Hue power switch failed: {ex.Message}";
        }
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
            throw new InvalidOperationException($"❌ Could not load Hue lights: {ex.Message}", ex);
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
        using var response = await _http.GetAsync($"http://{bridgeIp}/api/{Uri.EscapeDataString(appKey)}/lights", ct).ConfigureAwait(false);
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
        using var response = await _http.GetAsync($"http://{bridgeIp}/api/{Uri.EscapeDataString(appKey)}/lights/{Uri.EscapeDataString(id)}", ct).ConfigureAwait(false);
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
        using var response = await _http.PutAsync($"http://{bridgeIp}/api/{Uri.EscapeDataString(appKey)}/lights/{Uri.EscapeDataString(id)}/state", content, ct)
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
            throw new InvalidOperationException($"Hue bridge error {type}: {description}");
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
