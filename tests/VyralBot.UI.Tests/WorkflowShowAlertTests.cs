using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Workflows.Abstractions;
using VyralBot.Workflows.Models;
using VyralBot.Workflows.Nodes;
using Xunit;
using ExecutionContext = VyralBot.Workflows.Runtime.ExecutionContext;

namespace VyralBot.UI.Tests;

/// <summary>
/// Coverage for the <c>show_alert</c> workflow block: the node resolves
/// <see cref="IAlertWorkflowBridge"/> from the execution context and shows the
/// alert overlay with variable-substituted content (Username defaulting to
/// {username}), the <see cref="BlockCatalog"/> entry carries
/// Title/Username/Message/ImageUrl params in the Streaming section, a
/// suppressed alert (bridge false) fails the node so the error branch routes
/// it instead of reporting false success, and a missing bridge / empty title /
/// throwing bridge fail without throwing. Mirrors the Wave-10 play_sound and
/// Wave-14 stream-control suites.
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

    /// <summary>An ExecutionContext whose DI provider contains only the bridge (or nothing).</summary>
    private static ExecutionContext Context(IAlertWorkflowBridge? bridge, CancellationToken cancellationToken = default)
    {
        var services = new ServiceCollection();
        if (bridge is not null)
        {
            services.AddSingleton(bridge);
        }
        return new ExecutionContext(services.BuildServiceProvider(), NullLogger.Instance, cancellationToken);
    }

    // ── catalog + registry plumbing ────────────────────────────────────

    [Fact]
    public void Catalog_ContainsShowAlertBlock_InStreamingSection()
    {
        var block = BlockCatalog.Find("show_alert");

        Assert.NotNull(block);
        Assert.Equal("Show Alert", block!.Title);
        Assert.Equal(BlockGroup.Action, block.Group);
        Assert.Equal(BlockSections.Streaming, block.Section);
        Assert.False(block.IsConditional); // plain action: a single grey Next port
        Assert.Contains(BlockCatalog.GetOutputs("show_alert"), p => p.Key == BlockCatalog.PortNext);
    }

    [Fact]
    public void Catalog_ExposesTitleUsernameMessageImageUrlParams()
    {
        var block = BlockCatalog.Find("show_alert")!;

        var title = Assert.Single(block.Params, p => p.Key == "Title");
        Assert.Equal(ParamKind.Text, title.Kind);

        var username = Assert.Single(block.Params, p => p.Key == "Username");
        Assert.Equal(ParamKind.Text, username.Kind);
        Assert.Equal("{username}", username.DefaultValue);

        var message = Assert.Single(block.Params, p => p.Key == "Message");
        Assert.Equal(ParamKind.Multiline, message.Kind);

        var imageUrl = Assert.Single(block.Params, p => p.Key == "ImageUrl");
        Assert.Equal(ParamKind.Text, imageUrl.Kind);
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

    // ── bridge true → node success with substituted content ────────────

    [Fact]
    public async Task BridgeShowsAlert_NodeSucceeds_WithSubstitutedContent()
    {
        var bridge = new FakeAlertBridge();
        var ctx = Context(bridge);
        ctx.Username = "redeemer99";
        ctx.Channel = "vyralhq";
        ctx.SetVariable("reward", "Hydrate");
        ctx.SetVariable("cost", "500");

        var result = await new ShowAlertNode().ExecuteAsync(
            Node("show_alert",
                ("Title", "Redeemed: {reward}!"),
                ("Username", "{username}"),
                ("Message", "{username} spent {cost} points in {channel}"),
                ("ImageUrl", "https://example.invalid/alert.png")),
            ctx);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("Redeemed: Hydrate!", result.OutputValue);
        var call = Assert.Single(bridge.Calls);
        Assert.Equal("Redeemed: Hydrate!", call.Title);
        Assert.Equal("redeemer99", call.Username);
        Assert.Equal("redeemer99 spent 500 points in vyralhq", call.Message);
        Assert.Equal("https://example.invalid/alert.png", call.ImageUrl);
    }

    [Fact]
    public async Task NoUsernameConfigured_DefaultsToTriggeringUser()
    {
        var bridge = new FakeAlertBridge();
        var ctx = Context(bridge);
        ctx.Username = "redeemer99";

        var result = await new ShowAlertNode().ExecuteAsync(
            Node("show_alert", ("Title", "Reward Redeemed!")), ctx);

        Assert.True(result.Succeeded, result.Error);
        var call = Assert.Single(bridge.Calls);
        Assert.Equal("redeemer99", call.Username);
        Assert.Null(call.Message);   // optional params stay null when unconfigured
        Assert.Null(call.ImageUrl);
    }

    // ── bridge false (suppressed) → node failure ───────────────────────

    [Fact]
    public async Task BridgeSuppressesAlert_NodeFails_ForTheErrorBranch()
    {
        var bridge = new FakeAlertBridge { Shown = false };

        var result = await new ShowAlertNode().ExecuteAsync(
            Node("show_alert", ("Title", "Reward Redeemed!")), Context(bridge));

        Assert.False(result.Succeeded);
        Assert.Contains("not shown", result.Error, StringComparison.Ordinal);
        Assert.Contains("Reward Redeemed!", result.Error, StringComparison.Ordinal);
        Assert.Single(bridge.Calls); // the bridge was asked; it reported suppression
    }

    // ── missing bridge / empty title / throwing bridge → fail ──────────

    [Fact]
    public async Task MissingBridge_FailsWithoutThrowing()
    {
        var result = await new ShowAlertNode().ExecuteAsync(
            Node("show_alert", ("Title", "Reward Redeemed!")), Context(null));

        Assert.False(result.Succeeded);
        Assert.Contains("IAlertWorkflowBridge is not registered", result.Error);
    }

    [Fact]
    public async Task EmptyTitle_FailsWithoutTouchingTheBridge()
    {
        var bridge = new FakeAlertBridge();

        var blank = await new ShowAlertNode().ExecuteAsync(
            Node("show_alert", ("Title", "   ")), Context(bridge));
        var missing = await new ShowAlertNode().ExecuteAsync(
            Node("show_alert"), Context(bridge));

        Assert.False(blank.Succeeded);
        Assert.Equal("No alert title configured", blank.Error);
        Assert.False(missing.Succeeded);
        Assert.Equal("No alert title configured", missing.Error);
        Assert.Empty(bridge.Calls);
    }

    [Fact]
    public async Task ThrowingBridge_FailsTheNode_WithoutThrowing()
    {
        var bridge = new FakeAlertBridge { Failure = new InvalidOperationException("dispatcher gone") };

        var result = await new ShowAlertNode().ExecuteAsync(
            Node("show_alert", ("Title", "Reward Redeemed!")), Context(bridge));

        Assert.False(result.Succeeded);
        Assert.Contains("dispatcher gone", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunCancellation_PropagatesInsteadOfFailingTheNode()
    {
        var bridge = new FakeAlertBridge { Failure = new OperationCanceledException() };
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ShowAlertNode().ExecuteAsync(
                Node("show_alert", ("Title", "Reward Redeemed!")),
                Context(bridge, cts.Token)));
    }

    /// <summary>In-memory IAlertWorkflowBridge: records calls, reports a configured outcome/failure.</summary>
    private sealed class FakeAlertBridge : IAlertWorkflowBridge
    {
        public sealed record Call(string Title, string Username, string? Message, string? ImageUrl);

        public List<Call> Calls { get; } = new();
        public bool Shown { get; set; } = true;
        public Exception? Failure { get; set; }

        public Task<bool> ShowAlertAsync(string title, string username, string? message, string? imageUrl)
        {
            Calls.Add(new Call(title, username, message, imageUrl));
            if (Failure is not null)
            {
                throw Failure;
            }
            return Task.FromResult(Shown);
        }
    }
}
