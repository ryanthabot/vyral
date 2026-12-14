using System.Net.Http;
using VyralBot.Integrations.Lights;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #260: dot-segment Hue light ids (".", "..", encoded forms such as
/// "%2e%2e", and "....//" style traversal ids) must be rejected before any
/// HTTP call instead of escaping through — dots are unreserved, so
/// EscapeDataString leaves "." / ".." untouched and they can alter Hue
/// bridge path resolution. Normal ids (including dotted ones like
/// "my.light.1") must keep working.
/// </summary>
public class LightsDotSegmentIssue260Tests
{
    private static Task<(string? BridgeIp, string? AppKey, IReadOnlyList<string> LightIds)> HueConfig(
        IReadOnlyList<string> ids) =>
        Task.FromResult(((string?)"192.168.1.2", (string?)"appkey", ids));

    private static RecordingHandler StateHandler() => new((req, _) =>
        req.Method == HttpMethod.Get
            ? RecordingHandler.Json("""{"state":{"on":true,"xy":[0.3,0.3]}}""")
            : RecordingHandler.Ok());

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("...")]
    [InlineData("%2e%2e")]
    [InlineData("%2E%2E")]
    [InlineData(".%2e")]
    [InlineData("%2e.")]
    [InlineData("%252e%252e")]      // double-encoded ".."
    [InlineData("....//")]
    [InlineData("./")]
    [InlineData("../")]
    [InlineData("..\\")]
    [InlineData("%2e%2e%2f")]       // encoded "../"
    [InlineData("....//2")]
    [InlineData("a/../b")]
    public async Task Hue_DotSegmentLightId_FlashAndPowerRefusedBeforeAnyHttp(string id)
    {
        var handler = StateHandler();
        var client = new HueLightsClient(() => HueConfig([id]), handler);

        var flash = await client.FlashAsync("#FF0000", times: 1, intervalMs: 50);
        var power = await client.SetPowerAsync(true);

        Assert.Contains("light id invalid", flash, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("light id invalid", power, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Hue_MixedNormalAndDotSegmentIds_RefusesWholeBatchBeforeAnyHttp()
    {
        var handler = StateHandler();
        var client = new HueLightsClient(() => HueConfig(["1", ".."]), handler);

        var result = await client.SetPowerAsync(true);

        Assert.Contains("light id invalid", result, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Hue_BridgeReturnedDotSegmentId_IsNotUsedAsTarget()
    {
        var handler = new RecordingHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get
                && req.RequestUri!.AbsolutePath.EndsWith("/lights", StringComparison.Ordinal))
                return RecordingHandler.Json(
                    """{"..":{"name":"Rogue","state":{"on":true,"reachable":true}}}""");
            if (req.Method == HttpMethod.Get)
                return RecordingHandler.Json("""{"state":{"on":true,"xy":[0.3,0.3]}}""");
            return RecordingHandler.Ok();
        });
        var client = new HueLightsClient(() => HueConfig([]), handler);

        var result = await client.FlashAsync("#FF0000", times: 1, intervalMs: 50, settingsManualTest: true);

        Assert.Contains("light id invalid", result, StringComparison.OrdinalIgnoreCase);
        // Only the discovery list call may happen — no per-light call to the dot id.
        Assert.All(handler.Requests, r => Assert.EndsWith("/lights", r.Url));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("my.light.1")]
    [InlineData("1.2")]
    [InlineData(".hidden")]
    public async Task Hue_NormalIdsWithDots_StillWork(string id)
    {
        var handler = StateHandler();
        var client = new HueLightsClient(() => HueConfig([id]), handler);

        var result = await client.SetPowerAsync(true);

        Assert.Equal("💡 Lights on.", result);
        Assert.Equal(2, handler.Requests.Count); // snapshot GET + PUT
    }

    [Fact]
    public async Task Manager_CheckGate_DotSegmentLightId_BlocksBeforeAnyHttp()
    {
        var handler = StateHandler();
        var manager = new LightsManager(
            () => Task.FromResult(new LightsConfig(
                "Hue", HueBridgeIp: "192.168.1.2", HueAppKey: "appkey",
                HueLightIds: ["%2e%2e"], RequireLive: false)),
            handler);

        var blocked = await manager.CheckGateAsync(isFlash: true);

        Assert.Contains("light id invalid", blocked, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(".", true)]
    [InlineData("..", true)]
    [InlineData("...", true)]
    [InlineData("%2e%2e", true)]
    [InlineData("%252e%252e", true)]
    [InlineData("....//", true)]
    [InlineData("a/../b", true)]
    [InlineData("1", false)]
    [InlineData("my.light.1", false)]
    [InlineData("1.2", false)]
    [InlineData(".hidden", false)]
    [InlineData("light..1", false)]
    [InlineData("seg/2?evil#frag", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void IsDotSegmentLightId_ClassifiesEncodedAndNormalIds(string? id, bool expected) =>
        Assert.Equal(expected, HueLightsClient.IsDotSegmentLightId(id));

    [Fact]
    public async Task Manager_Execution_DotSegmentLightId_RefusedBeforeAnyHttp()
    {
        foreach (var isFlash in new[] { true, false })
        {
            var handler = StateHandler();
            var manager = new LightsManager(
                () => Task.FromResult(new LightsConfig(
                    "Hue", HueBridgeIp: "192.168.1.2", HueAppKey: "appkey",
                    HueLightIds: [".."], RequireLive: false)),
                handler);

            var result = isFlash
                ? await manager.FlashAsync("#FF0000", times: 1, intervalMs: 50)
                : await manager.SetPowerAsync(true);

            Assert.Contains("light id invalid", result, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(handler.Requests);
        }
    }

    [Fact]
    public async Task Manager_CheckGate_NormalLightId_Passes()
    {
        var handler = StateHandler();
        var manager = new LightsManager(
            () => Task.FromResult(new LightsConfig(
                "Hue", HueBridgeIp: "192.168.1.2", HueAppKey: "appkey",
                HueLightIds: ["my.light.1"], RequireLive: false)),
            handler);

        var blocked = await manager.CheckGateAsync(isFlash: true);

        Assert.Null(blocked);
        Assert.Empty(handler.Requests);
    }
}
