using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace VyralBot.Api.Middleware;

/// <summary>
/// Host-header gate for the embedded server (issue #86). The Kestrel socket
/// binds loopback only, but an ngrok tunnel forwards the whole port: anyone
/// who learns the tunnel URL could otherwise reach the loopback-only
/// surfaces (/chatfeed/data, /leaderboard/data, POST /songs/played,
/// /songs/title, /audio-ws, /sounds/*, the static overlay pages, ...) that
/// the controllers trust precisely because they assumed loopback-only
/// reachability.
///
/// Rule (routing only — this middleware authenticates nothing itself):
/// - Loopback Host (`localhost`, any 127.0.0.0/8 address, `::1`) passes
///   through untouched: local behaviour (OBS browser sources etc.) is
///   unchanged. A missing/empty Host also passes — HTTP/1.0 clients send no
///   authority, and a request can only arrive host-less by connecting to the
///   loopback socket directly. Both passes are void when the request
///   carries forwarding headers (see below).
/// - Any forwarded request — one carrying `X-Forwarded-For` (which ngrok
///   appends to every tunneled request) or a non-empty `X-Forwarded-Host`
///   / `X-Forwarded-Proto` — is treated as tunneled regardless of its Host
///   authority, so a tunnel client that manages to present
///   `Host: localhost` through the edge (issue #166: the edge rewriting the
///   authority was assumed, never verified) still cannot reach loopback-only
///   surfaces. Forwarding headers therefore never *upgrade* a request to
///   loopback; they can only demote one. A direct loopback client that
///   sends such a header merely fails closed, which is safe — genuine
///   local pages (OBS browser sources, the app's own probes) send none.
/// - Any other Host (i.e. the request arrived via the tunnel's public
///   hostname) may only reach the two branches that carry their own auth:
///   <c>/webhooks/kick</c> (RSA signature check in
///   <see cref="KickWebhookValidationMiddleware"/>) and <c>/api</c>
///   (Bearer check in <see cref="ControlApiAuthMiddleware"/>). Everything
///   else is answered 403 here, before static files, routing and the
///   <c>/audio-ws</c> endpoint can see it — so no loopback-only surface is
///   reachable through the tunnel at all.
///
/// Segment matching (<see cref="PathString.StartsWithSegments"/>) is
/// case-insensitive and segment-aware: <c>/apix</c> and
/// <c>/webhooks/kickfoo</c> do not sneak through, while <c>/api/status</c>
/// and a trailing-slash <c>/webhooks/kick/</c> still match their branches
/// and then face their own auth middleware. Dot segments
/// (<c>/api/../chatfeed/data</c>, including %-encoded forms) and backslashes
/// are refused even on the allowed branches, so an allowed prefix cannot be
/// used to traverse into a loopback-only surface further down the pipeline
/// (static-file serving resolves `..` on Windows).
/// </summary>
public class TunnelHostGateMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<TunnelHostGateMiddleware> _logger;

    public TunnelHostGateMiddleware(RequestDelegate next, ILogger<TunnelHostGateMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var host = context.Request.Host.Host;
        var forwarded = IsForwardedRequest(context.Request);

        if ((!forwarded && IsLoopbackHost(host))
            || ((context.Request.Path.StartsWithSegments("/webhooks/kick")
                 || context.Request.Path.StartsWithSegments("/api"))
                && IsSafeTunnelPath(context.Request.Path)))
        {
            await _next(context);
            return;
        }

        _logger.LogWarning("Rejected tunnel-host request to {Path}: non-loopback Host {Host} (forwarded: {Forwarded}) may only reach /webhooks/kick and /api",
            context.Request.Path.Value, host, forwarded);

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.ContentType = "application/json";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsync(
            System.Text.Json.JsonSerializer.Serialize(new { error = "forbidden_host" }),
            context.RequestAborted);
    }

    /// <summary>
    /// A request is forwarded when it carries any forwarding header with a
    /// non-empty value: `X-Forwarded-For` (ngrok appends the client address
    /// to every tunneled request), `X-Forwarded-Host` or
    /// `X-Forwarded-Proto`. Presence alone demotes the request to tunneled
    /// (fail-closed): direct loopback clients never send these headers, so
    /// genuinely local traffic is unaffected, while a client that spoofs a
    /// loopback Host through the tunnel still shows its forwarding headers.
    /// Header names are matched case-insensitively by
    /// <see cref="IHeaderDictionary"/>.
    /// </summary>
    private static bool IsForwardedRequest(HttpRequest request)
    {
        return HasForwardingHeader(request, "X-Forwarded-For")
            || HasForwardingHeader(request, "X-Forwarded-Host")
            || HasForwardingHeader(request, "X-Forwarded-Proto");
    }

    private static bool HasForwardingHeader(HttpRequest request, string name)
    {
        return request.Headers.TryGetValue(name, out var values)
            && values.Any(value => !string.IsNullOrWhiteSpace(value));
    }

    /// <summary>
    /// Loopback means the Host authority names this machine: `localhost`
    /// (any casing, optional trailing dot, optional port already stripped by
    /// <see cref="HostString.Host"/>) or a loopback IP literal (127.0.0.0/8,
    /// ::1). Anything else — a tunnel hostname, a LAN name/IP, an empty
    /// authority handled by the caller rule above — is not loopback.
    /// </summary>
    private static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return true; // no authority: direct-to-socket HTTP/1.0 client (forwarding headers are checked by the caller)
        }

        var normalized = host.Trim().TrimEnd('.');
        if (normalized.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(normalized, out var ip) && IPAddress.IsLoopback(ip);
    }

    /// <summary>
    /// An allowed-branch tunnel path must not be able to traverse elsewhere:
    /// any `.`/`..` segment (plain or %-encoded — each segment is unescaped
    /// before comparing) or any backslash (raw or encoded, a separator to
    /// Windows file serving) makes the path unsafe and the gate refuses it.
    /// Legitimate Kick deliveries and Bearer API calls never contain either.
    /// </summary>
    private static bool IsSafeTunnelPath(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrEmpty(value) || value.Contains('\\'))
        {
            return string.IsNullOrEmpty(value);
        }

        foreach (var segment in value.Split('/'))
        {
            var decoded = Uri.UnescapeDataString(segment);
            if (decoded is "." or ".." || decoded.Contains('\\'))
            {
                return false;
            }
        }

        return true;
    }
}
