using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Middleware;
using VyralBot.Api.Services;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.EventBus.Events;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #86 acceptance tests, exercised against the real embedded Kestrel
/// pipeline (<see cref="WebServerService"/>). The same server is loopback-only
/// on the socket, but an ngrok tunnel forwards the whole port: a request that
/// arrives through the tunnel carries the tunnel's public hostname in its
/// Host header. The host-header gate must therefore:
/// - answer 403 for every tunnel-host request except the signature-checked
///   <c>/webhooks/kick</c> and the Bearer-gated <c>/api</c> branch, and
/// - leave loopback-Host behaviour completely unchanged (OBS browser sources,
///   /chatfeed, /leaderboard, /songs, /sounds, /audio-ws all keep working
///   exactly as before for a local page).
///
/// Raw TCP requests are used so the Host header can be set to the tunnel
/// hostname while still connecting to the loopback listener — exactly the
/// shape an ngrok-forwarded request has by the time Kestrel sees it.
/// Allowed-path assertions check "not 403" rather than a downstream status,
/// because the downstream outcome (401 signature / 503 api_disabled) belongs
/// to the next middleware in the chain, not to the gate.
/// </summary>
public class TunnelHostGateTests : IAsyncLifetime
{
    private const string TunnelHost = "abc123.ngrok-free.app";

    private ServiceProvider? _parentServices;
    private EventBus? _eventBus;
    private WebServerService? _server;
    private int _port;

    public async Task InitializeAsync()
    {
        // Issue #194: never probe-and-release a port. Start on listener-
        // assigned ephemeral port 0 and read the bound port back from the
        // server; StartAsync returns only once the host signals it is
        // listening (ApplicationStarted), so no sleep/poll readiness guess
        // is needed either. A failed *start* (only) is retried with a fresh
        // server — under full-suite parallel load that absorbs a transient
        // host-start stall without masking any gate assertion below.
        for (var attempt = 1; ; attempt++)
        {
            _eventBus = new EventBus(NullLogger<EventBus>.Instance);
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            services.AddSingleton<IEventBus>(_eventBus);
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
            _parentServices = services.BuildServiceProvider();

            _server = new WebServerService(NullLogger<WebServerService>.Instance, _parentServices);
            if (await _server.StartAsync(0))
            {
                break;
            }

            // Tear this attempt down before retrying (or giving up).
            await _server.StopAsync();
            _server.Dispose();
            _server = null;
            _eventBus.Dispose();
            _eventBus = null;
            _parentServices.Dispose();
            _parentServices = null;

            Assert.True(attempt < 3, "embedded web server failed to start on ephemeral port 0 after 3 attempts");
        }

        _port = _server!.Port;
        Assert.True(_port > 0, $"server started on port 0 but reports Port={_port}");

        // Listening already (readiness signalled by StartAsync): the first
        // health request must answer, with no polling.
        Assert.Equal(200, await RawStatusAsync(LoopbackHost, "GET", "/webhooks/health"));
    }

    public async Task DisposeAsync()
    {
        if (_server != null)
        {
            await _server.StopAsync();
            _server.Dispose();
        }

        _eventBus?.Dispose();
        _parentServices?.Dispose();
    }

    private string LoopbackHost => $"localhost:{_port}";
    private string LoopbackIpHost => $"127.0.0.1:{_port}";

    // ── Tunnel host denied ─────────────────────────────────────────────

    [Theory]
    [InlineData("GET", "/chatfeed/data", null)]
    [InlineData("GET", "/leaderboard/data", null)]
    [InlineData("GET", "/songs/queue", null)]
    [InlineData("POST", "/songs/played", "{}")]
    [InlineData("POST", "/songs/title", "{}")]
    [InlineData("GET", "/audio-ws", null)]
    [InlineData("GET", "/sounds/nothing.mp3", null)]
    [InlineData("GET", "/audio.html", null)]
    [InlineData("GET", "/webhooks/health", null)]
    [InlineData("GET", "/", null)]
    [InlineData("GET", "/api/%2e%2e/chatfeed/data", null)] // encoded dot-segment traversal off an allowed prefix
    [InlineData("GET", "/api/../chatfeed/data", null)]
    public async Task TunnelHost_DeniedPaths_Return403(string method, string path, string? body)
    {
        var status = await RawStatusAsync(TunnelHost, method, path, body);

        Assert.Equal(403, status);
    }

    // ── Tunnel host allowed (downstream auth still applies) ────────────

    [Theory]
    [InlineData("POST", "/webhooks/kick", "{}")] // signature middleware answers 401
    [InlineData("GET", "/api/status", null)]      // Bearer middleware answers 503/401
    [InlineData("GET", "/api/version", null)]
    public async Task TunnelHost_AllowedPaths_AreNotBlockedByGate(string method, string path, string? body)
    {
        var status = await RawStatusAsync(TunnelHost, method, path, body);

        Assert.NotEqual(403, status);
    }

    // ── Loopback host unaffected ───────────────────────────────────────

    [Theory]
    [InlineData("GET", "/chatfeed/data", null)]
    [InlineData("GET", "/leaderboard/data", null)]
    [InlineData("POST", "/songs/played", "{}")]
    [InlineData("GET", "/audio-ws", null)]
    [InlineData("GET", "/audio.html", null)]
    [InlineData("GET", "/webhooks/health", null)]
    [InlineData("POST", "/webhooks/kick", "{}")]
    [InlineData("GET", "/api/status", null)]
    public async Task LoopbackHost_AllPathsUnaffected(string method, string path, string? body)
    {
        var status = await RawStatusAsync(LoopbackHost, method, path, body);

        Assert.NotEqual(403, status);
    }

    [Fact]
    public async Task LoopbackIpHost_AllPathsUnaffected()
    {
        var chatfeed = await RawStatusAsync(LoopbackIpHost, "GET", "/chatfeed/data");
        var health = await RawStatusAsync(LoopbackIpHost, "GET", "/webhooks/health");

        Assert.NotEqual(403, chatfeed);
        Assert.Equal(200, health);
    }

    // ── Raw HTTP helper ────────────────────────────────────────────────

    private async Task<int> RawStatusAsync(string host, string method, string path, string? body = null)
    {
        // One budget covers connect + write + read. 30s is generous headroom
        // for a heavily parallel-loaded suite while still bounding a hang.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _port, timeout.Token);
        await using var stream = client.GetStream();

        var bodyBytes = body is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(body);
        var builder = new StringBuilder();
        builder.Append($"{method} {path} HTTP/1.1\r\n");
        builder.Append($"Host: {host}\r\n");
        builder.Append("Connection: close\r\n");
        if (body is not null)
        {
            builder.Append("Content-Type: application/json\r\n");
            builder.Append($"Content-Length: {bodyBytes.Length}\r\n");
        }

        builder.Append("\r\n");
        var headerBytes = Encoding.ASCII.GetBytes(builder.ToString());
        await stream.WriteAsync(headerBytes, timeout.Token);
        if (bodyBytes.Length > 0)
        {
            await stream.WriteAsync(bodyBytes, timeout.Token);
        }

        await stream.FlushAsync(timeout.Token);

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var statusLine = await reader.ReadLineAsync(timeout.Token);
        Assert.False(string.IsNullOrEmpty(statusLine), $"no HTTP response for {method} {path} Host={host}");
        // "HTTP/1.1 403 Forbidden"
        var parts = statusLine!.Split(' ', 3);
        Assert.True(parts.Length >= 2 && int.TryParse(parts[1], out _), $"unparseable status line: {statusLine}");
        return int.Parse(parts[1]);
    }
}

/// <summary>
/// Direct unit pinning of <see cref="TunnelHostGateMiddleware"/> edge cases
/// (host spellings, segment boundaries, casing) that the raw-TCP integration
/// tests above do not need a live Kestrel for: the next delegate records
/// whether the gate let the request through at all — downstream auth
/// (Kick signature / Control API Bearer) is covered by its own tests and
/// is intentionally not re-decided here.
/// </summary>
public class TunnelHostGateMiddlewareTests
{
    private static async Task<(int StatusCode, bool NextCalled, string Body)> InvokeAsync(string? host, string path, string? forwardedHost = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = path;
        if (!string.IsNullOrEmpty(host))
        {
            context.Request.Host = new HostString(host);
        }

        if (!string.IsNullOrEmpty(forwardedHost))
        {
            context.Request.Headers["X-Forwarded-Host"] = forwardedHost;
        }

        var bodyStream = new MemoryStream();
        context.Response.Body = bodyStream;

        var nextCalled = false;
        var middleware = new TunnelHostGateMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            NullLogger<TunnelHostGateMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        bodyStream.Position = 0;
        var body = await new StreamReader(bodyStream).ReadToEndAsync();
        return (context.Response.StatusCode, nextCalled, body);
    }

    [Theory]
    [InlineData("/chatfeed/data")]
    [InlineData("/leaderboard/data")]
    [InlineData("/songs/queue")]
    [InlineData("/songs/played")]
    [InlineData("/songs/title")]
    [InlineData("/audio-ws")]
    [InlineData("/sounds/x.mp3")]
    [InlineData("/audio.html")]
    [InlineData("/poll/data")]
    [InlineData("/counters/death")]
    [InlineData("/goals/data")]
    [InlineData("/webhooks/health")]
    [InlineData("/webhooks")]
    [InlineData("/webhooks/kickfoo")] // segment boundary: not the kick branch
    [InlineData("/apix")]             // segment boundary: not the /api branch
    [InlineData("/apiary")]
    [InlineData("/health")]
    [InlineData("/")]
    public async Task TunnelHost_DeniedPaths_Return403_AndNeverReachNext(string path)
    {
        var (status, nextCalled, body) = await InvokeAsync("abc123.ngrok-free.app", path);

        Assert.Equal(403, status);
        Assert.False(nextCalled);
        Assert.Contains("forbidden_host", body);
    }

    [Theory]
    [InlineData("/webhooks/kick")]
    [InlineData("/webhooks/kick/")]
    [InlineData("/Webhooks/Kick")] // casing: StartsWithSegments is case-insensitive
    [InlineData("/api")]
    [InlineData("/api/")]
    [InlineData("/api/status")]
    [InlineData("/API/STATUS")]
    public async Task TunnelHost_AllowedBranches_ReachNext(string path)
    {
        var (status, nextCalled, _) = await InvokeAsync("abc123.ngrok-free.app", path);

        Assert.True(nextCalled, $"gate should pass {path} through to its auth middleware");
        Assert.NotEqual(403, status);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("localhost:5000")]
    [InlineData("LOCALHOST")]
    [InlineData("LocalHost:5000")]
    [InlineData("localhost.")]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.1:5000")]
    [InlineData("127.0.0.2")]
    [InlineData("[::1]")]
    [InlineData("[::1]:5000")]
    public async Task LoopbackHosts_ReachNext_ForAnyPath(string host)
    {
        var (status, nextCalled, _) = await InvokeAsync(host, "/chatfeed/data");

        Assert.True(nextCalled, $"loopback host {host} should be unaffected");
        Assert.NotEqual(403, status);
    }

    [Theory]
    [InlineData("192.168.1.20:5000")]
    [InlineData("example.com")]
    [InlineData("localhost.evil.com")]
    [InlineData("notlocalhost")]
    public async Task NonLoopbackHosts_DeniedOutsideAllowedBranches(string host)
    {
        var (status, nextCalled, _) = await InvokeAsync(host, "/chatfeed/data");

        Assert.Equal(403, status);
        Assert.False(nextCalled);
    }

    [Theory]
    [InlineData("/api/../chatfeed/data")]
    [InlineData("/webhooks/kick/../sounds/x.mp3")]
    [InlineData("/api/./status")]
    [InlineData("/api/%2e%2e/chatfeed/data")]
    public async Task TunnelHost_DotSegmentPaths_DeniedEvenOnAllowedBranches(string path)
    {
        var (status, nextCalled, _) = await InvokeAsync("abc123.ngrok-free.app", path);

        Assert.Equal(403, status);
        Assert.False(nextCalled);
    }

    [Fact]
    public async Task TunnelHost_ForwardedHostSpoof_IsIgnored()
    {
        var (status, nextCalled, _) = await InvokeAsync("abc123.ngrok-free.app", "/chatfeed/data", forwardedHost: "localhost");

        Assert.Equal(403, status);
        Assert.False(nextCalled);
    }

    [Fact]
    public async Task MissingHost_PassesThrough()
    {
        // HTTP/1.0 clients send no authority; such a request can only have
        // arrived by connecting to the loopback socket directly (the tunnel
        // edge always supplies its authority), so the gate must not break it.
        var (status, nextCalled, _) = await InvokeAsync(null, "/chatfeed/data");

        Assert.True(nextCalled);
        Assert.NotEqual(403, status);
    }
}
