using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Workflows.Models;
using VyralBot.Workflows.Nodes;
using Xunit;
using ExecutionContext = VyralBot.Workflows.Runtime.ExecutionContext;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #99: HttpRequestNode SSRF / unbounded response / header substitution /
/// non-2xx handling. Coverage:
///   * direct requests to loopback, RFC1918, link-local/metadata and other
///     non-public addresses are refused before any connection (proved against
///     a real loopback server that records contacts, and against literal-IP
///     URLs that must never reach the network);
///   * hostnames resolving to a non-public address (incl. mixed public+private
///     answers) are refused;
///   * every redirect hop is re-validated — a redirect to metadata or a
///     private host is blocked and never sent, public→public redirects work,
///     redirect loops stop at the cap, and credentials are stripped on a
///     cross-origin redirect;
///   * Headers and SaveAs are {variable}-substituted;
///   * non-2xx fails the node (error branch) while still storing
///     {http_status} and the body;
///   * the response body is capped at MaxResponseBytes (oversized → truncated
///     + fail; exactly-at-cap → success).
/// Fake-handler tests inject the node's internal seam with a resolver that
/// maps test hostnames to public addresses, so no real network is used there.
/// </summary>
public class HttpRequestNodeSecurityTests
{
    private const string PublicIp = "93.184.216.34"; // example.com's well-known public address

    private static WorkflowNode Node(params (string Key, string Value)[] config)
    {
        var node = new WorkflowNode { Type = "http_request" };
        foreach (var (key, value) in config)
            node.Config[key] = value;
        return node;
    }

    private static ExecutionContext Context()
    {
        var services = new ServiceCollection();
        return new ExecutionContext(services.BuildServiceProvider(), NullLogger.Instance);
    }

    private static Func<string, CancellationToken, Task<IPAddress[]>> ResolverFor(
        params (string Host, string Ip)[] overrides)
    {
        return (host, _) =>
        {
            foreach (var (h, ip) in overrides)
            {
                if (string.Equals(host, h, StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new[] { IPAddress.Parse(ip) });
            }
            return Task.FromResult(new[] { IPAddress.Parse(PublicIp) });
        };
    }

    private static HttpRequestNode SeamNode(FakeHandler handler,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null)
        => new(handler, resolver ?? ResolverFor());

    private static HttpResponseMessage Respond(HttpStatusCode status, string body, string? location = null)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/plain")
        };
        if (location is not null)
            response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    // ── direct SSRF: real loopback server must never be contacted ─────────

    [Fact]
    public async Task LoopbackUrl_IsBlockedAndServerNotContacted()
    {
        using var server = new MiniHttpServer((_, _) => (200, "OK", "internal-secret", null));
        var result = await new HttpRequestNode().ExecuteAsync(
            Node(("Method", "GET"), ("Url", server.Url("/"))), Context());

        Assert.False(result.Succeeded,
            $"loopback URL must be blocked before connecting, got success ({result.OutputValue})");
        Assert.Contains("non-public", result.Error);
        Assert.Equal(0, server.Hits("/"));
    }

    [Fact]
    public async Task RedirectToLoopback_TargetIsNeverFetched()
    {
        using var server = new MiniHttpServer((path, _) =>
            path.StartsWith("/start", StringComparison.Ordinal)
                ? (302, "Found", "", new Dictionary<string, string> { ["Location"] = "/target" })
                : (200, "OK", "internal-secret", null));

        var result = await new HttpRequestNode().ExecuteAsync(
            Node(("Method", "GET"), ("Url", server.Url("/start"))), Context());

        Assert.False(result.Succeeded,
            $"redirect to a loopback target must fail the node, got success ({result.OutputValue})");
        Assert.Equal(0, server.Hits("/target"));
    }

    // ── direct SSRF: literal non-public IPs (no network attempted) ────────

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data/")] // cloud metadata (link-local)
    [InlineData("http://127.0.0.1:8080/admin")]              // loopback
    [InlineData("http://10.1.2.3/")]                         // RFC1918
    [InlineData("http://172.16.5.4/")]                       // RFC1918
    [InlineData("http://172.31.255.255/")]                   // RFC1918 upper edge
    [InlineData("http://192.168.1.1/")]                      // RFC1918 (router admin)
    [InlineData("http://100.64.1.1/")]                       // CGNAT shared space
    [InlineData("http://0.0.0.0/")]                          // unspecified
    [InlineData("http://[::1]/")]                            // IPv6 loopback
    [InlineData("http://[fe80::1]/")]                        // IPv6 link-local
    [InlineData("http://[fd00::1]/")]                        // IPv6 unique-local
    [InlineData("https://[fd00:ec2::254]/")]                 // metadata-style ULA
    public async Task NonPublicLiteralUrls_AreBlockedWithoutConnecting(string url)
    {
        var result = await new HttpRequestNode().ExecuteAsync(
            Node(("Method", "GET"), ("Url", url)), Context());

        Assert.False(result.Succeeded, $"non-public URL {url} must be blocked");
        Assert.Contains("non-public", result.Error);
    }

    // ── address classification ────────────────────────────────────────────

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("1.1.1.1", true)]
    [InlineData("93.184.216.34", true)]
    [InlineData("172.15.0.1", true)]   // just below RFC1918 172.16/12
    [InlineData("172.32.0.1", true)]   // just above RFC1918 172.16/12
    [InlineData("2606:4700:4700::1111", true)]
    [InlineData("2001:4860:4860::8888", true)]
    [InlineData("::ffff:8.8.8.8", true)]          // v4-mapped public
    [InlineData("64:ff9b::808:808", true)]        // NAT64 embedding 8.8.8.8
    [InlineData("2002:808:808::1", true)]         // 6to4 embedding 8.8.8.8
    [InlineData("127.0.0.1", false)]
    [InlineData("10.0.0.5", false)]
    [InlineData("172.16.0.5", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("100.127.255.255", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("192.0.2.1", false)]
    [InlineData("198.51.100.1", false)]
    [InlineData("203.0.113.1", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("::", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("ff02::1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("100::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]        // v4-mapped loopback
    [InlineData("64:ff9b::a9fe:a9fe", false)]      // NAT64 embedding 169.254.169.254
    [InlineData("2002:7f00:1::1", false)]          // 6to4 embedding 127.0.0.1
    public void IsPublicAddress_ClassifiesSpecialRanges(string ip, bool expectedPublic)
    {
        Assert.Equal(expectedPublic, HttpRequestNode.IsPublicAddress(IPAddress.Parse(ip)));
    }

    // ── DNS-based SSRF (injected resolver + handler) ──────────────────────

    [Fact]
    public async Task HostnameResolvingToPrivate_IsBlockedAndNothingSent()
    {
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.OK, "should-not-be-fetched"));
        var node = SeamNode(handler, ResolverFor(("internal.example.com", "192.168.1.50")));

        var result = await node.ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://internal.example.com/admin")), Context());

        Assert.False(result.Succeeded);
        Assert.Contains("non-public", result.Error);
        Assert.Empty(handler.Urls);
    }

    [Fact]
    public async Task HostnameResolvingMixedPublicAndPrivate_IsBlocked()
    {
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.OK, "should-not-be-fetched"));
        var resolver = (string _, CancellationToken _) => Task.FromResult(
            new[] { IPAddress.Parse(PublicIp), IPAddress.Parse("10.0.0.9") });
        var node = SeamNode(handler, resolver);

        var result = await node.ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://sneaky.example.com/")), Context());

        Assert.False(result.Succeeded);
        Assert.Contains("non-public", result.Error);
        Assert.Empty(handler.Urls);
    }

    [Fact]
    public async Task PublicHostname_SucceedsAndStoresBodyAndStatus()
    {
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.OK, "{\"ok\":true}"));
        var ctx = Context();

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/data")), ctx);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("200", result.OutputValue);
        Assert.Equal("{\"ok\":true}", ctx.GetVariable(HttpRequestNode.DefaultSaveAs));
        Assert.Equal("200", ctx.GetVariable(HttpRequestNode.StatusCodeVariable));
        Assert.Single(handler.Urls);
    }

    [Fact]
    public async Task LiteralPublicAddress_IsAllowed()
    {
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.OK, "pub"));
        var ctx = Context();

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", $"http://{PublicIp}/path")), ctx);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("pub", ctx.GetVariable(HttpRequestNode.DefaultSaveAs));
    }

    // ── redirects ─────────────────────────────────────────────────────────

    [Fact]
    public async Task RedirectToMetadata_IsBlockedAndTargetNeverSent()
    {
        var handler = new FakeHandler(request =>
            request.RequestUri!.Host == "169.254.169.254"
                ? Respond(HttpStatusCode.OK, "cloud-secret")
                : Respond(HttpStatusCode.Found, "", "http://169.254.169.254/latest/meta-data/"));

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/start")), Context());

        Assert.False(result.Succeeded);
        Assert.Contains("non-public", result.Error);
        Assert.Single(handler.Urls);
        Assert.DoesNotContain(handler.Urls, u => u.Contains("169.254.169.254"));
    }

    [Fact]
    public async Task RedirectToPrivateHostname_IsBlocked()
    {
        var handler = new FakeHandler(request =>
            request.RequestUri!.Host == "router.example.com"
                ? Respond(HttpStatusCode.OK, "router-secret")
                : Respond(HttpStatusCode.Found, "", "https://router.example.com/admin"));
        var node = SeamNode(handler, ResolverFor(("router.example.com", "192.168.1.1")));

        var result = await node.ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/start")), Context());

        Assert.False(result.Succeeded);
        Assert.Contains("non-public", result.Error);
        Assert.Single(handler.Urls);
    }

    [Fact]
    public async Task RedirectPublicToPublic_Succeeds()
    {
        var handler = new FakeHandler(request =>
            request.RequestUri!.AbsolutePath == "/final"
                ? Respond(HttpStatusCode.OK, "done")
                : Respond(HttpStatusCode.Found, "", "https://example.org/final"));
        var ctx = Context();

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/start")), ctx);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("done", ctx.GetVariable(HttpRequestNode.DefaultSaveAs));
        Assert.Equal(2, handler.Urls.Count);
    }

    [Fact]
    public async Task RedirectLoop_FailsAtMaxRedirects()
    {
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.Found, "", "/loop"));

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/loop")), Context());

        Assert.False(result.Succeeded);
        Assert.Contains("redirect", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpRequestNode.MaxRedirects + 1, handler.Urls.Count);
    }

    [Fact]
    public async Task RedirectCrossOrigin_StripsAuthorizationHeader()
    {
        var handler = new FakeHandler(request =>
            request.RequestUri!.Host == "other.example.net"
                ? Respond(HttpStatusCode.OK, "done")
                : Respond(HttpStatusCode.Found, "", "https://other.example.net/final"));
        var ctx = Context();
        ctx.SetVariable("token", "secret-token-123");

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/start"),
                 ("Headers", "Authorization: Bearer {token}")), ctx);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(2, handler.Seen.Count);
        Assert.Equal("Bearer secret-token-123", handler.Seen[0].Header("Authorization"));
        Assert.True(handler.Seen[1].Header("Authorization") is null,
            "Authorization must not leak to a different origin on redirect");
    }

    [Fact]
    public async Task Redirect307_PreservesMethodAndBody()
    {
        var handler = new FakeHandler(request =>
            request.RequestUri!.AbsolutePath == "/final"
                ? Respond(HttpStatusCode.OK, "done")
                : Respond(HttpStatusCode.TemporaryRedirect, "", "/final"));
        var ctx = Context();

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "POST"), ("Url", "https://api.example.com/start"), ("Body", "{\"x\":1}")), ctx);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(2, handler.Seen.Count);
        Assert.Equal("POST", handler.Seen[1].Method);
        Assert.Equal("{\"x\":1}", handler.Seen[1].Body);
    }

    // ── substitution: Headers / SaveAs ────────────────────────────────────

    [Fact]
    public async Task Headers_AreVariableSubstituted()
    {
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.OK, "ok"));
        var ctx = Context();
        ctx.SetVariable("token", "secret-token-123");
        ctx.SetVariable("hdr", "X-Mode");

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/"),
                 ("Headers", "Authorization: Bearer {token}\nX-Api-Key: {token}\n{hdr}: fast")),
            ctx);

        Assert.True(result.Succeeded, result.Error);
        var sent = Assert.Single(handler.Seen);
        Assert.Equal("Bearer secret-token-123", sent.Header("Authorization"));
        Assert.Equal("secret-token-123", sent.Header("X-Api-Key"));
        Assert.Equal("fast", sent.Header("X-Mode"));
        Assert.DoesNotContain("{token}", sent.Header("Authorization"));
    }

    [Fact]
    public async Task SaveAs_IsVariableSubstituted()
    {
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.OK, "hello-body"));
        var ctx = Context();
        ctx.SetVariable("dest", "my_response");

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/"), ("SaveAs", "{dest}")), ctx);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("hello-body", ctx.GetVariable("my_response"));
    }

    // ── non-2xx fails (error branch), status/body still stored ────────────

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Non2xx_FailsNodeAndStoresStatusAndBody(HttpStatusCode status)
    {
        var handler = new FakeHandler(_ => Respond(status, "err-body"));
        var ctx = Context();

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/")), ctx);

        Assert.False(result.Succeeded, $"status {(int)status} must fail the node");
        Assert.Contains(((int)status).ToString(), result.Error);
        Assert.Equal(((int)status).ToString(), ctx.GetVariable(HttpRequestNode.StatusCodeVariable));
        Assert.Equal("err-body", ctx.GetVariable(HttpRequestNode.DefaultSaveAs));
    }

    [Fact]
    public async Task RedirectWithoutLocation_FailsAsNon2xx()
    {
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.Found, "no-location"));
        var ctx = Context();

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/")), ctx);

        Assert.False(result.Succeeded);
        Assert.Contains("302", result.Error);
        Assert.Equal("302", ctx.GetVariable(HttpRequestNode.StatusCodeVariable));
    }

    // ── response cap ──────────────────────────────────────────────────────

    [Fact]
    public async Task OversizedResponse_IsTruncatedAtCapAndFails()
    {
        string big = new('a', HttpRequestNode.MaxResponseBytes * 2);
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.OK, big));
        var ctx = Context();

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/big")), ctx);

        Assert.False(result.Succeeded, "an oversized (truncated) response must fail the node");
        Assert.Contains("truncated", result.Error, StringComparison.OrdinalIgnoreCase);
        string? stored = ctx.GetVariable(HttpRequestNode.DefaultSaveAs);
        Assert.NotNull(stored);
        Assert.Equal(HttpRequestNode.MaxResponseBytes, stored!.Length);
        Assert.Equal("200", ctx.GetVariable(HttpRequestNode.StatusCodeVariable));
    }

    [Fact]
    public async Task ResponseExactlyAtCap_SucceedsUntruncated()
    {
        string exact = new('b', HttpRequestNode.MaxResponseBytes);
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.OK, exact));
        var ctx = Context();

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/exact")), ctx);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(HttpRequestNode.MaxResponseBytes, ctx.GetVariable(HttpRequestNode.DefaultSaveAs)!.Length);
    }

    // ── pre-existing guardrails stay ──────────────────────────────────────

    [Fact]
    public async Task UnsupportedMethod_FailsWithoutSending()
    {
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.OK, "ok"));

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "PATCH"), ("Url", "https://api.example.com/")), Context());

        Assert.False(result.Succeeded);
        Assert.Empty(handler.Urls);
    }

    [Fact]
    public async Task InvalidHeaderLine_FailsWithoutSending()
    {
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.OK, "ok"));

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/"), ("Headers", "no-colon-here")), Context());

        Assert.False(result.Succeeded);
        Assert.Empty(handler.Urls);
    }

    // ── issue #133: query/fragment redaction in error messages ────────────

    private const string SecretQuery = "token=SECRET_TOKEN_133&api_key=SECRET_KEY_133";

    [Fact]
    public async Task Non2xxError_RedactsQueryAndFragmentFromUrl()
    {
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.InternalServerError, "err"));
        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"),
                 ("Url", $"https://api.example.com/data?{SecretQuery}#SECRET_FRAG_133")), Context());

        Assert.False(result.Succeeded);
        Assert.Contains("500", result.Error);
        Assert.DoesNotContain("SECRET", result.Error);
    }

    [Fact]
    public async Task InvalidUrlError_RedactsQueryFromUrl()
    {
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.OK, "ok"));
        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"),
                 ("Url", $"http://127.0.0.1%09/admin?{SecretQuery}")), Context());

        Assert.False(result.Succeeded);
        Assert.Empty(handler.Urls);
        Assert.DoesNotContain("SECRET", result.Error);
    }

    [Fact]
    public async Task BlockedNonPublicError_RedactsQueryFromUrl()
    {
        var result = await new HttpRequestNode().ExecuteAsync(
            Node(("Method", "GET"),
                 ("Url", $"http://127.0.0.1/admin?{SecretQuery}")), Context());

        Assert.False(result.Succeeded);
        Assert.Contains("non-public", result.Error);
        Assert.DoesNotContain("SECRET", result.Error);
    }

    [Fact]
    public async Task RedirectLoopError_RedactsQueryFromUrl()
    {
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.Found, "", "/loop"));
        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"),
                 ("Url", $"https://api.example.com/loop?{SecretQuery}")), Context());

        Assert.False(result.Succeeded);
        Assert.Contains("redirect", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SECRET", result.Error);
    }

    [Fact]
    public async Task RedirectToNonHttpError_RedactsQueryFromUrl()
    {
        var handler = new FakeHandler(_ =>
            Respond(HttpStatusCode.Found, "", $"ftp://files.example.com/x?{SecretQuery}"));
        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/start")), Context());

        Assert.False(result.Succeeded);
        Assert.DoesNotContain("SECRET", result.Error);
    }

    [Fact]
    public async Task TruncatedError_RedactsQueryFromUrl()
    {
        string big = new('a', HttpRequestNode.MaxResponseBytes * 2);
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.OK, big));
        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"),
                 ("Url", $"https://api.example.com/big?{SecretQuery}")), Context());

        Assert.False(result.Succeeded);
        Assert.Contains("truncated", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SECRET", result.Error);
    }

    // ── issue #161: server-supplied ReasonPhrase must be scrubbed ──────────

    private static HttpResponseMessage RespondWithReason(HttpStatusCode status, string reason, string body = "err")
    {
        var response = Respond(status, body);
        response.ReasonPhrase = reason;
        return response;
    }

    [Fact]
    public async Task Non2xxReasonPhrase_WithQueryToken_IsScrubbed()
    {
        var handler = new FakeHandler(_ =>
            RespondWithReason(HttpStatusCode.InternalServerError, "Oops ?token=SECRET_REASON_161#frag"));
        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/data")), Context());

        Assert.False(result.Succeeded);
        Assert.Contains("500", result.Error);
        Assert.DoesNotContain("SECRET", result.Error);
        Assert.DoesNotContain("token=", result.Error);
    }

    [Fact]
    public async Task Non2xxReasonPhrase_WithEmbeddedUrlCredentialsAndQuery_IsScrubbed()
    {
        var handler = new FakeHandler(_ =>
            RespondWithReason(HttpStatusCode.BadGateway,
                "Bad https://user:SECRET_PASS@example.com/x?token=SECRET_REASON_161#SECRET_FRAG"));
        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/data")), Context());

        Assert.False(result.Succeeded);
        Assert.Contains("502", result.Error);
        Assert.DoesNotContain("SECRET", result.Error);
        Assert.DoesNotContain("user:", result.Error);
    }

    [Fact]
    public async Task Non2xxReasonPhrase_ControlCharsStrippedAndLengthCapped()
    {
        // NB: HttpResponseMessage.ReasonPhrase setter rejects CR/LF/NUL, so use
        // the other control chars a hostile/buggy server (or handler) can carry.
        string evil = "Bad\u0001\u001f\u007fInjected" + new string('a', 1000);
        var handler = new FakeHandler(_ =>
            RespondWithReason(HttpStatusCode.InternalServerError, evil));
        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/data")), Context());

        Assert.False(result.Succeeded);
        Assert.Contains("500", result.Error);
        Assert.DoesNotContain("\r", result.Error);
        Assert.DoesNotContain("\n", result.Error);
        Assert.False(result.Error.Any(char.IsControl),
            "error must contain no control chars, found: " +
            string.Join(",", result.Error.Where(char.IsControl).Select(c => ((int)c).ToString())));
        // (Assert.DoesNotContain with a lone control-char substring misfires
        // in xUnit v3 — it reports a match at position 0 — so check chars directly.)
        Assert.False(result.Error.Contains('\u0001'));
        Assert.False(result.Error.Contains('\u001f'));
        Assert.False(result.Error.Contains('\u007f'));
        Assert.True(result.Error.Length < 500,
            $"reason phrase must be capped, error length was {result.Error.Length}");
    }

    [Fact]
    public async Task Non2xxReasonPhrase_BenignReasonIsPreserved()
    {
        var handler = new FakeHandler(_ =>
            RespondWithReason(HttpStatusCode.NotFound, "Not Found"));
        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/missing")), Context());

        Assert.False(result.Succeeded);
        Assert.Contains("404", result.Error);
        Assert.Contains("Not Found", result.Error);
    }

    // ── issue #189 (follow-up to #178/#161): exotic credential separators ─────
    // The #161 scrubbing only recognised "token=…" (plus a bare "Bearer …").
    // A hostile/buggy server can echo the same credential with a different
    // separator — "token:…", "token;…", "token = …", quoted values,
    // url-encoded separators ("%3A"/"%3D"/"%3B"), or an auth-scheme prefix
    // glued to its value ("Bearer:…", "Basic …") — and it must still never
    // reach the node error (and from there logs/chat). The numeric status
    // must survive every variant (#161/#133 semantics). Issue #204 adds
    // the percent-encoded-space separators ("%20"/"%09") to this theory;
    // see ReasonPhraseScrubbing204Tests for the full variant set.

    [Theory]
    [InlineData("Oops token:SECRET_REASON_189")]
    [InlineData("Oops token: SECRET_REASON_189")]
    [InlineData("Oops token;SECRET_REASON_189")]
    [InlineData("Oops token; SECRET_REASON_189")]
    [InlineData("Oops token = SECRET_REASON_189")]
    [InlineData("Oops token= \"SECRET_REASON_189\"")]
    [InlineData("Oops token:\"SECRET_REASON_189\"")]
    [InlineData("Oops \"token\":\"SECRET_REASON_189\"")]
    [InlineData("Oops token%3ASECRET_REASON_189")]
    [InlineData("Oops token%3aSECRET_REASON_189")]
    [InlineData("Oops token%3DSECRET_REASON_189")]
    [InlineData("Oops token%3BSECRET_REASON_189")]
    [InlineData("Oops token%3D%22SECRET_REASON_189%22")]
    [InlineData("Oops password:SECRET_REASON_189")]
    [InlineData("Oops api_key: SECRET_REASON_189")]
    [InlineData("Oops Bearer:SECRET_REASON_189")]
    [InlineData("Oops Bearer=SECRET_REASON_189")]
    [InlineData("Oops Authorization:Bearer SECRET_REASON_189")]
    [InlineData("Oops Authorization: Bearer SECRET_REASON_189")]
    [InlineData("Oops token: Bearer SECRET_REASON_189")]
    [InlineData("Oops Basic SECRET_REASON_189")]
    [InlineData("Oops Basic:SECRET_REASON_189")]
    // Issue #204: percent-encoded-space ("%20"/"%09") separators, glued
    // and spaced — the shared scrubber must drop the value either way.
    [InlineData("Oops token%20SECRET_REASON_189")]
    [InlineData("Oops token%09SECRET_REASON_189")]
    [InlineData("Oops Bearer%20SECRET_REASON_189")]
    [InlineData("Oops Bearer%09SECRET_REASON_189")]
    [InlineData("Oops token %20 SECRET_REASON_189")]
    [InlineData("Oops token%20%20SECRET_REASON_189")]
    public async Task Non2xxReasonPhrase_ExoticCredentialSeparator_IsScrubbed(string reason)
    {
        var handler = new FakeHandler(_ =>
            RespondWithReason(HttpStatusCode.InternalServerError, reason));
        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/data")), Context());

        Assert.False(result.Succeeded);
        Assert.Contains("500", result.Error);
        Assert.DoesNotContain("SECRET_REASON_189", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Not Found")]
    [InlineData("Internal Server Error")]
    [InlineData("Service Unavailable")]
    [InlineData("Bad Request: missing field")]
    [InlineData("Token Expired")]
    [InlineData("Key Not Found")]
    [InlineData("I'm a teapot")]
    public async Task Non2xxReasonPhrase_BenignPhrases_ArePreservedUnchanged(string reason)
    {
        var handler = new FakeHandler(_ =>
            RespondWithReason(HttpStatusCode.NotFound, reason));
        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/missing")), Context());

        Assert.False(result.Succeeded);
        Assert.Contains("404", result.Error);
        Assert.Contains(reason, result.Error);
    }

    [Fact]
    public async Task TransportError_RedactsQueryEmbeddedInExceptionMessage()
    {
        var handler = new FakeHandler(request =>
            throw new HttpRequestException($"send failed for {request.RequestUri}"));
        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"),
                 ("Url", $"https://api.example.com/data?{SecretQuery}")), Context());

        Assert.False(result.Succeeded);
        Assert.DoesNotContain("SECRET", result.Error);
    }

    [Fact]
    public async Task ResolveError_RedactsQueryEmbeddedInResolverMessage()
    {
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.OK, "ok"));
        Func<string, CancellationToken, Task<IPAddress[]>> resolver = (_, _) =>
            throw new InvalidOperationException(
                $"explode https://api.example.com/?{SecretQuery}");
        var result = await SeamNode(handler, resolver).ExecuteAsync(
            Node(("Method", "GET"),
                 ("Url", $"https://api.example.com/data?{SecretQuery}")), Context());

        Assert.False(result.Succeeded);
        Assert.Empty(handler.Urls);
        Assert.DoesNotContain("SECRET", result.Error);
    }

    // ── issue #133: exotic IP spellings must never be fetched as public ───

    [Theory]
    // decimal / short forms of non-public addresses (Uri normalises; pin it)
    [InlineData("http://2130706433/")]                    // 127.0.0.1 decimal
    [InlineData("http://3232235777/")]                    // 192.168.1.1 decimal
    [InlineData("http://2852039166/latest/meta-data/")]   // 169.254.169.254 decimal
    [InlineData("http://0/")]                             // 0.0.0.0
    [InlineData("http://127.1/")]                         // short form
    [InlineData("http://192.168.257/")]                   // short form, last part spans 2 octets
    // octal forms
    [InlineData("http://0177.0.0.1/")]
    [InlineData("http://017700000001/")]
    [InlineData("http://0177.1/")]
    // hex forms
    [InlineData("http://0x7f.0.0.1/")]
    [InlineData("http://0x7f000001/")]
    [InlineData("http://0x7f.1/")]
    [InlineData("http://0xa9fea9fe/latest/meta-data/")]
    [InlineData("http://0X7F000001/")]
    // trailing-dot forms (Uri keeps the dot; must still classify the literal)
    [InlineData("http://127.0.0.1./")]
    [InlineData("http://192.168.1.1./")]
    [InlineData("http://2130706433./")]
    [InlineData("http://0x7f.0.0.1./")]
    [InlineData("http://0177.0.0.01./")]
    // IPv6 zone id
    [InlineData("http://[fe80::1%25en0]/")]
    public async Task ExoticSpellingNonPublicUrls_AreBlockedAndNeverSent(string url)
    {
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.OK, "should-not-be-fetched"));

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", url)), Context());

        Assert.False(result.Succeeded, $"exotic non-public URL {url} must be blocked");
        Assert.Contains("non-public", result.Error);
        Assert.Empty(handler.Urls);
    }

    [Theory]
    // public addresses in exotic spellings normalise safely and stay allowed
    [InlineData("http://134744072/")]   // 8.8.8.8 decimal
    [InlineData("http://0x08080808/")]  // 8.8.8.8 hex
    [InlineData("http://010.0.0.010/")] // 8.0.0.8 octal
    [InlineData("http://8.8.8.8./")]    // trailing-dot public literal
    public async Task ExoticSpellingPublicUrls_AreAllowed(string url)
    {
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.OK, "pub"));

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", url)), Context());

        Assert.True(result.Succeeded, result.Error);
        Assert.Single(handler.Urls);
    }

    [Theory]
    [InlineData("http://0xa9fea9fe/latest/meta-data/")]      // hex metadata via redirect
    [InlineData("http://169.254.169.254./latest/meta-data/")] // trailing-dot metadata via redirect
    [InlineData("http://2130706433/")]                        // decimal loopback via redirect
    public async Task RedirectToExoticNonPublic_TargetIsNeverSent(string location)
    {
        var handler = new FakeHandler(request =>
            request.RequestUri!.AbsolutePath == "/start"
                ? Respond(HttpStatusCode.Found, "", location)
                : Respond(HttpStatusCode.OK, "cloud-secret"));

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/start")), Context());

        Assert.False(result.Succeeded);
        Assert.Contains("non-public", result.Error);
        Assert.Single(handler.Urls);
    }

    [Theory]
    [InlineData("127.0.0.1\r\n")]
    [InlineData("127.0.0.1%09")]
    [InlineData("%31%32%37.0.0.1")]
    [InlineData("127.0.0.1\t.evil.com")]
    [InlineData("127.0.0.1%0d%0a.evil.com")]
    public async Task SubstitutedUrlWithCrlfOrWhitespaceInHost_IsBlocked(string args)
    {
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.OK, "should-not-be-fetched"));
        var ctx = Context();
        ctx.SetVariable("args", args);

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "http://{args}/")), ctx);

        Assert.False(result.Succeeded, $"host args '{args}' must be blocked");
        Assert.Empty(handler.Urls);
    }

    [Fact]
    public async Task SubstitutedUrlWithCrlfInPath_IsEncodedSafelyNotInjected()
    {
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.OK, "ok"));
        var ctx = Context();
        ctx.SetVariable("args", "foo\r\nInjected: evil");

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com/{args}")), ctx);

        Assert.True(result.Succeeded, result.Error);
        var sent = Assert.Single(handler.Seen);
        Assert.DoesNotContain("\r", sent.Url);
        Assert.DoesNotContain("\n", sent.Url);
        Assert.Contains("%0D%0A", sent.Url, StringComparison.OrdinalIgnoreCase);
        Assert.False(sent.Headers.ContainsKey("Injected"),
            "CRLF in a substituted URL must not inject headers");
    }

    [Fact]
    public async Task TrailingDotPublicHostname_StillResolvesAndSucceeds()
    {
        var handler = new FakeHandler(_ => Respond(HttpStatusCode.OK, "ok"));

        var result = await SeamNode(handler).ExecuteAsync(
            Node(("Method", "GET"), ("Url", "https://api.example.com./data")), Context());

        Assert.True(result.Succeeded, result.Error);
        Assert.Single(handler.Urls);
    }

    // ── fakes ─────────────────────────────────────────────────────────────

    private sealed record SeenRequest(string Method, string Url, string? Body,
        IReadOnlyDictionary<string, string> Headers)
    {
        public string? Header(string name)
            => Headers.TryGetValue(name, out var v) ? v : null;
    }

    private sealed class FakeHandler(
        Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Urls { get; } = new();
        public List<SeenRequest> Seen { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.AbsoluteUri; // wire form (ToString() unescapes it)
            Urls.Add(url);
            string? body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in request.Headers)
                headers[h.Key] = string.Join(", ", h.Value);
            Seen.Add(new SeenRequest(request.Method.Method, url, body, headers));
            return respond(request);
        }
    }

    /// <summary>Minimal single-request-per-connection HTTP server on loopback.</summary>
    private sealed class MiniHttpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Func<string, Dictionary<string, string>, (int Status, string Reason, string Body, Dictionary<string, string>? Headers)> _respond;
        private readonly Dictionary<string, int> _hits = new();
        private readonly object _gate = new();

        public MiniHttpServer(Func<string, Dictionary<string, string>, (int, string, string, Dictionary<string, string>?)> respond)
        {
            _respond = respond;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        public string Url(string path) => $"http://127.0.0.1:{Port}{path}";

        public int Hits(string path)
        {
            lock (_gate) return _hits.TryGetValue(path, out var n) ? n : 0;
        }

        private async Task AcceptLoopAsync()
        {
            while (true)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); }
                catch (Exception) { return; }
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            await using (var stream = client.GetStream())
            {
                var buffer = new byte[16384];
                int total = 0;
                while (total < buffer.Length)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(total));
                    if (read == 0) return;
                    total += read;
                    if (Encoding.ASCII.GetString(buffer, 0, total).Contains("\r\n\r\n", StringComparison.Ordinal))
                        break;
                }

                string requestText = Encoding.ASCII.GetString(buffer, 0, total);
                string[] lines = requestText.Split("\r\n");
                string path = lines.Length > 0 ? lines[0].Split(' ').ElementAtOrDefault(1) ?? "/" : "/";
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in lines.Skip(1))
                {
                    int colon = line.IndexOf(':');
                    if (colon > 0)
                        headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                }

                lock (_gate)
                {
                    _hits[path] = _hits.TryGetValue(path, out var n) ? n + 1 : 1;
                }

                var (status, reason, body, extra) = _respond(path, headers);
                byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
                var head = Encoding.ASCII.GetBytes(string.Join("\r\n",
                    new[] { $"HTTP/1.1 {status} {reason}", "Connection: close", $"Content-Length: {bodyBytes.Length}" }
                        .Concat((extra ?? new()).Select(kv => $"{kv.Key}: {kv.Value}"))
                        .Append(string.Empty).Append(string.Empty)));
                await stream.WriteAsync(head);
                await stream.WriteAsync(bodyBytes);
                await stream.FlushAsync();
            }
        }

        public void Dispose() => _listener.Stop();
    }
}
