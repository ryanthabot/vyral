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
///   loopback socket directly; the tunnel edge always supplies its
///   authority, so a forwarded request is never host-less.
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
/// (static-file serving resolves `..` on Windows). The gate reads only
/// <see cref="HttpRequest.Host"/> — forwarding headers such as
/// `X-Forwarded-Host` are not consulted, so a tunnel client cannot spoof a
/// loopback host that way.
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

        if (IsLoopbackHost(host)
            || ((context.Request.Path.StartsWithSegments("/webhooks/kick")
                 || context.Request.Path.StartsWithSegments("/api"))
                && IsSafeTunnelPath(context.Request.Path)))
        {
            await _next(context);
            return;
        }

        _logger.LogWarning("Rejected tunnel-host request to {Path}: non-loopback Host {Host} may only reach /webhooks/kick and /api",
            context.Request.Path.Value, host);

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.ContentType = "application/json";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsync(
            System.Text.Json.JsonSerializer.Serialize(new { error = "forbidden_host" }),
            context.RequestAborted);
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
            return true; // no authority: direct-to-socket HTTP/1.0 client, never a tunnel forward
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
