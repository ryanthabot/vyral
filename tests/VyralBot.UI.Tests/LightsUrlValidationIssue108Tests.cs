using System.Net.Http;
using VyralBot.Integrations.Lights;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #108: the webhook client must fail fast on a non-absolute or
/// non-http(s) configured URL (sending nothing, attaching no Bearer token),
/// and the Hue client must treat the bridge address as a bare host/IP and
/// Uri-escape the appKey / light-id path segments at every site — light ids
/// arrive as remote-controlled strings from bridge JSON.
/// </summary>
public class LightsUrlValidationIssue108Tests
{
    private static Task<(string? BridgeIp, string? AppKey, IReadOnlyList<string> LightIds)> HueConfig(
        string? ip = "192.168.1.2", string? key = "appkey", IReadOnlyList<string>? ids = null) =>
        Task.FromResult((ip, key, (IReadOnlyList<string>)(ids ?? [])));

    // --- (1) Webhook: invalid configured URLs send nothing -----------------

    [Theory]
    [InlineData("lights/local")]                       // relative
    [InlineData("/lights")]                            // relative
    [InlineData("ftp://example.com/lights")]           // non-http(s) scheme
    [InlineData("file:///tmp/lights")]                 // non-http(s) scheme
    [InlineData("http://")]                            // no host
    [InlineData("https://")]                           // no host
    [InlineData("://example.com/lights")]              // unparseable
    public async Task Webhook_InvalidUrl_FlashFailsFastAndSendsNothing(string url)
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Ok());
        var client = new WebhookLightsClient(
            () => Task.FromResult((url, (string?)"tok123")), handler);

        var result = await client.FlashAsync("#FF0000", times: 1, intervalMs: 50);

        Assert.Contains("webhook URL invalid", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("absolute http/https", result, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(handler.Requests);
        Assert.Empty(handler.AuthorizationHeaders);
        Assert.DoesNotContain("triggered", result, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("lights/local")]
    [InlineData("ftp://example.com/lights")]
    public async Task Webhook_InvalidUrl_SetPowerFailsFastAndSendsNothing(string url)
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Ok());
        var client = new WebhookLightsClient(
            () => Task.FromResult((url, (string?)"tok123")), handler);

        var result = await client.SetPowerAsync(true);

        Assert.Contains("webhook URL invalid", result, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(handler.Requests);
        Assert.Empty(handler.AuthorizationHeaders);
    }

    [Fact]
    public async Task Webhook_ValidAbsoluteHttpUrl_StillSends()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Ok());
        var client = new WebhookLightsClient(
            () => Task.FromResult(("https://example.com/lights", (string?)"tok123")), handler);

        var result = await client.FlashAsync("#FF0000", times: 1, intervalMs: 50);

        Assert.Contains("triggered", result, StringComparison.OrdinalIgnoreCase);
        Assert.Single(handler.Requests);
        Assert.Equal("Bearer tok123", handler.AuthorizationHeaders.Single());
    }

    // --- (2a) Hue: bridgeIp must be a bare host/IP --------------------------

    [Theory]
    [InlineData("http://192.168.1.2")]                  // scheme
    [InlineData("192.168.1.2/evil")]                    // path segment
    [InlineData("192.168.1.2?x=1")]                     // query
    [InlineData("192.168.1.2#frag")]                    // fragment
    [InlineData("192.168.1.2@evil.example")]            // user-info host steering
    [InlineData("192.168.1.2:8080")]                    // port — not a bare host
    public async Task Hue_InvalidBridgeIp_FlashAndPowerSendNothing(string ip)
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Ok());
        var client = new HueLightsClient(() => HueConfig(ip: ip, ids: ["1"]), handler);

        var flash = await client.FlashAsync("#FF0000", times: 1, intervalMs: 50);
        var power = await client.SetPowerAsync(true);

        Assert.Contains("invalid", flash, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("invalid", power, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Hue_BridgeIpWithSurroundingWhitespace_IsTrimmedAndStillWorks()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json("""{}"""));
        var client = new HueLightsClient(() => HueConfig(ip: " 192.168.1.2 "), handler);

        await client.GetLightsAsync();

        var req = Assert.Single(handler.Requests);
        Assert.Equal("http://192.168.1.2/api/appkey/lights", req.Url);
    }

    [Fact]
    public async Task Hue_InvalidBridgeIp_GetLightsThrowsAndSendsNothing()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Ok());
        var client = new HueLightsClient(() => HueConfig(ip: "192.168.1.2/evil"), handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetLightsAsync());

        Assert.Contains("invalid", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(handler.Requests);
    }

    // --- (2b) Hue: appKey segment is escaped --------------------------------

    [Fact]
    public async Task Hue_AppKeyWithSlashes_IsEscapedInGetLightsUrl()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json("""{}"""));
        var client = new HueLightsClient(() => HueConfig(key: "ke/y?x=1#frag"), handler);

        await client.GetLightsAsync();

        var req = Assert.Single(handler.Requests);
        Assert.Equal(
            "http://192.168.1.2/api/" + Uri.EscapeDataString("ke/y?x=1#frag") + "/lights",
            req.Url);
    }

    // --- (2c) Hue: light-id segment is escaped (configured ids) ------------

    [Fact]
    public async Task Hue_LightIdWithTraversalChars_IsEscapedInStateAndPutUrls()
    {
        var handler = new RecordingHandler((req, _) =>
            req.Method == HttpMethod.Get
                ? RecordingHandler.Json("""{"state":{"on":true,"xy":[0.3,0.3]}}""")
                : RecordingHandler.Ok());
        // ("../2?evil#frag" itself is now refused as a dot-segment id —
        // issue #260, see LightsDotSegmentIssue260Tests — so this escaping
        // test uses a traversal-char id with no dot-segment.)
        var client = new HueLightsClient(() => HueConfig(ids: ["seg/2?evil#frag"]), handler);

        var result = await client.SetPowerAsync(true);

        Assert.Equal("💡 Lights on.", result);
        var escaped = Uri.EscapeDataString("seg/2?evil#frag");
        // Snapshot GET + power PUT: both must carry the escaped segment and
        // neither may alter path/query (no traversal, no ?evil query).
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Contains($"/lights/{escaped}", r.Url));
        Assert.All(handler.Requests, r => Assert.DoesNotContain("?evil", r.Url, StringComparison.Ordinal));
        var put = Assert.Single(handler.Requests, r => r.Method == "PUT");
        Assert.Equal($"http://192.168.1.2/api/appkey/lights/{escaped}/state", put.Url);
    }

    [Fact]
    public async Task Hue_LightIdWithTraversalChars_IsEscapedInFlashGetStateAndPutUrls()
    {
        var handler = new RecordingHandler((req, _) =>
            req.Method == HttpMethod.Get
                ? RecordingHandler.Json("""{"state":{"on":true,"xy":[0.3,0.3]}}""")
                : RecordingHandler.Ok());
        var client = new HueLightsClient(() => HueConfig(ids: ["1/2?evil#frag"]), handler);

        var result = await client.FlashAsync("#FF0000", times: 1, intervalMs: 50);

        Assert.Contains("Flashed", result, StringComparison.Ordinal);
        var escaped = Uri.EscapeDataString("1/2?evil#frag");
        Assert.All(handler.Requests, r => Assert.Contains($"/lights/{escaped}", r.Url));
        Assert.DoesNotContain(handler.Requests, r => r.Url.Contains("/lights/1/2", StringComparison.Ordinal));
        Assert.DoesNotContain(handler.Requests, r => r.Url.Contains("?evil", StringComparison.Ordinal));
    }

    // --- (2d) Hue: light ids returned by the bridge JSON are escaped --------
    // Settings-manual-test fallback discovers reachable lights from bridge
    // JSON entry names; those names are remote-controlled strings.

    [Fact]
    public async Task Hue_BridgeReturnedLightId_IsEscapedWhenUsedAsTarget()
    {
        var handler = new RecordingHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath.EndsWith("/lights", StringComparison.Ordinal))
                return RecordingHandler.Json(
                    """{"1/2?evil#frag":{"name":"Rogue","state":{"on":true,"reachable":true}}}""");
            if (req.Method == HttpMethod.Get)
                return RecordingHandler.Json("""{"state":{"on":true,"xy":[0.3,0.3]}}""");
            return RecordingHandler.Ok();
        });
        var client = new HueLightsClient(() => HueConfig(ids: []), handler);

        var result = await client.FlashAsync("#FF0000", times: 1, intervalMs: 50, settingsManualTest: true);

        Assert.Contains("Flashed", result, StringComparison.Ordinal);
        var escaped = Uri.EscapeDataString("1/2?evil#frag");
        // Discovery list call itself must stay on /lights; every per-light
        // call (snapshot GET + flash PUT + restore PUT) uses the escaped id.
        var perLight = handler.Requests.Where(r => r.Url.Contains("/lights/", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, perLight.Count);
        Assert.All(perLight, r => Assert.Contains($"/lights/{escaped}", r.Url));
        Assert.DoesNotContain(handler.Requests, r => r.Url.Contains("/lights/1/2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Hue_LightIdWithSpace_IsEscapedInPutUrl()
    {
        // Capture AbsoluteUri (wire form): Uri.ToString() may unescape %20
        // back to a literal space, which would hide the escaping entirely.
        var captured = new List<string>();
        var handler = new RecordingHandler((req, _) =>
        {
            captured.Add(req.RequestUri!.AbsoluteUri);
            return req.Method == HttpMethod.Get
                ? RecordingHandler.Json("""{"state":{"on":true}}""")
                : RecordingHandler.Ok();
        });
        var client = new HueLightsClient(() => HueConfig(ids: ["light 1"]), handler);

        var result = await client.SetPowerAsync(true);

        Assert.Equal("💡 Lights on.", result);
        Assert.Equal(
            "http://192.168.1.2/api/appkey/lights/" + Uri.EscapeDataString("light 1") + "/state",
            captured[^1]);
    }

    // --- LightsManager gate peek mirrors the delegate refusals (issue #139
    // honesty pattern): an invalid URL/bridge must block at preflight, not
    // publish-and-audit first and fail only at execution. ------------------

    [Fact]
    public async Task Manager_CheckGate_InvalidWebhookUrl_BlocksWithInvalidMessage()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Ok());
        var manager = new LightsManager(
            () => Task.FromResult(new LightsConfig(
                "Webhook", WebhookUrl: "ftp://example.com/lights", WebhookToken: "tok", RequireLive: false)),
            handler);

        var blocked = await manager.CheckGateAsync(isFlash: true);

        Assert.Contains("webhook URL invalid", blocked, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Manager_CheckGate_InvalidHueBridgeIp_BlocksWithInvalidMessage()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Ok());
        var manager = new LightsManager(
            () => Task.FromResult(new LightsConfig(
                "Hue", HueBridgeIp: "192.168.1.2/evil", HueAppKey: "appkey", HueLightIds: ["1"], RequireLive: false)),
            handler);

        var blocked = await manager.CheckGateAsync(isFlash: true);

        Assert.Contains("bridge address invalid", blocked, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(handler.Requests);
    }
}
