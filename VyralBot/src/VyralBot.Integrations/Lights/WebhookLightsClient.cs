using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace VyralBot.Integrations.Lights;

/// <summary>
/// Triggers light effects through a user-supplied HTTP webhook
/// (for example Home Assistant or a self-hosted bridge script).
///
/// Failure strings never echo raw exception text (issue #249, mirroring
/// the Hue sanitization from issue #216): transport failures collapse to
/// a generic reason, a numeric HTTP status is kept, the server-supplied
/// reason phrase is never echoed at all, and a non-2xx body description
/// is surfaced only after scrubbing through the shared
/// <see cref="LightsFailureSanitizer"/>. Caller cancellation is the
/// exception to the failure-string rule (issue #309): when the caller's
/// token is cancelled, Flash/SetPower — and the error-body read —
/// propagate <see cref="OperationCanceledException"/> from that token
/// instead of returning a failure string (an HttpClient timeout, whose
/// token is not cancelled, still collapses to the generic failure string).
/// One linked 5s deadline CTS per request covers send + error-body
/// read (issue #440, mirroring Hue's #424 shape; the read-side bound
/// itself is from #372/#351): deck/chat callers pass
/// <see cref="CancellationToken.None"/>, and the HttpClient timeout does
/// not cover a <c>ResponseHeadersRead</c> body read, so without it a
/// drip-fed error body would hold the call — and, through
/// <c>LightsManager</c>, the shared one-effect lock — indefinitely.
/// The deadline is NOT restarted for the body read, so headers arriving
/// near the bound plus a trickling body cannot stack a second window.
/// <see cref="GetLightsAsync"/> has no discovery endpoint and returns an
/// empty list.
/// </summary>
public sealed class WebhookLightsClient(
    Func<Task<(string Url, string? Token)>> config,
    HttpMessageHandler? handler = null) : ILightsClient
{
    public const string UnconfiguredMessage = "⚠️ Lights webhook is not configured (set it in Settings → Stream FX).";

    /// <summary>Fail-fast refusal for a configured URL that is not an absolute http/https URL with a host (issue #108).</summary>
    public const string InvalidUrlMessage = "⚠️ Webhook URL invalid — set an absolute http/https URL in Settings → Stream FX.";

    /// <summary>
    /// Generic failure reason for transport failures (issue #249): the
    /// raw exception text is never echoed because it routinely embeds
    /// the request URI — which may carry the webhook token in its query
    /// or user-info — plus credentials, local paths and control chars.
    /// </summary>
    internal const string WebhookUnreachableReason =
        "the webhook could not be reached (check the webhook URL and token in Settings → Stream FX)";

    /// <summary>Bounds the error body considered for a description; the scrubber caps the surfaced text further.</summary>
    private const int MaxErrorBodyChars = 4096;

    /// <summary>
    /// Byte cap for the error-body read itself (issue #270): the stream is
    /// aborted once past this many bytes instead of being buffered whole
    /// and sliced afterwards, so a huge/hostile webhook response cannot
    /// OOM the client before the char cap applies. 4x the char cap covers
    /// the worst case bytes-per-char of the encodings a webhook body can
    /// declare (UTF-8/UTF-16/UTF-32), so the decoded prefix still spans
    /// the first <see cref="MaxErrorBodyChars"/> chars exactly as the
    /// previous slice-after-read did.
    /// </summary>
    private const int MaxErrorBodyBytes = MaxErrorBodyChars * 4;

    /// <summary>
    /// Per-request deadline covering BOTH the send (headers) and the
    /// bounded error-body read (issues #372/#351 for the read-side bound,
    /// #440 mirroring Hue's #424 <c>ResponseBodyReadTimeout</c>): one
    /// linked CTS per request (<see cref="CreateRequestDeadlineCts"/>)
    /// applied ONCE at request start, so a webhook that answers headers
    /// at 4.9s and then trickles its error body cannot stack a fresh
    /// body window on top of the send window (~10s/request before #440).
    /// Covers callers passing <see cref="CancellationToken.None"/> while
    /// <c>LightsManager</c> holds the shared effect lock. Expiry during
    /// the body read surfaces as the numeric status alone (the generic
    /// catch in <see cref="ReadErrorBodyAsync"/>), never as caller
    /// cancellation; expiry during the send collapses through the
    /// callers' generic transport-failure string.
    /// </summary>
    private static readonly TimeSpan RequestDeadlineTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The one deadline CTS for a single webhook request (issue #440,
    /// mirroring Hue's <c>CreateRequestDeadlineCts</c> from #424):
    /// linked to the caller's token with
    /// <see cref="RequestDeadlineTimeout"/> applied ONCE, at request
    /// start. The same token drives the send and the error-body read.
    /// Callers dispose it when the request (send + body) is done.
    /// </summary>
    private static CancellationTokenSource CreateRequestDeadlineCts(CancellationToken ct)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(RequestDeadlineTimeout);
        return deadline;
    }

    // Fail fast against an unreachable endpoint (default HttpClient timeout is 100s).
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http = handler is null
        ? SharedHttp
        : new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

    public async Task<string> FlashAsync(string? hexColor, int times, int intervalMs, CancellationToken ct = default, bool settingsManualTest = false)
    {
        _ = settingsManualTest; // Provider-level client: the guardrail gate lives in LightsManager; the webhook has no light-id allow-list of its own.
        var (url, token) = await config().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(url)) return UnconfiguredMessage;
        if (!TryValidateUrl(url, out var uri)) return InvalidUrlMessage;
        try
        {
            await PostAsync(uri, token, new Dictionary<string, object?>
            {
                ["action"] = "flash",
                ["color"] = string.IsNullOrWhiteSpace(hexColor) ? null : hexColor,
                ["times"] = times > 0 ? times : null,
                ["intervalMs"] = intervalMs > 0 ? intervalMs : null,
            }, ct).ConfigureAwait(false);
            return "💡 Webhook light flash triggered.";
        }
        // Caller cancellation propagates (issue #309): collapsing it into a
        // failure string would break LightsServiceAdapter's documented
        // run-cancellation propagation. An HttpClient timeout surfaces as
        // OCE with the caller's token NOT cancelled, so it still falls
        // through to the generic failure string below.
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"❌ Webhook light flash failed: {SafeFailureReason(ex, url, token)}";
        }
    }

    public async Task<string> SetPowerAsync(bool on, CancellationToken ct = default, bool settingsManualTest = false)
    {
        _ = settingsManualTest; // See FlashAsync: gating lives in LightsManager.
        var (url, token) = await config().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(url)) return UnconfiguredMessage;
        if (!TryValidateUrl(url, out var uri)) return InvalidUrlMessage;
        try
        {
            await PostAsync(uri, token, new Dictionary<string, object?> { ["action"] = on ? "on" : "off" }, ct)
                .ConfigureAwait(false);
            return on ? "💡 Lights on." : "💡 Lights off.";
        }
        // Caller cancellation propagates (issue #309) — see FlashAsync.
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"❌ Webhook light switch failed: {SafeFailureReason(ex, url, token)}";
        }
    }

    public Task<List<LightInfo>> GetLightsAsync(CancellationToken ct = default)
    {
        // Generic webhooks have no discovery endpoint; nothing sensible to list.
        return Task.FromResult(new List<LightInfo>());
    }

    /// <summary>
    /// Fail-fast URL validation (issue #108): the configured webhook URL must
    /// be an absolute http/https URI with a non-empty host before any request
    /// is created or the Bearer token attached. Relative, host-less or
    /// non-http(s) values send nothing instead of failing obscurely (or being
    /// silently reinterpreted). Surrounding whitespace is trimmed first.
    /// </summary>
    internal static bool TryValidateUrl(string? url, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) return false;
        if (string.IsNullOrEmpty(parsed.Host)) return false;
        uri = parsed;
        return true;
    }

    internal static bool IsValidUrl(string? url) => TryValidateUrl(url, out _);

    private async Task PostAsync(Uri url, string? token, Dictionary<string, object?> payload, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, JsonOpts), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        // One per-request deadline for send + body (issue #440): the
        // same linked token drives the send and the error-body read, so
        // the total wait is one 5s window — never the send window plus
        // a fresh body window stacked on top of it.
        using var deadlineCts = CreateRequestDeadlineCts(ct);
        // ResponseHeadersRead is load-bearing for the bounded error-body
        // read (issue #270): the default ResponseContentRead buffers the
        // ENTIRE response body into memory inside SendAsync (LoadIntoBuffer)
        // before control returns here, which would reintroduce the unbounded
        // read the cap in ReadErrorBodyAsync exists to prevent.
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadlineCts.Token)
            .ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return;

        // Non-2xx: keep only the numeric status plus the server's own
        // body description, scrubbed at throw time (issue #249, the
        // webhook analog of Hue's error-in-200 descriptions). The
        // server-supplied reason phrase is never read — it is free text
        // a hostile/buggy endpoint controls outright.
        var body = await ReadErrorBodyAsync(response, deadlineCts.Token, ct).ConfigureAwait(false);
        throw new WebhookEndpointException(
            (int)response.StatusCode,
            LightsFailureSanitizer.ScrubDescription(ExtractErrorDescription(body)));
    }

    /// <summary>
    /// Bounded error-body read (#270 cap; #372 deadline) on the shared
    /// per-request deadline token from <see cref="PostAsync"/> (#440):
    /// <paramref name="deadlineToken"/> started at request initiation
    /// and is deliberately NOT restarted here — restarting it stacked a
    /// second 5s on top of the send window (~10s/request). The catches
    /// key on <paramref name="ct"/> (the caller's token) alone, so a
    /// deadline expiry collapses to the numeric status alone while
    /// genuine caller cancellation still propagates (#309).
    /// </summary>
    private static async Task<string?> ReadErrorBodyAsync(
        HttpResponseMessage response, CancellationToken deadlineToken, CancellationToken ct)
    {
        try
        {
            // Bound the read itself (issue #270): pull at most
            // MaxErrorBodyBytes from the content stream and stop there —
            // never ReadAsStringAsync the whole body and slice afterwards,
            // which let a huge/hostile response buffer unboundedly first.
            // Each chunk is clamped to the remaining budget, so the bytes
            // consumed never overshoot the cap. The parameterless
            // ReadAsStreamAsync() is load-bearing here: the CancellationToken
            // overload buffers the entire content into memory to honour the
            // token, which would defeat the cap before the loop starts —
            // the shared deadline token is instead passed to our own
            // clamped reads below.
            var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            // Shared per-request deadline token (#440): started at
            // request initiation in PostAsync and NOT restarted here, so
            // a drip-fed body cannot hold this read — or LightsManager's
            // shared effect lock above it — past the one request bound
            // when callers pass None. A deadline expiry is not caller
            // cancellation: the catches below key on ct alone, so it
            // collapses to the status alone.
            var buffer = new byte[4096];
            using var body = new MemoryStream();
            while (body.Length < MaxErrorBodyBytes)
            {
                var toRead = (int)Math.Min(buffer.Length, MaxErrorBodyBytes - body.Length);
                var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), deadlineToken).ConfigureAwait(false);
                if (read == 0) break;
                body.Write(buffer, 0, read);
            }

            var bytes = body.ToArray();
            var encoding = GetErrorBodyEncoding(response);
            // Skip a byte-order mark the way ReadAsStringAsync's reader did,
            // so a BOM'd body decodes (and extracts) identically.
            var preamble = encoding.GetPreamble();
            var offset = preamble.Length > 0
                && bytes.Length >= preamble.Length
                && bytes.AsSpan(0, preamble.Length).SequenceEqual(preamble)
                ? preamble.Length
                : 0;
            var text = encoding.GetString(bytes, offset, bytes.Length - offset);
            return text.Length > MaxErrorBodyChars ? text[..MaxErrorBodyChars] : text;
        }
        // Caller cancellation propagates (issue #309): returning null here
        // would turn a cancelled run into a "500 alone" failure string two
        // frames up, breaking the adapter's cancellation contract.
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // A body that cannot be read (handler fault) must not mask the
            // numeric status: surface the status alone.
            return null;
        }
    }

    /// <summary>
    /// Decoding for the bounded error-body read: the response charset when
    /// declared (as <c>ReadAsStringAsync</c> honoured it), else UTF-8. An
    /// unrecognised charset label falls back to UTF-8.
    /// </summary>
    private static Encoding GetErrorBodyEncoding(HttpResponseMessage response)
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
    /// Extracts the server's error description from a non-2xx body
    /// (issue #249): a JSON object's "error" / "message" / "description"
    /// / "detail" string (or such a string nested inside an "error"
    /// object), otherwise the plain-text body itself. A JSON body with
    /// no recognised description yields empty rather than echoing raw
    /// JSON structure. The result is scrubbed by the caller before it
    /// is ever surfaced.
    /// </summary>
    private static string ExtractErrorDescription(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return string.Empty;

        var trimmed = body.Trim();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
            return body;

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            return DescriptionFromJson(doc.RootElement) ?? string.Empty;
        }
        catch (JsonException)
        {
            // Not actually JSON: treat the body as plain text (still
            // scrubbed by the caller before surfacing).
            return body;
        }
    }

    private static string? DescriptionFromJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        foreach (var key in new[] { "error", "message", "description", "detail" })
        {
            foreach (var property in root.EnumerateObject())
            {
                if (!string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (property.Value.ValueKind == JsonValueKind.String)
                    return property.Value.GetString();

                if (property.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var nestedKey in new[] { "message", "description", "detail", "error" })
                    {
                        foreach (var nested in property.Value.EnumerateObject())
                        {
                            if (string.Equals(nested.Name, nestedKey, StringComparison.OrdinalIgnoreCase)
                                && nested.Value.ValueKind == JsonValueKind.String)
                            {
                                return nested.Value.GetString();
                            }
                        }
                    }
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Chat/log-safe failure reason for a webhook failure (issue #249),
    /// mirroring the Hue rule from issue #216: a scrubbed server-body
    /// description is preserved alongside its numeric status; a bare
    /// HTTP status keeps the number only (the exception text and the
    /// reason phrase are discarded); every transport/parse failure
    /// collapses to the generic <see cref="WebhookUnreachableReason"/>.
    /// The configured URL/token are stripped verbatim as a final belt.
    /// </summary>
    private static string SafeFailureReason(Exception ex, string? url, string? token)
    {
        string reason;
        if (ex is WebhookEndpointException endpoint)
        {
            var description = LightsFailureSanitizer.ScrubDescription(endpoint.Description);
            reason = description.Length > 0
                ? $"the webhook responded {endpoint.StatusCode}: {description}"
                : $"the webhook responded {endpoint.StatusCode}";
        }
        else if (ex is HttpRequestException { StatusCode: { } statusCode })
        {
            reason = $"the webhook responded {(int)statusCode}";
        }
        else
        {
            reason = WebhookUnreachableReason;
        }

        return LightsFailureSanitizer.StripSecrets(reason, url, token);
    }

    /// <summary>
    /// Non-2xx webhook failure (issue #249): carries the numeric status
    /// plus the (already scrubbed) body description so the failure-string
    /// builders can surface the server's own reason without ever
    /// echoing raw transport exception text.
    /// </summary>
    private sealed class WebhookEndpointException(int statusCode, string description)
        : InvalidOperationException($"Webhook responded {statusCode}")
    {
        public int StatusCode { get; } = statusCode;

        public string Description { get; } = description;
    }
}
