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
/// <see cref="LightsFailureSanitizer"/>.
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
            return "Webhook light flash triggered.";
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
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return;

        // Non-2xx: keep only the numeric status plus the server's own
        // body description, scrubbed at throw time (issue #249, the
        // webhook analog of Hue's error-in-200 descriptions). The
        // server-supplied reason phrase is never read — it is free text
        // a hostile/buggy endpoint controls outright.
        var body = await ReadErrorBodyAsync(response, ct).ConfigureAwait(false);
        throw new WebhookEndpointException(
            (int)response.StatusCode,
            LightsFailureSanitizer.ScrubDescription(ExtractErrorDescription(body)));
    }

    private static async Task<string?> ReadErrorBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return body.Length > MaxErrorBodyChars ? body[..MaxErrorBodyChars] : body;
        }
        catch (Exception)
        {
            // A body that cannot be read (handler fault, cancellation)
            // must not mask the numeric status: surface the status alone.
            return null;
        }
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
