using System.Net.Http;
using Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.StreamEffects;
using VyralBot.Integrations.Lights;
using VyralBot.Workflows.Abstractions;
using VyralBot.Workflows.Models;
using VyralBot.Workflows.Nodes;
using ExecutionContext = VyralBot.Workflows.Runtime.ExecutionContext;

namespace VyralBot.UI.Tests;

/// <summary>
/// Coverage for the workflow lights blocks (<see cref="LightsFlashNode"/> /
/// <see cref="LightsPowerNode"/>): the BlockCatalog palette entries, the
/// BuiltInNodes registry mapping, recording-fake ILightsService success /
/// failure / missing-service behavior, config defaults + clamping and
/// {variable} substitution, plus the LightsServiceAdapter mapping over a
/// fake ILightsClient (💡/✅/webhook-success vs ⚠️/❌ and throws).
/// </summary>
public class WorkflowLightsNodesTests
{
    private static WorkflowNode Node(string type, params (string Key, string Value)[] config)
    {
        var node = new WorkflowNode { Type = type };
        foreach (var (key, value) in config)
        {
            node.Config[key] = value;
        }
        return node;
    }

    private static ExecutionContext Context(
        ILightsService? lights,
        CancellationToken cancellationToken = default)
    {
        var services = new ServiceCollection();
        if (lights is not null)
        {
            services.AddSingleton(lights);
        }
        return new ExecutionContext(services.BuildServiceProvider(), NullLogger.Instance, cancellationToken);
    }

    // ── catalog + registry plumbing ────────────────────────────────────

    [Theory]
    [InlineData("lights_flash", "Lights: Flash")]
    [InlineData("lights_power", "Lights: Power")]
    public void Catalog_ContainsLightsBlocks_InLightsSection(string type, string title)
    {
        var block = BlockCatalog.Find(type);

        Assert.NotNull(block);
        Assert.Equal(title, block!.Title);
        Assert.Equal(BlockGroup.Action, block.Group);
        Assert.False(block.IsConditional);
        Assert.Equal(BlockSections.Lights, block.Section);
        Assert.Contains(BlockCatalog.GetOutputs(type), p => p.Key == BlockCatalog.PortNext);
    }

    [Fact]
    public void Catalog_FlashBlock_ExposesColorTimesIntervalParams()
    {
        var flash = BlockCatalog.Find("lights_flash")!;

        var color = Assert.Single(flash.Params, p => p.Key == "Color");
        Assert.Equal(ParamKind.Color, color.Kind);
        Assert.Equal("#FF00AA", color.DefaultValue);
        var times = Assert.Single(flash.Params, p => p.Key == "Times");
        Assert.Equal(ParamKind.Number, times.Kind);
        Assert.Equal("5", times.DefaultValue);
        var interval = Assert.Single(flash.Params, p => p.Key == "IntervalMs");
        Assert.Equal(ParamKind.Number, interval.Kind);
        Assert.Equal("250", interval.DefaultValue);
    }

    [Fact]
    public void Catalog_PowerBlock_ExposesActionSelect()
    {
        var power = BlockCatalog.Find("lights_power")!;

        var action = Assert.Single(power.Params, p => p.Key == "Action");
        Assert.Equal(ParamKind.Select, action.Kind);
        Assert.Equal(new[] { "On", "Off" }, action.Choices);
        Assert.Equal("On", action.DefaultValue);
    }

    [Fact]
    public void Registry_RegisterAll_MapsBothLightsTypes()
    {
        var registry = new NodeRegistry();
        BuiltInNodes.RegisterAll(registry);

        Assert.IsType<LightsFlashNode>(registry.Get("lights_flash"));
        Assert.IsType<LightsPowerNode>(registry.Get("lights_power"));
        foreach (var type in new[] { "lights_flash", "lights_power" })
        {
            var node = registry.Get(type);
            Assert.NotNull(node);
            Assert.Equal("Lights", node!.Category);
            Assert.False(string.IsNullOrWhiteSpace(node.Title));
        }
    }

    // ── flash node ─────────────────────────────────────────────────────

    [Fact]
    public async Task Flash_WithServiceOk_FlashesSubstitutedConfig()
    {
        var lights = new FakeLightsService();
        var ctx = Context(lights);
        ctx.SetVariable("rewardColor", "#00FFAA");
        ctx.SetVariable("count", "7");

        var result = await new LightsFlashNode().ExecuteAsync(
            Node("lights_flash",
                ("Color", "{rewardColor}"), ("Times", "{count}"), ("IntervalMs", "100")),
            ctx);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("💡 Flashed 2 light(s) 7x.", result.OutputValue);
        Assert.Equal(("#00FFAA", 7, 100), Assert.Single(lights.Flashes));
    }

    [Fact]
    public async Task Flash_NoConfig_UsesBlockDefaults()
    {
        var lights = new FakeLightsService();

        var result = await new LightsFlashNode().ExecuteAsync(Node("lights_flash"), Context(lights));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(("#FF00AA", 5, 250), Assert.Single(lights.Flashes));
    }

    [Fact]
    public async Task Flash_EmptyColor_PassesNullToService()
    {
        var lights = new FakeLightsService();

        var result = await new LightsFlashNode().ExecuteAsync(
            Node("lights_flash", ("Color", "  ")), Context(lights));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal((null, 5, 250), Assert.Single(lights.Flashes));
    }

    [Fact]
    public async Task Flash_OutOfRangeNumbers_Clamp()
    {
        var lights = new FakeLightsService();
        var node = new LightsFlashNode();

        var high = await node.ExecuteAsync(
            Node("lights_flash", ("Times", "99"), ("IntervalMs", "10")), Context(lights));
        Assert.True(high.Succeeded, high.Error);
        Assert.Equal(("#FF00AA", 20, 50), Assert.Single(lights.Flashes));

        lights.Flashes.Clear();
        var low = await node.ExecuteAsync(
            Node("lights_flash", ("Times", "0"), ("IntervalMs", "99999")), Context(lights));
        Assert.True(low.Succeeded, low.Error);
        Assert.Equal(("#FF00AA", 1, 5000), Assert.Single(lights.Flashes));
    }

    [Fact]
    public async Task Flash_UnparsableNumbers_FallBackToDefaults()
    {
        var lights = new FakeLightsService();

        var result = await new LightsFlashNode().ExecuteAsync(
            Node("lights_flash", ("Times", "lots"), ("IntervalMs", "soon")), Context(lights));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(("#FF00AA", 5, 250), Assert.Single(lights.Flashes));
    }

    // ── power node ─────────────────────────────────────────────────────

    [Theory]
    [InlineData("On", true)]
    [InlineData("on", true)]
    [InlineData("OFF", false)]
    [InlineData("off", false)]
    public async Task Power_ActionSelectsOnOrOff(string action, bool expectedOn)
    {
        var lights = new FakeLightsService();

        var result = await new LightsPowerNode().ExecuteAsync(
            Node("lights_power", ("Action", action)), Context(lights));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(expectedOn, Assert.Single(lights.Powers));
    }

    [Fact]
    public async Task Power_NoConfig_DefaultsToOn_AndSupportsVariables()
    {
        var lights = new FakeLightsService();
        var node = new LightsPowerNode();

        var defaulted = await node.ExecuteAsync(Node("lights_power"), Context(lights));
        Assert.True(defaulted.Succeeded, defaulted.Error);
        Assert.True(Assert.Single(lights.Powers));

        lights.Powers.Clear();
        var ctx = Context(lights);
        ctx.SetVariable("state", "off");
        var substituted = await node.ExecuteAsync(
            Node("lights_power", ("Action", "{state}")), ctx);
        Assert.True(substituted.Succeeded, substituted.Error);
        Assert.False(Assert.Single(lights.Powers));
    }

    [Fact]
    public async Task Power_UnknownAction_FailsWithoutTouchingTheService()
    {
        var lights = new FakeLightsService();

        var result = await new LightsPowerNode().ExecuteAsync(
            Node("lights_power", ("Action", "Toggle")), Context(lights));

        Assert.False(result.Succeeded);
        Assert.Contains("Toggle", result.Error);
        Assert.Empty(lights.Powers);
        Assert.Empty(lights.Flashes);
    }

    // ── service failure / missing / throwing / cancellation ────────────

    [Fact]
    public async Task ServiceFailure_FailsNode_WithServiceMessage()
    {
        var lights = new FakeLightsService
        {
            Outcome = new LightsResult(false, "⚠️ Lights are not configured (pick a provider in Settings → Stream FX).")
        };

        var flash = await new LightsFlashNode().ExecuteAsync(Node("lights_flash"), Context(lights));
        var power = await new LightsPowerNode().ExecuteAsync(Node("lights_power"), Context(lights));

        foreach (var result in new[] { flash, power })
        {
            Assert.False(result.Succeeded);
            Assert.Contains("not configured", result.Error);
        }
    }

    [Fact]
    public async Task ThrowingService_FailsNode_NeverThrows()
    {
        var lights = new FakeLightsService { ExceptionToThrow = new InvalidOperationException("bridge exploded") };

        var result = await new LightsFlashNode().ExecuteAsync(Node("lights_flash"), Context(lights));

        Assert.False(result.Succeeded);
        Assert.Contains("bridge exploded", result.Error);
    }

    [Fact]
    public async Task MissingService_FailsBothNodes_WithoutThrowing()
    {
        var ctx = Context(null);

        var flash = await new LightsFlashNode().ExecuteAsync(Node("lights_flash"), ctx);
        var power = await new LightsPowerNode().ExecuteAsync(Node("lights_power"), ctx);

        foreach (var result in new[] { flash, power })
        {
            Assert.False(result.Succeeded);
            Assert.Contains("ILightsService is not registered", result.Error);
        }
    }

    [Fact]
    public async Task RunLevelCancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var lights = new FakeLightsService
        {
            ExceptionToThrow = new OperationCanceledException(cts.Token)
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new LightsFlashNode().ExecuteAsync(Node("lights_flash"), Context(lights, cts.Token)));
    }

    // ── LightsServiceAdapter over a fake ILightsClient ─────────────────

    [Theory]
    [InlineData("💡 Flashed 2 light(s) 3x.", true)]
    [InlineData("💡 Lights on.", true)]
    [InlineData("✅ Done", true)]
    [InlineData("💡 Webhook light flash triggered.", true)]
    [InlineData("⚠️ Lights are not configured (pick a provider in Settings → Stream FX).", false)]
    [InlineData("⚠️ A light effect is already running — skipped.", false)]
    [InlineData("❌ Hue flash failed: boom", false)]
    [InlineData("❌ Invalid color '#ZZZ'. Use #RRGGBB (for example #FF00AA).", false)]
    public async Task Adapter_MapsClientMessagePrefixes(string message, bool expectedSuccess)
    {
        var client = new FakeLightsClient { Message = message };
        var adapter = new LightsServiceAdapter(client);

        var flash = await adapter.FlashAsync("#FF00AA", 3, 100);
        var power = await adapter.SetPowerAsync(true);

        Assert.Equal(expectedSuccess, flash.Success);
        Assert.Equal(message, flash.Message);
        Assert.Equal(expectedSuccess, power.Success);
        Assert.Equal(message, power.Message);
        Assert.Equal(("#FF00AA", 3, 100), Assert.Single(client.Flashes));
        Assert.True(Assert.Single(client.Powers));
    }

    [Fact]
    public async Task Adapter_ThrowingClient_ReturnsFailure_NeverThrows()
    {
        var client = new FakeLightsClient { ExceptionToThrow = new HttpRequestException("no route to bridge") };
        var adapter = new LightsServiceAdapter(client);

        var flash = await adapter.FlashAsync(null, 1, 50);
        var power = await adapter.SetPowerAsync(false);

        Assert.False(flash.Success);
        Assert.Contains("no route to bridge", flash.Message);
        Assert.False(power.Success);
        Assert.Contains("no route to bridge", power.Message);
    }

    [Fact]
    public async Task Adapter_RunLevelCancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var client = new FakeLightsClient { ExceptionToThrow = new OperationCanceledException(cts.Token) };
        var adapter = new LightsServiceAdapter(client);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            adapter.FlashAsync("#FF00AA", 1, 50, cts.Token));
    }

    // ── fakes ──────────────────────────────────────────────────────────

    /// <summary>Recording ILightsService: configurable outcome or exception.</summary>
    private sealed class FakeLightsService : ILightsService
    {
        public List<(string? Color, int Times, int IntervalMs)> Flashes { get; } = new();
        public List<bool> Powers { get; } = new();
        public LightsResult Outcome { get; set; } = new(true, "💡 Flashed 2 light(s) 7x.");
        public Exception? ExceptionToThrow { get; set; }

        public Task<LightsResult> FlashAsync(string? hexColor, int times, int intervalMs, CancellationToken ct = default)
        {
            Flashes.Add((hexColor, times, intervalMs));
            if (ExceptionToThrow is not null) throw ExceptionToThrow;
            return Task.FromResult(Outcome);
        }

        public Task<LightsResult> SetPowerAsync(bool on, CancellationToken ct = default)
        {
            Powers.Add(on);
            if (ExceptionToThrow is not null) throw ExceptionToThrow;
            return Task.FromResult(Outcome);
        }
    }

    /// <summary>Recording ILightsClient: fixed message or exception.</summary>
    private sealed class FakeLightsClient : ILightsClient
    {
        public List<(string? Color, int Times, int IntervalMs)> Flashes { get; } = new();
        public List<bool> Powers { get; } = new();
        public string Message { get; set; } = "💡 Flashed 1 light(s) 1x.";
        public Exception? ExceptionToThrow { get; set; }

        public Task<string> FlashAsync(string? hexColor, int times, int intervalMs, CancellationToken ct = default, bool settingsManualTest = false)
        {
            Flashes.Add((hexColor, times, intervalMs));
            if (ExceptionToThrow is not null) throw ExceptionToThrow;
            return Task.FromResult(Message);
        }

        public Task<string> SetPowerAsync(bool on, CancellationToken ct = default, bool settingsManualTest = false)
        {
            Powers.Add(on);
            if (ExceptionToThrow is not null) throw ExceptionToThrow;
            return Task.FromResult(Message);
        }

        public Task<List<LightInfo>> GetLightsAsync(CancellationToken ct = default) =>
            Task.FromResult(new List<LightInfo>());
    }
}
