using System.IO;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.EventBus.Events;
using VyralBot.Data;
using VyralBot.Integrations.StreamStatus;
using VyralBot.UI.Services;
using VyralBot.Workflows.Models;
using VyralBot.Workflows.Nodes;
using VyralBot.Workflows.Persistence;
using VyralBot.Workflows.Runtime;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// WAVE-17: stream live/offline workflow triggers end to end.
///
///   platform stream-status events → <see cref="StreamLiveRegistry"/> →
///   <see cref="StreamLiveChangedEvent"/> on the EventBus →
///   <see cref="WorkflowTriggerService"/> dispatch key
///   "streamlive" (IsLive=true) / "streamoffline" (IsLive=false) →
///   <see cref="WorkflowRuntime"/> send_message.
///
/// Covers all three seams:
///  • ALIAS MAPPING — <c>WorkflowTriggerService.NormalizeEventType</c> folds
///    authored spellings onto the direction keys (reflection on the private
///    static normalizer, the same stable seam as the Wave-7
///    membership/superchat tests).
///  • REGISTRY PUBLISHING — the registry broadcasts the transition event on
///    the bus exactly once per actual transition.
///  • DISPATCH — a faked StreamLiveChangedEvent published on a real EventBus
///    fires the workflow authored with the canonical key OR an alias, seeds
///    username from the platform's CHANNEL name (platform fallback) and the
///    isLive/eventType/platform variables, and never fires the opposite
///    direction's workflow.
/// </summary>
public class Wave17StreamLiveTriggerTests
{
    // ==================================================================
    // Alias mapping (NormalizeEventType via reflection — see class doc)
    // ==================================================================

    private static readonly MethodInfo? NormalizeMethod = typeof(WorkflowTriggerService).GetMethod(
        "NormalizeEventType", BindingFlags.NonPublic | BindingFlags.Static);

    private static string Normalize(string? eventType)
    {
        Assert.NotNull(NormalizeMethod);
        return (string)NormalizeMethod!.Invoke(null, new object?[] { eventType })!;
    }

    [Theory]
    [InlineData("streamlive", "streamlive")]        // canonical live key
    [InlineData("Stream Live", "streamlive")]       // human spelling
    [InlineData("stream-live", "streamlive")]       // kebab-case
    [InlineData("stream_live", "streamlive")]       // snake_case
    [InlineData("STREAMLIVE", "streamlive")]        // shouting
    [InlineData("streamstart", "streamlive")]       // alias
    [InlineData("online", "streamlive")]            // alias
    [InlineData("golive", "streamlive")]            // alias
    [InlineData("Go Live", "streamlive")]           // alias, human spelling
    [InlineData("streamoffline", "streamoffline")]  // canonical offline key
    [InlineData("Stream Offline", "streamoffline")] // human spelling
    [InlineData("stream-offline", "streamoffline")] // kebab-case
    [InlineData("streamend", "streamoffline")]      // alias
    [InlineData("offline", "streamoffline")]        // alias
    public void StreamSpellings_NormalizeOntoDirectionKeys(string authored, string canonical)
    {
        Assert.Equal(canonical, Normalize(authored));
    }

    [Fact]
    public void StreamKeys_StaySeparate_FromExistingEventKeys()
    {
        // "online" must NOT collide with an existing key ("host" etc.), and
        // the two directions must not fold into one another.
        Assert.NotEqual(Normalize("streamlive"), Normalize("streamoffline"));
        Assert.NotEqual(Normalize("host"), Normalize("online"));
        Assert.NotEqual(Normalize("follow"), Normalize("golive"));

        // Neighboring aliases still normalize onto their canonical keys.
        Assert.Equal("host", Normalize("hosted"));
        Assert.Equal("firstmessage", Normalize("firsttimechatter"));
    }

    // ==================================================================
    // Registry publishing (transitions only, once each)
    // ==================================================================

    [Fact]
    public async Task Registry_PublishesStreamLiveChangedEvent_OnTransitionsOnly()
    {
        var bus = new EventBus(NullLogger<EventBus>.Instance);
        try
        {
            var registry = new StreamLiveRegistry(bus);
            var received = new List<StreamLiveChangedEvent>();
            await bus.SubscribeAsync<StreamLiveChangedEvent>(e =>
            {
                lock (received) received.Add(e);
                return Task.CompletedTask;
            });

            registry.SetLive("Twitch", true);   // transition → live
            registry.SetLive("Twitch", true);   // repeat ping — NOT a transition
            registry.SetLive("Twitch", false);  // transition → offline
            registry.SetLive("Kick", false);    // unseen platform starts not-live — no event

            await WaitUntilAsync(
                () => { lock (received) return received.Count == 2; },
                TimeSpan.FromSeconds(10),
                "exactly two transition events (live + offline)");

            // #13: the EventBus now dispatches events concurrently, so
            // handler completion order across events is no longer
            // guaranteed (the two handler tasks race on the thread pool).
            // What must hold is exactly one live and one offline transition
            // for Twitch — asserted order-insensitively.
            Assert.All(received, e => Assert.Equal("Twitch", e.Platform));
            Assert.Single(received, e => e.IsLive);
            Assert.Single(received, e => !e.IsLive);
        }
        finally
        {
            bus.Dispose();
        }
    }

    // ==================================================================
    // Dispatch: fake StreamLiveChangedEvent fires the right key
    // ==================================================================

    [Fact]
    public async Task StreamLiveEvent_FiresStreamLiveWorkflow_WithChannelAsUsername()
    {
        await using var h = new Wave17TriggerHarness();
        h.Data.WorkflowRows.Add(EventWorkflowRow(
            "streamlive", "{username} went LIVE on {platform} ({eventType}/{isLive})"));
        await h.Triggers.StartAsync();

        await h.Bus.PublishAsync(new StreamLiveChangedEvent
        {
            Source = "Twitch",
            Platform = "Twitch",
            IsLive = true
        });

        // Username is the Twitch CHANNEL name (the fake is connected to
        // "vyralhq"); platform/eventType/isLive prove the seeded variables.
        var sent = await h.Twitch.NextSend.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("vyralhq went LIVE on Twitch (streamlive/True)", sent);
    }

    [Fact]
    public async Task OfflineEvent_FiresStreamEndAliasedWorkflow_NotTheLiveOne()
    {
        await using var h = new Wave17TriggerHarness();
        h.Data.WorkflowRows.Add(EventWorkflowRow("streamend", "wrapping up: {eventType}")); // alias → streamoffline
        h.Data.WorkflowRows.Add(EventWorkflowRow("streamlive", "we are live: {eventType}"));
        await h.Triggers.StartAsync();

        await h.Bus.PublishAsync(new StreamLiveChangedEvent
        {
            Source = "Twitch",
            Platform = "Twitch",
            IsLive = false
        });

        var sent = await h.Twitch.NextSend.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("wrapping up: streamoffline", sent);

        // Sentinel instead of a bounded negative window (#228), verified
        // deterministic and signal-gated (#317 item 2): fire the live
        // direction on KICK and await its positive delivery by signal,
        // not by timed poll. The ordering premise is pinned by
        // SentinelWait_SourcePin below: StreamLiveChangedEvent's handler
        // calls DispatchEvent synchronously, and DispatchEvent selects
        // matches and calls ExecuteInBackground for every match in one
        // synchronous loop before returning. The offline send observed
        // above (Twitch.NextSend) proves that loop already ran for the
        // offline event, so an erroneous "streamlive" twin — had one
        // been selected — was already enqueued (Task.Run) before the
        // sentinel is even published here. The sentinel then traverses
        // the same EventBus→handler→DispatchEvent→runtime path, and we
        // signal-wait BOTH its send (Kick.NextSend TCS) and its
        // execution-row persistence (WaitForExecutionCountAsync, gated
        // on the fake's Save lock — the runtime writes the row only
        // after the chain completes). Exact totals below therefore
        // prove the twin stayed silent without a wall-clock sleep; the
        // 10s WaitAsync bounds are diagnostic backstops only (fail-fast
        // on a hang), never the correctness gate. No timed poll remains
        // on this path.
        await h.Bus.PublishAsync(new StreamLiveChangedEvent
        {
            Source = "Kick",
            Platform = "Kick",
            IsLive = true
        });
        var kickSent = await h.Kick.NextSend.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("we are live: streamlive", kickSent);
        await h.Data.WaitForExecutionCountAsync(2).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("we are live: streamlive", Assert.Single(h.Kick.SentMessages));
        Assert.Single(h.Twitch.SentMessages);
        Assert.Equal(2, h.Data.WorkflowExecutions.Count);
    }

    /// <summary>
    /// #317 item 2 pins the sentinel's determinism premises:
    /// (a) this file's sentinel path signal-waits (Kick.NextSend +
    ///     execution-count signal) with NO timed WaitUntilAsync poll
    ///     between the sentinel publish and the exact-total asserts;
    /// (b) production DispatchEvent selects matches and launches every
    ///     match synchronously (selection → foreach → ExecuteInBackground,
    ///     in that order, inside the one synchronous DispatchEvent call
    ///     the StreamLiveChangedEvent handler makes) — the enqueue
    ///     happens-before premise for the sentinel argument.
    /// A regression to a timed poll, or to deferred/async match
    /// selection in DispatchEvent, fails here deterministically.
    /// </summary>
    [Fact]
    public void SentinelWait_IsSignalGatedAndDispatchLaunchesSynchronously()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException("Could not locate the repo root from " + AppContext.BaseDirectory);

        var source = File.ReadAllText(Path.Combine(
            root, "tests", "VyralBot.UI.Tests", "Wave17StreamLiveTriggerTests.cs"));
        var sentinelStart = source.IndexOf("Sentinel instead of a bounded negative window", StringComparison.Ordinal);
        Assert.True(sentinelStart >= 0, "sentinel comment not found");
        var sentinelEnd = source.IndexOf(
            "Assert.Equal(2, h.Data.WorkflowExecutions.Count)", sentinelStart, StringComparison.Ordinal);
        Assert.True(sentinelEnd > sentinelStart, "sentinel exact-total assert not found");
        var sentinelSection = source[sentinelStart..sentinelEnd];
        Assert.Contains("Kick.NextSend.WaitAsync", sentinelSection);
        Assert.Contains("WaitForExecutionCountAsync(2)", sentinelSection);
        Assert.DoesNotContain("WaitUntilAsync", sentinelSection);

        var production = File.ReadAllText(Path.Combine(
            root, "VyralBot", "src", "VyralBot.UI", "Services", "WorkflowTriggerService.cs"));
        var dispatchStart = production.IndexOf("private void DispatchEvent(", StringComparison.Ordinal);
        Assert.True(dispatchStart >= 0, "DispatchEvent not found");
        var dispatchEnd = production.IndexOf(
            "private async Task SyncWorkflowSlashCommandsAsync", dispatchStart, StringComparison.Ordinal);
        Assert.True(dispatchEnd > dispatchStart, "DispatchEvent section end not found");
        var dispatch = production[dispatchStart..dispatchEnd];

        var selectionIdx = dispatch.IndexOf("TryGetValue(eventType", StringComparison.Ordinal);
        var launchLoopIdx = dispatch.IndexOf("foreach (var workflow in matches)", StringComparison.Ordinal);
        var launchIdx = dispatch.IndexOf("ExecuteInBackground(workflow, context);", launchLoopIdx, StringComparison.Ordinal);
        Assert.True(selectionIdx >= 0 && launchLoopIdx > selectionIdx && launchIdx > launchLoopIdx,
            $"DispatchEvent must select then synchronously launch every match (select@{selectionIdx}, loop@{launchLoopIdx}, launch@{launchIdx})");

        var handlerIdx = production.IndexOf("await Subscribe<StreamLiveChangedEvent>", StringComparison.Ordinal);
        Assert.True(handlerIdx >= 0, "StreamLiveChangedEvent subscription not found");
        var handlerSection = production[handlerIdx..(handlerIdx + 600)];
        Assert.Contains("DispatchEvent(e.IsLive ?", handlerSection);
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, "VyralBot/src/VyralBot.Integrations/Discord/DiscordService.cs");
                if (File.Exists(candidate))
                    return dir.FullName;

                dir = dir.Parent;
            }
        }

        return null;
    }

    // ------------------------------------------------------------------
    // helpers
    // ------------------------------------------------------------------

    /// <summary>
    /// Real engine pieces (EventBus, WorkflowRuntime + built-in node catalog,
    /// WorkflowMessageSender, WorkflowTriggerService) over the wave-8 fakes —
    /// the same harness shape as <c>IntegrationWave8CommandPipelineTests</c>,
    /// reused because the wave-17 seams are identical (only the trigger
    /// source differs: an EventBus event instead of the chat hook).
    /// </summary>
    private sealed class Wave17TriggerHarness : IAsyncDisposable
    {
        public IntegrationWave8DataService Data { get; } = new();
        public IntegrationWave8TwitchService Twitch { get; } = new();
        public IntegrationWave8KickService Kick { get; } = new();
        public EventBus Bus { get; } = new(NullLogger<EventBus>.Instance);
        public ServiceProvider Provider { get; }
        public WorkflowTriggerService Triggers { get; }

        public Wave17TriggerHarness()
        {
            var registry = new NodeRegistry();
            BuiltInNodes.RegisterAll(registry);
            var runtime = new WorkflowRuntime(registry);

            var services = new ServiceCollection();
            services.AddSingleton(runtime);
            services.AddSingleton<IDataService>(Data);
            Provider = services.BuildServiceProvider();

            var sender = new WorkflowMessageSender(
                NullLogger<WorkflowMessageSender>.Instance,
                Twitch,
                Kick,
                new IntegrationWave8DiscordBotManager(),
                new IntegrationWave8DiscordService());

            Triggers = new WorkflowTriggerService(
                NullLogger<WorkflowTriggerService>.Instance,
                Data,
                Bus,
                Provider,
                sender,
                Twitch,
                Kick);
        }

        public async ValueTask DisposeAsync()
        {
            await Triggers.StopAsync();
            Provider.Dispose();
            Bus.Dispose();
        }
    }

    private static WorkflowEntity EventWorkflowRow(string eventType, string text)
    {
        var send = new WorkflowNode
        {
            Type = "send_message",
            Config = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["text"] = text
            }
        };
        var workflow = new Workflow
        {
            Name = "Wave17 " + eventType,
            Trigger = new WorkflowTrigger
            {
                Type = WorkflowTriggerTypes.Event,
                EventType = eventType
            },
            Nodes = { send },
            EntryNodeId = send.Id
        };
        return WorkflowJson.ToRow(workflow);
    }

    /// <summary>Polls until the boolean condition holds (bounded async handoff).</summary>
    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan deadline, string what)
    {
        var deadlineAt = DateTime.UtcNow + deadline;
        while (!condition())
        {
            if (DateTime.UtcNow > deadlineAt)
            {
                throw new TimeoutException(
                    $"Wave-17 condition not met within {deadline.TotalSeconds}s: {what}");
            }

            await Task.Delay(20);
        }
    }
}
