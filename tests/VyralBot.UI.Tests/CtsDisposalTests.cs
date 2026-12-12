using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Models;
using VyralBot.Core.Services.Chat;
using VyralBot.Core.Services.EventBus;
using VyralBot.Integrations.YouTube;
using VyralBot.Workflows.Models;
using VyralBot.Workflows.Nodes;
using VyralBot.Workflows.Runtime;
using ExecutionContext = VyralBot.Workflows.Runtime.ExecutionContext;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #115: CancellationTokenSource disposal.
/// (a) WorkflowRuntime created a per-run linked CTS deliberately undisposed
///     ("NOT disposed in finally" comment) — every run leaked one linked
///     source (registered on the caller's token) for the process lifetime.
///     The fix must unregister-then-dispose exactly once on every exit
///     (success / fault / cancel) without ObjectDisposedException races
///     with a concurrent <see cref="WorkflowRuntime.CancelWorkflowRuns"/>.
/// (b) YouTubeChatService cancelled <c>_storeShutdownCts</c> on Dispose but
///     never disposed it (mirroring Twitch/Kick) — dispose on the shutdown
///     path.
///
/// Disposal is observed by reflection: a disposed CTS throws
/// ObjectDisposedException from its Token getter; an undisposed one does not.
/// For WorkflowRuntime the live run CTS is captured from the private
/// _activeRuns registry by a probe node while the run is in flight.
/// </summary>
public class CtsDisposalTests
{
    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static bool IsDisposed(CancellationTokenSource cts)
    {
        try
        {
            _ = cts.Token;
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    private static CancellationTokenSource? CaptureRunCts(WorkflowRuntime runtime, string workflowId)
    {
        var field = typeof(WorkflowRuntime).GetField(
                        "_activeRuns", BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? throw new InvalidOperationException("_activeRuns field moved — update the #115 tests");
        var activeRuns = (ConcurrentDictionary<string, ConcurrentDictionary<Guid, CancellationTokenSource>>)
            field.GetValue(runtime)!;
        return activeRuns.TryGetValue(workflowId, out var runs)
            ? runs.Values.FirstOrDefault()
            : null;
    }

    private static ExecutionContext Context(CancellationToken cancellationToken = default)
    {
        var services = new ServiceCollection().BuildServiceProvider();
        return new ExecutionContext(services, NullLogger.Instance, cancellationToken);
    }

    private static Workflow ProbeWorkflow(params string[] nodeIds)
    {
        var workflow = new Workflow { Name = "cts-probe" };
        for (var i = 0; i < nodeIds.Length; i++)
        {
            workflow.Nodes.Add(new WorkflowNode
            {
                Id = nodeIds[i],
                Type = "cts_probe",
                Next = i + 1 < nodeIds.Length ? nodeIds[i + 1] : null
            });
        }

        workflow.EntryNodeId = nodeIds[0];
        return workflow;
    }

    private sealed class ProbeNode : INode
    {
        public string Type => "cts_probe";
        public string Category => "Test";
        public string Title => "CTS Probe";

        public WorkflowRuntime? Runtime { get; set; }
        public CancellationTokenSource? CapturedCts { get; private set; }
        public List<string> ExecutedNodeIds { get; } = new();
        public Func<WorkflowNode, ExecutionContext, Task<NodeResult>>? Handler { get; set; }

        public async Task<NodeResult> ExecuteAsync(WorkflowNode node, ExecutionContext ctx)
        {
            ExecutedNodeIds.Add(node.Id);
            if (Runtime is not null)
                CapturedCts ??= CaptureRunCts(Runtime, ctx.WorkflowId);

            return Handler is not null
                ? await Handler(node, ctx).ConfigureAwait(false)
                : NodeResult.Success();
        }
    }

    private static (WorkflowRuntime Runtime, ProbeNode Probe) RuntimeWithProbe()
    {
        var registry = new NodeRegistry();
        var probe = new ProbeNode();
        registry.Register(probe);
        var runtime = new WorkflowRuntime(registry);
        probe.Runtime = runtime;
        return (runtime, probe);
    }

    private sealed class NoOpBus115 : IEventBus
    {
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
            => Task.CompletedTask;

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
            => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }
        public int SubscriptionCount => 0;
    }

    private sealed class GatedStore115 : IChatMessageStore
    {
        public TaskCompletionSource FirstEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> AddAsync(string platform, string channel, IEvent evt)
        {
            FirstEntered.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            return true;
        }

        public Task<IReadOnlyList<IEvent>> GetRecentAsync(string platform, string channel, int limit = 200)
            => Task.FromResult<IReadOnlyList<IEvent>>(Array.Empty<IEvent>());

        public Task DeleteAsync(string platform, string channel) => Task.CompletedTask;
    }

    private static CancellationTokenSource YouTubeShutdownCts(YouTubeChatService service)
    {
        var field = typeof(YouTubeChatService).GetField(
                        "_storeShutdownCts", BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? throw new InvalidOperationException("_storeShutdownCts field moved — update the #115 tests");
        return (CancellationTokenSource)field.GetValue(service)!;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
    }

    // ------------------------------------------------------------------
    // (a) WorkflowRuntime: dispose exactly once on success / fault / cancel
    // ------------------------------------------------------------------

    [Fact]
    public async Task WorkflowRun_OnSuccess_DisposesLinkedCts()
    {
        var (runtime, probe) = RuntimeWithProbe();
        var workflow = ProbeWorkflow("n1", "n2");

        var result = await runtime.ExecuteAsync(workflow, Context());

        Assert.Equal("Completed", result.Status);
        Assert.NotNull(probe.CapturedCts);
        Assert.True(IsDisposed(probe.CapturedCts!),
            "Per-run linked CTS was NOT disposed after a successful run (#115) — one undisposed linked source leaks per run.");
        Assert.Equal(0, runtime.ActiveRunCount);
        // No disposed CTS left reachable: a late cancel is a harmless no-op.
        Assert.Equal(0, runtime.CancelWorkflowRuns(workflow.Id));
    }

    [Fact]
    public async Task WorkflowRun_OnNodeFailure_DisposesLinkedCts()
    {
        var (runtime, probe) = RuntimeWithProbe();
        probe.Handler = (_, _) => Task.FromResult(NodeResult.Fail("boom"));
        var workflow = ProbeWorkflow("n1", "n2");

        var result = await runtime.ExecuteAsync(workflow, Context());

        Assert.Equal("Failed", result.Status);
        Assert.NotNull(probe.CapturedCts);
        Assert.True(IsDisposed(probe.CapturedCts!),
            "Per-run linked CTS was NOT disposed after a faulting run (#115).");
        Assert.Equal(0, runtime.ActiveRunCount);
    }

    [Fact]
    public async Task WorkflowRun_OnNodeException_DisposesLinkedCts()
    {
        var (runtime, probe) = RuntimeWithProbe();
        probe.Handler = (_, _) => throw new InvalidOperationException("node exploded");
        var workflow = ProbeWorkflow("n1");

        var result = await runtime.ExecuteAsync(workflow, Context());

        Assert.Equal("Failed", result.Status);
        Assert.NotNull(probe.CapturedCts);
        Assert.True(IsDisposed(probe.CapturedCts!),
            "Per-run linked CTS was NOT disposed after a throwing node (#115) — exception path must dispose too.");
    }

    [Fact]
    public async Task WorkflowRun_OnCancelViaRegistry_DisposesLinkedCts()
    {
        var (runtime, probe) = RuntimeWithProbe();
        var workflow = ProbeWorkflow("n1", "n2");

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        probe.Handler = async (node, _) =>
        {
            if (node.Id == "n1")
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
            }

            return NodeResult.Success();
        };

        var runTask = runtime.ExecuteAsync(workflow, Context());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(runtime.HasActiveRuns(workflow.Id));
        Assert.Equal(1, runtime.CancelWorkflowRuns(workflow.Id));

        release.TrySetResult();
        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("Cancelled", result.Status);
        Assert.DoesNotContain("n2", probe.ExecutedNodeIds);
        Assert.NotNull(probe.CapturedCts);
        Assert.True(IsDisposed(probe.CapturedCts!),
            "Per-run linked CTS was NOT disposed after a cancelled run (#115).");
        Assert.Equal(0, runtime.ActiveRunCount);
    }

    [Fact]
    public async Task WorkflowRun_WhenNodeThrowsOperationCanceled_DisposesLinkedCts()
    {
        var (runtime, probe) = RuntimeWithProbe();
        probe.Handler = (_, _) => throw new OperationCanceledException();
        var workflow = ProbeWorkflow("n1");

        var result = await runtime.ExecuteAsync(workflow, Context());

        Assert.Equal("Cancelled", result.Status);
        Assert.NotNull(probe.CapturedCts);
        Assert.True(IsDisposed(probe.CapturedCts!),
            "Per-run linked CTS was NOT disposed after an OperationCanceledException (#115).");
    }

    // ------------------------------------------------------------------
    // (b) YouTube: shutdown CTS disposed on the Dispose path
    // ------------------------------------------------------------------

    [Fact]
    public void YouTubeDispose_DisposesStoreShutdownCts()
    {
        var service = new YouTubeChatService(
            NullLogger<YouTubeChatService>.Instance,
            new Wave2TestDataService(),
            new NoOpBus115());

        var cts = YouTubeShutdownCts(service);
        Assert.False(IsDisposed(cts));

        service.Dispose();

        Assert.True(IsDisposed(cts),
            "_storeShutdownCts was cancelled but NOT disposed on Dispose (#115).");

        // Double-dispose stays harmless (guarded by _disposed).
        service.Dispose();
    }

    [Fact]
    public async Task YouTubeDispose_WithStoreAttached_DisposesShutdownCtsAfterConsumerEnds()
    {
        var store = new GatedStore115();
        var service = new YouTubeChatService(
            NullLogger<YouTubeChatService>.Instance,
            new Wave2TestDataService(),
            new NoOpBus115(),
            chatMessageStore: store);

        var cts = YouTubeShutdownCts(service);

        try
        {
            // Dispose with a store attached (consumer loop running): the
            // point is disposal must land without hanging shutdown — the
            // fix must not start awaiting the consumer.
            var disposeTask = Task.Run(service.Dispose);
            var winner = await Task.WhenAny(disposeTask, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.True(winner == disposeTask, "YouTube Dispose hung (#115 fix must not add a shutdown wait).");
            await disposeTask;

            await WaitUntilAsync(() => IsDisposed(cts), timeoutMs: 10000);
            Assert.True(IsDisposed(cts),
                "_storeShutdownCts was NOT disposed after Dispose with a chat store attached (#115).");
        }
        finally
        {
            store.Release.TrySetResult();
            service.Dispose();
        }
    }
}
