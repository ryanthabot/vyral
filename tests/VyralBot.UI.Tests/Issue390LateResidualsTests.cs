using System.IO;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.EventBus;
using VyralBot.Data;
using VyralBot.Data.Entities;
using VyralBot.UI.Services;
using VyralBot.UI.ViewModels;
using VyralBot.Workflows.Models;
using VyralBot.Workflows.Persistence;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #390 (PR #385 review follow-ups), reproduction probes written
/// against the #385 code before any fix:
/// 1. FlowEditor: <c>SaveAsync</c>'s dirty-clear gates on the #372
///    sub-persist outcomes (component capture/sync, per-platform replies)
///    but NOT on <c>EnsureCommandRowAsync</c> / adopt-path failures —
///    <c>EnsureCommandRowAsync</c> swallows its failure (returns void)
///    and <c>AdoptCommandOwnershipAsync</c> runs AFTER the dirty clear
///    and swallows too, so a failed command-row linkage/adoption still
///    clears dirty, deletes the draft, and loses the edit on restart.
/// 2. WebServerService: <c>ReapPendingHostDisposalAsync</c> logs the
///    clean Information line "Reaped pending web server host disposal(s)"
///    even when the retried disposal FAULTED (the generic catch falls
///    through to the clean log) — logs must distinguish reaped-clean
///    from reap-faulted so they never claim a clean stop while the
///    disposal faulted.
/// </summary>
public class Issue390FlowEditorDirtyTests
{
    private sealed class NoOpBus : IEventBus
    {
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent => Task.CompletedTask;

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }

        public int SubscriptionCount => 0;
    }

    /// <summary>
    /// Delegates to the real inner service, except:
    /// - <see cref="IDataService.GetCommandByNameAsync"/> throws while
    ///   <see cref="FailGetCommandByName"/> is armed (faults
    ///   EnsureCommandRowAsync's row lookup);
    /// - <see cref="IDataService.SaveCommandAsync"/> throws while
    ///   <see cref="FailRetireSave"/> is armed AND the row being saved is
    ///   being retired (IsEnabled == false — adopt's legacy-disable
    ///   write; a per-platform persist write keeps IsEnabled true and
    ///   is never faulted, so the adopt failure is isolated).
    /// </summary>
    private class FaultingDataHandler : DispatchProxy
    {
        public IDataService Inner { get; set; } = null!;
        public bool FailGetCommandByName { get; set; }
        public bool FailRetireSave { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod == null)
            {
                return null;
            }

            if (targetMethod.Name == nameof(IDataService.GetCommandByNameAsync) && FailGetCommandByName)
            {
                throw new InvalidOperationException("simulated GetCommandByNameAsync failure (issue #390 probe)");
            }

            if (targetMethod.Name == nameof(IDataService.SaveCommandAsync)
                && FailRetireSave
                && args?[0] is Command { IsEnabled: false })
            {
                throw new InvalidOperationException("simulated SaveCommandAsync failure on adopt retire (issue #390 probe)");
            }

            try
            {
                return targetMethod.Invoke(Inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                throw ex.InnerException;
            }
        }
    }

    private static string DraftPathFor(string workflowId) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Vyral", "FlowDrafts", $"{workflowId}.json");

    private static FlowEditorViewModel CreateViewModel(IDataService svc)
    {
        var twitch = new IntegrationWave8TwitchService();
        var kick = new IntegrationWave8KickService();
        var botManager = new IntegrationWave8DiscordBotManager();
        var sender = new WorkflowMessageSender(
            NullLogger<WorkflowMessageSender>.Instance,
            twitch,
            kick,
            botManager,
            new IntegrationWave8DiscordService());

        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();

        var triggers = new WorkflowTriggerService(
            NullLogger<WorkflowTriggerService>.Instance,
            svc,
            new NoOpBus(),
            provider,
            sender,
            twitch,
            kick);

        var bridge = new WorkflowDiscordBridge(botManager, NullLogger<WorkflowDiscordBridge>.Instance);
        var marketplace = new MarketplaceService(svc, NullLogger<MarketplaceService>.Instance);

        return new FlowEditorViewModel(
            svc,
            triggers,
            bridge,
            marketplace,
            NullLogger<FlowEditorViewModel>.Instance);
    }

    private static WorkflowNode MakeSendMessageNode() => new()
    {
        Id = "n1",
        Type = "send_message",
        Config = new Dictionary<string, string> { ["text"] = "hi" }
    };

    private static async Task CleanupAsync(FlowEditorViewModel? vm, string draftPath)
    {
        if (vm != null)
        {
            try { await vm.ShutdownAsync(); } catch { /* cleanup only */ }
        }
        if (File.Exists(draftPath))
        {
            File.Delete(draftPath);
        }
    }

    /// <summary>
    /// A fresh command-triggered flow (no SourceCommandId yet) whose
    /// EnsureCommandRowAsync lookup faults: the main graph still saves,
    /// but the command-row linkage never happened — the flow would not
    /// show under CUSTOM after a restart and EDIT would lose its route
    /// back. The save must stay dirty (draft kept) with an honest
    /// status note instead of clearing dirty over the missing linkage.
    /// </summary>
    [Fact]
    public async Task SaveAsync_EnsureCommandRowFails_StaysDirtyStatusWarnsAndKeepsDraft()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vyral-issue390-{Guid.NewGuid():N}.db");
        var inner = new DapperDataService($"Data Source={path}", NullLogger<DapperDataService>.Instance);
        await inner.EnsureDatabaseCreatedAsync();

        var proxy = DispatchProxy.Create<IDataService, FaultingDataHandler>();
        var handler = (FaultingDataHandler)(object)proxy;
        handler.Inner = inner;

        var workflowId = Guid.NewGuid().ToString("N");
        var draftPath = DraftPathFor(workflowId);
        Directory.CreateDirectory(Path.GetDirectoryName(draftPath)!);
        if (File.Exists(draftPath))
        {
            File.Delete(draftPath);
        }

        FlowEditorViewModel? vm = null;
        try
        {
            vm = CreateViewModel(proxy);
            var workflow = new Workflow
            {
                Id = workflowId,
                Name = "Links flow 390",
                Enabled = true,
                Trigger = new WorkflowTrigger
                {
                    Type = WorkflowTriggerTypes.Command,
                    CommandName = "links390",
                    CommandPrefix = "!"
                },
                // No SourceCommandId: EnsureCommandRowAsync must create
                // and link the row on this save (the faulted step).
                Nodes = { MakeSendMessageNode() }
            };
            await vm.InitializeAsync(workflow, null);

            // A pre-save draft exists (written after Initialize, mirroring
            // the #349/#372 harness, so restore-on-open cannot consume it).
            await File.WriteAllTextAsync(draftPath, "{}");

            // Arm only now: Initialize and the availability check must
            // stay healthy; the fault lands on EnsureCommandRowAsync's
            // GetCommandByNameAsync inside SaveAsync.
            handler.FailGetCommandByName = true;

            await vm.SaveAsync();

            // The main graph was still saved (the save itself does not
            // fail) and went live...
            Assert.Contains(workflowId, (await inner.GetWorkflowsAsync()).Select(w => w.Id));
            Assert.Contains("saved and live", vm.StatusText);

            // ...but the command-row linkage never happened, so the
            // status must say so honestly instead of plain success...
            Assert.Contains("command row could not be created/linked", vm.StatusText);

            // ...and dirty + draft must survive: clearing them presents
            // the unlinked flow as saved and loses the recovery draft.
            Assert.True(vm.IsDirty,
                "EnsureCommandRowAsync failed but SaveAsync cleared dirty: the unlinked flow looks saved");
            Assert.True(File.Exists(draftPath),
                "Draft was deleted although the command-row linkage did not persist");
        }
        finally
        {
            await CleanupAsync(vm, draftPath);
        }
    }

    /// <summary>
    /// A command flow already linked to an enabled legacy Command row
    /// whose adopt step faults (the retire write throws): the legacy
    /// row may still respond alongside the flow. Adopt runs after the
    /// dirty clear on the #385 code, so its failure cannot gate dirty —
    /// the save must stay dirty (draft kept) with the not-retired note.
    /// </summary>
    [Fact]
    public async Task SaveAsync_AdoptRetireFails_StaysDirtyStatusWarnsAndKeepsDraft()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vyral-issue390-{Guid.NewGuid():N}.db");
        var inner = new DapperDataService($"Data Source={path}", NullLogger<DapperDataService>.Instance);
        await inner.EnsureDatabaseCreatedAsync();

        var commandId = "cmd-issue390-adopt";
        var json = Command.BuildPlatformResponsesJson(new Dictionary<string, string?>
        {
            ["Twitch"] = "twitch links",
            ["Kick"] = "kick links"
        })!;
        await inner.SaveCommandAsync(new Command
        {
            Id = commandId,
            Name = "!links390",
            Response = "default links",
            Permission = "Everyone",
            IsEnabled = true,
            PlatformResponsesJson = json
        });

        var proxy = DispatchProxy.Create<IDataService, FaultingDataHandler>();
        var handler = (FaultingDataHandler)(object)proxy;
        handler.Inner = inner;

        var workflowId = Guid.NewGuid().ToString("N");
        var draftPath = DraftPathFor(workflowId);
        Directory.CreateDirectory(Path.GetDirectoryName(draftPath)!);
        if (File.Exists(draftPath))
        {
            File.Delete(draftPath);
        }

        FlowEditorViewModel? vm = null;
        try
        {
            vm = CreateViewModel(proxy);
            var workflow = new Workflow
            {
                Id = workflowId,
                Name = "Links flow 390 adopt",
                Enabled = true,
                Trigger = new WorkflowTrigger
                {
                    Type = WorkflowTriggerTypes.Command,
                    CommandName = "links390",
                    CommandPrefix = "!"
                },
                SourceCommandId = commandId,
                Nodes = { MakeSendMessageNode() }
            };
            await vm.InitializeAsync(workflow, null);

            await File.WriteAllTextAsync(draftPath, "{}");

            // Fault only adopt's retire write (IsEnabled=false save);
            // every other sub-persist is healthy and unchanged, so the
            // adopt outcome is the ONLY thing that may gate dirty.
            handler.FailRetireSave = true;

            await vm.SaveAsync();

            Assert.Contains("saved and live", vm.StatusText);
            Assert.Contains("legacy command row could not be retired", vm.StatusText);
            Assert.True(vm.IsDirty,
                "Adopt retire failed but SaveAsync cleared dirty: the still-responding legacy row looks retired");
            Assert.True(File.Exists(draftPath),
                "Draft was deleted although the legacy command row was not retired");
        }
        finally
        {
            await CleanupAsync(vm, draftPath);
        }
    }
}

/// <summary>
/// WebServer reap-log probes (#390 item 2): a faulted retried disposal
/// must never be logged with the clean "Reaped pending..." line. The
/// behavioural test stages the #372 harness with a faulting abandoned
/// disposal; the source pin deterministically pins the distinguished
/// wording in <c>ReapPendingHostDisposalAsync</c>. Broadcaster
/// collection: owns the static audio slot.
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue390WebServerReapLogTests
{
    private sealed class ListLogger : ILogger<WebServerService>
    {
        public List<string> Messages { get; } = new();
        private readonly object _gate = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
            {
                Messages.Add(formatter(state, exception));
            }
        }

        public bool ContainsExact(string message)
        {
            lock (_gate)
            {
                return Messages.Contains(message);
            }
        }

        public bool ContainsFragment(string fragment)
        {
            lock (_gate)
            {
                return Messages.Any(m => m.Contains(fragment, StringComparison.Ordinal));
            }
        }
    }

    private sealed class ControllableDisposable : IAsyncDisposable
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim DisposeStarted { get; } = new(false);

        public ValueTask DisposeAsync()
        {
            DisposeStarted.Set();
            return new ValueTask(_release.Task);
        }

        public void Release() => _release.TrySetResult();

        public void Fault() =>
            _release.TrySetException(new InvalidOperationException(
                "simulated abandoned disposal fault (issue #390 probe)"));
    }

    private static FieldInfo RequiredField(string name) =>
        typeof(WebServerService).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException($"WebServerService.{name} moved — update the #390 tests");

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"Timed out waiting for {what}.");
            }
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task FaultedPendingDisposal_ReapedOnNextLifecycleCall_LogsFaultedNotCleanReaped()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var logger = new ListLogger();
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();
        var server = new WebServerService(logger, provider);

        WebApplication? stagedApp = null;
        ControllableDisposable? hanging = null;
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddSingleton<ControllableDisposable>();
            stagedApp = builder.Build();
            hanging = stagedApp.Services.GetRequiredService<ControllableDisposable>();

            RequiredField("_generation").SetValue(server, 1);
            RequiredField("_cts").SetValue(server, new CancellationTokenSource());
            RequiredField("_runTask").SetValue(server, Task.CompletedTask);
            RequiredField("_app").SetValue(server, stagedApp);

            // First stop: disposal hangs past its 5s bound and is
            // tracked pending (the #372 behaviour under test here is
            // only the NEXT call's reap log).
            var stopTask = Task.Run(() => server.StopAsync());
            await WaitUntilAsync(() => hanging.DisposeStarted.IsSet, "the staged stop to reach host disposal");
            await stopTask.WaitAsync(TimeSpan.FromSeconds(15));

            var pendingField = RequiredField("_pendingDisposals");
            var pendingDisposals = (System.Collections.IDictionary)pendingField.GetValue(server)!;
            Assert.True(pendingDisposals.Count > 0,
                "Timed-out host disposal was not tracked as pending (_pendingDisposals)");

            // Next lifecycle call starts reaping (awaits the same
            // abandoned task). Signal-gated staging (no fixed delay,
            // issue #228 guard): the reap runs under the lifecycle gate
            // and captures the pending task synchronously after
            // acquiring it, so polling the gate's count to 0 proves the
            // reap is awaiting the pending disposal — fault it now,
            // while the reap's await is the thing that observes it.
            var reapTask = Task.Run(() => server.StopAsync());
            var gate = (SemaphoreSlim)RequiredField("_lifecycleGate").GetValue(server)!;
            await WaitUntilAsync(() => gate.CurrentCount == 0,
                "the reap lifecycle call to enter the gate (reap awaiting the pending disposal)");

            // The abandoned disposal faults while the reap awaits it.
            hanging.Fault();
            await reapTask.WaitAsync(TimeSpan.FromSeconds(15));

            // The fault was observed by the reap and the settled entry
            // was pruned...
            Assert.Equal(0, pendingDisposals.Count);

            // ...but the reap must NOT claim a clean reap: the clean
            // Information line is reserved for disposals that actually
            // completed. A faulted reap logs fault-distinguishing
            // wording instead.
            Assert.False(logger.ContainsExact("Reaped pending web server host disposal(s)"),
                "Faulted pending disposal was logged as cleanly 'Reaped pending web server host disposal(s)'");
            Assert.True(logger.ContainsFragment("faulted on reap"),
                "Faulted reap logged no fault-distinguishing wording (expected a 'faulted on reap' line)");
        }
        finally
        {
            hanging?.Release();
            try { await Task.Run(() => server.Dispose()).WaitAsync(TimeSpan.FromSeconds(15)); } catch { }
            eventBus.Dispose();
            provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    /// <summary>
    /// Deterministic source pin (the behavioural race above cannot be
    /// made signal-exact): within <c>ReapPendingHostDisposalAsync</c>
    /// the fault path must log fault-distinguishing wording and return
    /// BEFORE the clean "Reaped pending..." line, which stays reachable
    /// only from the success path.
    /// </summary>
    [Fact]
    public void ReapPendingHostDisposal_FaultPathLogsFaultedAndReturnsBeforeCleanReapedLine_SourcePin()
    {
        var source = ReadWebServerServiceSource();
        var start = source.IndexOf("Task<bool> ReapPendingHostDisposalAsync", StringComparison.Ordinal);
        Assert.True(start >= 0, "ReapPendingHostDisposalAsync not found — update the #390 tests");
        var end = source.IndexOf("\n    private", start + 1, StringComparison.Ordinal);
        var body = end > start ? source[start..end] : source[start..];

        var faultedLog = body.IndexOf("faulted on reap", StringComparison.Ordinal);
        Assert.True(faultedLog >= 0,
            "ReapPendingHostDisposalAsync has no fault-distinguishing log wording ('faulted on reap')");

        var cleanLog = body.IndexOf("Reaped pending web server host disposal(s)", StringComparison.Ordinal);
        Assert.True(cleanLog > faultedLog,
            "The clean 'Reaped pending...' log must follow the faulted-reap log (fault path returns first)");

        var between = body[faultedLog..cleanLog];
        Assert.Contains("return !stillTracked", between);
    }

    private static string ReadWebServerServiceSource()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        return File.ReadAllText(Path.Combine(
            root, "VyralBot/src/VyralBot.Api/Services/WebServerService.cs"));
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(
                    dir.FullName, "VyralBot/src/VyralBot.Api/Services/WebServerService.cs");
                if (File.Exists(candidate))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }
        return null;
    }
}
