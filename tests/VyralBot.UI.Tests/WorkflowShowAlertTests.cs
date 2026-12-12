using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Alerts;
using VyralBot.Workflows.Abstractions;
using VyralBot.Workflows.Models;
using VyralBot.Workflows.Nodes;
using Xunit;
using ExecutionContext = VyralBot.Workflows.Runtime.ExecutionContext;

namespace VyralBot.UI.Tests;

/// <summary>
/// Coverage for the <c>show_alert</c> workflow block: the node resolves the
/// Core <see cref="IWorkflowAlertService"/> from the execution context,
/// substitutes {variables} into Title/Username/Message/ImageUrl (Username
/// defaulting to the triggering user), maps Shown=true to success and
/// Shown=false (suppressed by the persisted alert gating in the real UI
/// adapter) to a routable <see cref="NodeResult.Fail"/>, and fails — never
/// throws — when the service is missing, the title is blank, or the service
/// throws. Also pins the BlockCatalog entry and registry mapping, mirroring
/// WorkflowPlaySoundWave10Tests / Wave14StreamControlNodesTests.
/// </summary>
public class WorkflowShowAlertTests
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

    private static ExecutionContext Context(IWorkflowAlertService? alerts, string username = "redeemer", string channel = "vyralhq")
    {
        var services = new ServiceCollection();
        if (alerts is not null)
        {
            services.AddSingleton(alerts);
        }
        return new ExecutionContext(services.BuildServiceProvider(), NullLogger.Instance)
        {
            Username = username,
            Channel = channel
        };
    }

    // ── Shown=true → node success with exact substituted args ──────────

    [Fact]
    public async Task ShowAlert_WithShownOutcome_SucceedsAndPassesSubstitutedArgs()
    {
        var alerts = new FakeWorkflowAlertService { Outcome = new(true, "Alert shown: Reward Redeemed! - redeemer") };

        var result = await new ShowAlertNode().ExecuteAsync(
            Node("show_alert",
                ("Title", "Reward Redeemed!"),
                ("Username", "{username}"),
                ("Message", "{username} redeemed in {channel}"),
                ("ImageUrl", "https://example.com/a.png")),
            Context(alerts));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("Alert shown: Reward Redeemed! - redeemer", result.OutputValue);
        var call = Assert.Single(alerts.Calls);
        Assert.Equal("Reward Redeemed!", call.Title);
        Assert.Equal("redeemer", call.Username);
        Assert.Equal("redeemer redeemed in vyralhq", call.Message);
        Assert.Equal("https://example.com/a.png", call.ImageUrl);
    }

    [Fact]
    public async Task ShowAlert_EmptyUsername_DefaultsToTriggeringUser_AndEmptyOptionalsBecomeNull()
    {
        var alerts = new FakeWorkflowAlertService();

        var result = await new ShowAlertNode().ExecuteAsync(
            Node("show_alert", ("Title", "Hello {channel}")),
            Context(alerts, username: "someviewer"));

        Assert.True(result.Succeeded, result.Error);
        var call = Assert.Single(alerts.Calls);
        Assert.Equal("Hello vyralhq", call.Title);
        Assert.Equal("someviewer", call.Username);
        Assert.Null(call.Message);
        Assert.Null(call.ImageUrl);
    }

    // ── Shown=false → routable failure, never false success ────────────

    [Fact]
    public async Task ShowAlert_SuppressedOutcome_FailsWithOutcomeMessage()
    {
        var alerts = new FakeWorkflowAlertService
        {
            Outcome = new(false, "Alert 'Reward Redeemed!' was suppressed (do-not-disturb, alerts disabled, or its per-event toggle is off)")
        };

        var result = await new ShowAlertNode().ExecuteAsync(
            Node("show_alert", ("Title", "Reward Redeemed!")), Context(alerts));

        Assert.False(result.Succeeded);
        Assert.Contains("suppressed", result.Error, StringComparison.Ordinal);
        Assert.Single(alerts.Calls); // the attempt happened; suppression is reported, not hidden
    }

    // ── missing service / blank title / throwing service → Fail ────────

    [Fact]
    public async Task ShowAlert_MissingService_FailsWithoutThrowing()
    {
        var result = await new ShowAlertNode().ExecuteAsync(
            Node("show_alert", ("Title", "Reward Redeemed!")), Context(null));

        Assert.False(result.Succeeded);
        Assert.Contains("IWorkflowAlertService is not available", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShowAlert_BlankTitle_FailsWithoutTouchingTheService()
    {
        var alerts = new FakeWorkflowAlertService();

        var blank = await new ShowAlertNode().ExecuteAsync(
            Node("show_alert", ("Title", "   ")), Context(alerts));
        var missing = await new ShowAlertNode().ExecuteAsync(
            Node("show_alert"), Context(alerts));

        foreach (var result in new[] { blank, missing })
        {
            Assert.False(result.Succeeded);
            Assert.Equal("No alert title configured", result.Error);
        }
        Assert.Empty(alerts.Calls);
    }

    [Fact]
    public async Task ShowAlert_ServiceThrows_FailsWithoutThrowing()
    {
        var alerts = new FakeWorkflowAlertService { Throws = new InvalidOperationException("overlay exploded") };

        var result = await new ShowAlertNode().ExecuteAsync(
            Node("show_alert", ("Title", "Reward Redeemed!")), Context(alerts));

        Assert.False(result.Succeeded);
        Assert.Contains("overlay exploded", result.Error, StringComparison.Ordinal);
    }

    // ── catalog + registry plumbing ────────────────────────────────────

    [Fact]
    public void Catalog_ContainsShowAlertBlock_WithExpectedParamsAndNextPort()
    {
        var block = BlockCatalog.Find("show_alert");

        Assert.NotNull(block);
        Assert.Equal("Show Alert", block!.Title);
        Assert.Equal(BlockGroup.Action, block.Group);
        Assert.Equal(BlockSections.Streaming, block.Section);
        Assert.False(block.IsConditional); // plain action: a single grey Next port
        Assert.Contains(BlockCatalog.GetOutputs("show_alert"), p => p.Key == BlockCatalog.PortNext);

        var title = Assert.Single(block.Params, p => p.Key == "Title");
        Assert.Equal(ParamKind.Text, title.Kind);
        var username = Assert.Single(block.Params, p => p.Key == "Username");
        Assert.Equal(ParamKind.Text, username.Kind);
        var message = Assert.Single(block.Params, p => p.Key == "Message");
        Assert.Equal(ParamKind.Multiline, message.Kind);
        var imageUrl = Assert.Single(block.Params, p => p.Key == "ImageUrl");
        Assert.Equal(ParamKind.Text, imageUrl.Kind);

        // No styling params in v1: persisted alert settings override
        // animation/position/duration, so exposing them would mislead.
        Assert.DoesNotContain(block.Params, p => p.Key is "Animation" or "Position" or "DurationSeconds" or "Duration");
    }

    [Fact]
    public void Registry_RegisterAll_MapsShowAlert()
    {
        var registry = new NodeRegistry();
        BuiltInNodes.RegisterAll(registry);

        var node = registry.Get("show_alert");
        Assert.IsType<ShowAlertNode>(node);
        Assert.Equal("Streaming", node!.Category);
        Assert.False(string.IsNullOrWhiteSpace(node.Title));
    }

    [Fact]
    public void Catalog_ShowAlertBringsBlockCountTo43()
    {
        // 42 blocks on current main (40 original + lights_flash/lights_power
        // from #10, incl. play_sound + obs_*); show_alert is additive only.
        Assert.Equal(43, BlockCatalog.Blocks.Count);
        Assert.NotNull(BlockCatalog.Find("play_sound"));
        Assert.NotNull(BlockCatalog.Find("obs_scene"));
        Assert.NotNull(BlockCatalog.Find("lights_flash"));
        Assert.NotNull(BlockCatalog.Find("lights_power"));
        Assert.NotNull(BlockCatalog.Find("show_alert"));
    }

    /// <summary>Recording fake Core alert service: preset outcome or throw.</summary>
    private sealed class FakeWorkflowAlertService : IWorkflowAlertService
    {
        public sealed record Call(string Title, string Username, string? Message, string? ImageUrl);

        public List<Call> Calls { get; } = new();
        public WorkflowAlertOutcome Outcome { get; set; } = new(true, "Alert shown");
        public Exception? Throws { get; set; }

        public Task<WorkflowAlertOutcome> ShowAlertAsync(string title, string username, string? message, string? imageUrl)
        {
            Calls.Add(new Call(title, username, message, imageUrl));
            if (Throws is not null)
            {
                throw Throws;
            }
            return Task.FromResult(Outcome);
        }
    }
}
