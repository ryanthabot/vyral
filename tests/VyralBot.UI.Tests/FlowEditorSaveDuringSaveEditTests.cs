using System.Collections;
using System.IO;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.EventBus;
using VyralBot.Data;
using VyralBot.Data.Entities;
using VyralBot.UI.Controls.FlowCanvas;
using VyralBot.UI.Services;
using VyralBot.UI.ViewModels;
using VyralBot.Workflows.Models;
using VyralBot.Workflows.Persistence;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #349:
/// (1) Lost edits — <c>SaveAsync</c> snapshots only the graph in
/// <c>AssembleWorkflow</c>; everything after reads live fields and success then
/// unconditionally clears IsDirty, deletes drafts and re-baselines undo. An
/// edit made while the save is in flight therefore completes with
/// IsDirty == false and no draft: silently lost. The fix must capture the
/// editable inputs at save start and only clear dirty/drafts when nothing
/// changed during the save.
/// (2) Overwritten status — <c>SyncComponentChildrenAsync</c> reports only by
/// appending to StatusText, but SaveAsync then ASSIGNS StatusText (its
/// platform-response switch), destroying the component-sync note; a
/// child-sync failure still shows plain "saved and live" success. The final
/// status must compose both notes.
/// </summary>
public class FlowEditorSaveDuringSaveEditTests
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
    /// Delegates every call to the real inner service, except:
    /// - the FIRST <see cref="IDataService.SaveWorkflowAsync"/> blocks until
    ///   <see cref="ReleaseSaveGate"/> is set (signals <see cref="SaveGateEntered"/>),
    ///   so the test can edit the editor while the save is in flight;
    /// - <see cref="IDataService.GetWorkflowsAsync"/> throws while
    ///   <see cref="GetWorkflowsFailuresRemaining"/> is armed (used to fault the
    ///   component-sync step).
    /// </summary>
    private class GatedDataHandler : DispatchProxy
    {
        public IDataService Inner { get; set; } = null!;
        public int GetWorkflowsFailuresRemaining { get; set; }

        public TaskCompletionSource SaveGateEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseSaveGate { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private bool _saveGateUsed;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod == null)
            {
                return null;
            }

            if (targetMethod.Name == nameof(IDataService.GetWorkflowsAsync) && GetWorkflowsFailuresRemaining > 0)
            {
                GetWorkflowsFailuresRemaining--;
                throw new InvalidOperationException("simulated GetWorkflowsAsync failure (issue #349)");
            }

            object? result;
            try
            {
                result = targetMethod.Invoke(Inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                throw ex.InnerException;
            }

            if (targetMethod.Name == nameof(IDataService.SaveWorkflowAsync) && !_saveGateUsed)
            {
                _saveGateUsed = true;
                SaveGateEntered.TrySetResult();
                return GateAsync(result as Task);
            }

            return result;
        }

        private async Task GateAsync(Task? innerSave)
        {
            await ReleaseSaveGate.Task;
            if (innerSave != null)
            {
                await innerSave;
            }
        }
    }

    private static IDataService CreateInnerService()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vyral-issue349-{Guid.NewGuid():N}.db");
        return new DapperDataService($"Data Source={path}", NullLogger<DapperDataService>.Instance);
    }

    private static IDataService CreateGatedService(IDataService inner, out GatedDataHandler handler)
    {
        var proxy = DispatchProxy.Create<IDataService, GatedDataHandler>();
        handler = (GatedDataHandler)(object)proxy;
        handler.Inner = inner;
        return proxy;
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

    private static async Task<string> SeedRowAsync(IDataService svc, string commandId)
    {
        var json = Command.BuildPlatformResponsesJson(new Dictionary<string, string?>
        {
            ["Twitch"] = "twitch links",
            ["Kick"] = "kick links"
        })!;
        await svc.SaveCommandAsync(new Command
        {
            Id = commandId,
            Name = "!links349",
            Response = "default links",
            Permission = "Everyone",
            PlatformResponsesJson = json
        });
        return json;
    }

    private static Workflow MakeWorkflow(string workflowId, string commandId) => new()
    {
        Id = workflowId,
        Name = "Links flow",
        Enabled = true,
        Trigger = new WorkflowTrigger
        {
            Type = WorkflowTriggerTypes.Command,
            CommandName = "links349",
            CommandPrefix = "!"
        },
        SourceCommandId = commandId,
        Nodes =
        {
            new WorkflowNode
            {
                Type = "send_message",
                Config = new Dictionary<string, string> { ["text"] = "hi" }
            }
        }
    };

    private static async Task CleanupAsync(FlowEditorViewModel? vm, string draftPath, GatedDataHandler? gated = null)
    {
        // Never leave a gated save hanging on a failed assertion path.
        gated?.ReleaseSaveGate.TrySetResult();
        if (vm != null)
        {
            try { await vm.ShutdownAsync(); } catch { /* cleanup only */ }
        }
        if (File.Exists(draftPath))
        {
            File.Delete(draftPath);
        }
    }

    [Fact]
    public async Task SaveAsync_EditDuringInFlightSave_EditStaysDirtyAndPersistedStateMatchesCapturedSnapshot()
    {
        var inner = CreateInnerService();
        await inner.EnsureDatabaseCreatedAsync();
        var commandId = "cmd-issue349-edit";
        await SeedRowAsync(inner, commandId);
        var svc = CreateGatedService(inner, out var gated);

        var workflowId = Guid.NewGuid().ToString("N");
        var draftPath = DraftPathFor(workflowId);
        Directory.CreateDirectory(Path.GetDirectoryName(draftPath)!);
        if (File.Exists(draftPath))
        {
            File.Delete(draftPath);
        }

        FlowEditorViewModel? vm = null;
        Task? saveTask = null;
        try
        {
            vm = CreateViewModel(svc);
            await vm.InitializeAsync(MakeWorkflow(workflowId, commandId), null);
            Assert.Equal("twitch links", vm.PlatformResponseTwitch);

            // A draft carrying the pre-save state exists before the save.
            File.WriteAllText(draftPath, "{}");

            // Start the save on a pool thread (its continuations must not need
            // this test thread's sync context while the test holds the gate);
            // it blocks inside the first SaveWorkflowAsync.
            saveTask = Task.Run(() => vm.SaveAsync());
            await gated.SaveGateEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));

            // The editor stays editable while the save is in flight: rename
            // the flow and edit a per-platform reply NOW.
            vm.FlowName = "Edited during save";
            vm.PlatformResponseTwitch = "edited during save reply";

            // #361: ShutdownAsync DURING the in-flight save (gate still held)
            // must flush the LIVE state — mid-save edits included — to the
            // draft on disk, so the next restore resurrects them instead of
            // the save-start snapshot the gated save is about to persist.
            // Assert the actual draft CONTENT, not mere file existence.
            await vm.ShutdownAsync();
            var draftAfterShutdown = JsonSerializer.Deserialize<FlowEditorSnapshotDto>(
                await File.ReadAllTextAsync(draftPath), JsonOpts.Indented);
            Assert.NotNull(draftAfterShutdown);
            Assert.Equal("Edited during save", draftAfterShutdown!.Name);
            Assert.NotNull(draftAfterShutdown.PlatformResponses);
            Assert.Equal("edited during save reply",
                draftAfterShutdown.PlatformResponses!.GetValueOrDefault("Twitch"));

            gated.ReleaseSaveGate.TrySetResult();
            await saveTask.WaitAsync(TimeSpan.FromSeconds(30));
            saveTask = null;

            // The graph that was actually saved is the save-start snapshot...
            var rows = await inner.GetWorkflowsAsync();
            var savedRow = rows.FirstOrDefault(w => w.Id == workflowId);
            Assert.NotNull(savedRow);
            Assert.Equal("Links flow", WorkflowJson.FromRow(savedRow!).Name);

            // ...and the per-platform persist used the save-start box values,
            // not the live mid-save edit (otherwise the row would carry an
            // edit the saved graph does not).
            var row = await inner.GetCommandAsync(commandId);
            Assert.NotNull(row);
            var map = Command.ParsePlatformResponses(row!.PlatformResponsesJson);
            Assert.Equal("twitch links", map.GetValueOrDefault("Twitch"));

            // The mid-save edits are NOT saved, so the editor must still say
            // dirty and the draft must survive — silently clearing them is
            // the lost-edit bug (#349).
            Assert.True(vm.IsDirty,
                "Edit made during an in-flight save was silently marked clean (IsDirty == false)");
            Assert.True(File.Exists(draftPath),
                "Draft was deleted by the in-flight save even though edits made during it were never saved");

            // #361: the draft on disk must carry the mid-save edits (the
            // captured snapshot above is what was persisted; the draft is
            // what the next restore must resurrect).
            var draftAfterSave = JsonSerializer.Deserialize<FlowEditorSnapshotDto>(
                await File.ReadAllTextAsync(draftPath), JsonOpts.Indented);
            Assert.NotNull(draftAfterSave);
            Assert.Equal("Edited during save", draftAfterSave!.Name);
            Assert.NotNull(draftAfterSave.PlatformResponses);
            Assert.Equal("edited during save reply",
                draftAfterSave.PlatformResponses!.GetValueOrDefault("Twitch"));
        }
        finally
        {
            if (saveTask != null)
            {
                try { await saveTask.WaitAsync(TimeSpan.FromSeconds(10)); } catch { /* cleanup only */ }
            }
            await CleanupAsync(vm, draftPath, gated);
        }
    }

    /// <summary>
    /// A flow whose message node carries one wired button sub-chain: the
    /// button_start fallback scan (ComponentKey "button0") finds the sub-node
    /// and its Next points at the chain body.
    /// </summary>
    private static Workflow MakeWorkflowWithButtonChild(string workflowId, string commandId) => new()
    {
        Id = workflowId,
        Name = "Links flow",
        Enabled = true,
        Trigger = new WorkflowTrigger
        {
            Type = WorkflowTriggerTypes.Command,
            CommandName = "links349",
            CommandPrefix = "!"
        },
        SourceCommandId = commandId,
        Nodes =
        {
            new WorkflowNode
            {
                Id = "msg1",
                Type = "send_message",
                Config = new Dictionary<string, string>
                {
                    ["text"] = "pick one",
                    ["Buttons"] = "[{\"label\":\"Go\",\"style\":\"Primary\"}]"
                },
                Next = "btnsub1"
            },
            new WorkflowNode
            {
                Id = "btnsub1",
                Type = "button_start",
                Config = new Dictionary<string, string> { ["ComponentKey"] = "button0" },
                Next = "child1"
            },
            new WorkflowNode
            {
                Id = "child1",
                Type = "send_message",
                Config = new Dictionary<string, string> { ["text"] = "child hi" }
            }
        }
    };

    [Fact]
    public async Task SaveAsync_ComponentSyncSucceeds_StatusTextKeepsSavedCountNote()
    {
        var inner = CreateInnerService();
        await inner.EnsureDatabaseCreatedAsync();
        var commandId = "cmd-issue349-syncok";
        await SeedRowAsync(inner, commandId);
        var svc = CreateGatedService(inner, out var gated);

        var workflowId = Guid.NewGuid().ToString("N");
        var draftPath = DraftPathFor(workflowId);
        if (File.Exists(draftPath))
        {
            File.Delete(draftPath);
        }

        FlowEditorViewModel? vm = null;
        try
        {
            vm = CreateViewModel(svc);
            await vm.InitializeAsync(MakeWorkflowWithButtonChild(workflowId, commandId), null);

            // No fault injection and no gate hold in this test.
            gated.ReleaseSaveGate.TrySetResult();

            await vm.SaveAsync();

            // Parent saved, one component child synced...
            Assert.Contains("saved and live", vm.StatusText);
            var rows = await inner.GetWorkflowsAsync();
            Assert.Contains(rows, w => WorkflowJson.FromRow(w).ComponentKey != null);

            // ...and the saved-count note survives alongside the plain
            // success text instead of being overwritten by it (#349).
            Assert.Contains("(1 component sub-flow saved)", vm.StatusText);
            Assert.False(vm.IsDirty);
        }
        finally
        {
            await CleanupAsync(vm, draftPath, gated);
        }
    }

    [Fact]
    public async Task SaveAsync_ComponentSyncFails_StatusTextKeepsComponentSyncWarning()
    {
        var inner = CreateInnerService();
        await inner.EnsureDatabaseCreatedAsync();
        var commandId = "cmd-issue349-sync";
        await SeedRowAsync(inner, commandId);
        var svc = CreateGatedService(inner, out var gated);

        var workflowId = Guid.NewGuid().ToString("N");
        var draftPath = DraftPathFor(workflowId);
        if (File.Exists(draftPath))
        {
            File.Delete(draftPath);
        }

        FlowEditorViewModel? vm = null;
        try
        {
            vm = CreateViewModel(svc);
            await vm.InitializeAsync(MakeWorkflow(workflowId, commandId), null);

            // Fault the component-sync step's workflow read. Two failures:
            // the command-name availability check inside SaveAsync reads
            // GetWorkflowsAsync first (its failure is swallowed there), the
            // sync step's own read is the second.
            gated.GetWorkflowsFailuresRemaining = 2;

            // This test faults the sync step; it does not hold the save gate.
            gated.ReleaseSaveGate.TrySetResult();

            await vm.SaveAsync();

            // The parent flow saved and went live...
            Assert.Contains("saved and live", vm.StatusText);
            Assert.Contains(workflowId, (await inner.GetWorkflowsAsync()).Select(w => w.Id));

            // ...but the component-sync failure note must survive into the
            // final status instead of being overwritten by the plain success
            // assignment (#349).
            Assert.Contains("component sub-flows could not be fully synced", vm.StatusText);
        }
        finally
        {
            await CleanupAsync(vm, draftPath, gated);
        }
    }

    /// <summary>
    /// Issue #361 (follow-up 1 from the #359 review): SaveAsync captures the
    /// component sub-chains synchronously before its first await (#349). If
    /// that capture itself throws, the whole save currently dies in the outer
    /// catch ("Save failed: ...") and NOTHING is persisted — even though the
    /// snapshot/platform captures already succeeded. The save must degrade
    /// best-effort instead: persist what was captured, complete with an
    /// honest status warning that the component sub-flows were not captured.
    ///
    /// Poison: a canvas node with a null Id makes CollectComponentChain's
    /// by-id map throw ArgumentNullException ("key" must not be null) — it
    /// stands in for any component-capture failure (corrupt canvas state,
    /// concurrent mutation, malformed sub-chain config). The poisoned node
    /// sits in the button sub-chain, so the good message node's capture is
    /// the one that throws.
    /// </summary>
    [Fact]
    public async Task SaveAsync_ComponentCaptureThrows_SaveCompletesWithWarningAndPersistsCapturedParts()
    {
        var inner = CreateInnerService();
        await inner.EnsureDatabaseCreatedAsync();
        var commandId = "cmd-issue361-capture";
        await SeedRowAsync(inner, commandId);
        var svc = CreateGatedService(inner, out var gated);

        var workflowId = Guid.NewGuid().ToString("N");
        var draftPath = DraftPathFor(workflowId);
        if (File.Exists(draftPath))
        {
            File.Delete(draftPath);
        }

        FlowEditorViewModel? vm = null;
        try
        {
            vm = CreateViewModel(svc);
            await vm.InitializeAsync(MakeWorkflowWithButtonChild(workflowId, commandId), null);

            // Poison the component capture: the sub-chain node loses its Id,
            // so CollectComponentChain's dictionary build throws mid-capture.
            var poisoned = vm.Nodes.First(n => n.Id == "child1");
            poisoned.Id = null!;

            // This test does not hold the save gate; it only needs the
            // completion guard below so a pre-fix opaque failure (outer
            // catch → MessageBox) cannot hang the run forever.
            gated.ReleaseSaveGate.TrySetResult();

            // Pool thread, like the gated test above: pre-fix the capture
            // throw lands in SaveAsync's outer catch, whose MessageBox must
            // not be able to deadlock this test thread's sync context. The
            // WhenAny guard turns that opaque failure into a bounded
            // assertion failure naming the status the user would have seen.
            var saveTask = Task.Run(() => vm.SaveAsync());
            var winner = await Task.WhenAny(saveTask, Task.Delay(TimeSpan.FromSeconds(30)));
            Assert.True(winner == saveTask,
                $"SaveAsync did not complete within 30s (pre-fix it dies opaquely in the outer catch; StatusText='{vm.StatusText}')");
            await saveTask;

            // The save completed as a save — not an opaque "Save failed" —
            // and the status honestly warns the component sub-flows were
            // not captured/synced.
            Assert.Contains("saved and live", vm.StatusText);
            Assert.Contains("component sub-flows could not be captured", vm.StatusText);
            Assert.DoesNotContain("Save failed", vm.StatusText);
            // Issue #372: an incomplete component capture is an unsaved
            // sub-persist — the dirty clear must account for it (the
            // pre-#372 expectation of a clean editor here presented the
            // uncaptured sub-flows as saved). The draft survives for the
            // "SAVE again later" the status note promises.
            Assert.True(vm.IsDirty);

            // The parts captured before the component capture (snapshot
            // workflow + per-platform replies) were persisted.
            var rows = await inner.GetWorkflowsAsync();
            var savedRow = rows.FirstOrDefault(w => w.Id == workflowId);
            Assert.NotNull(savedRow);
            Assert.Equal("Links flow", WorkflowJson.FromRow(savedRow!).Name);

            var row = await inner.GetCommandAsync(commandId);
            Assert.NotNull(row);
            var map = Command.ParsePlatformResponses(row!.PlatformResponsesJson);
            Assert.Equal("twitch links", map.GetValueOrDefault("Twitch"));
            Assert.Equal("kick links", map.GetValueOrDefault("Kick"));
        }
        finally
        {
            await CleanupAsync(vm, draftPath, gated);
        }
    }

    // ======================================================================
    // Issue #371 (#364 review follow-ups): pin the two degradation branches
    // the test above cannot reach — it poisons the ONLY message node, so no
    // sibling capture and no pre-existing child row prove survival.
    // (1) Partial capture: a good message node's child captured earlier in
    //     the same synchronous capture must still sync/persist when a later
    //     node's capture throws; the throwing node is skipped and flagged.
    // (2) Orphan-sweep-skip: on an incomplete capture the sync step must
    //     not sweep — pre-existing child rows whose keys are absent from
    //     the partial capture are capture loss, not editor removals.
    // ======================================================================

    /// <summary>
    /// Fault-injecting <see cref="FlowCanvasNode.Config"/> for the "bad"
    /// sub-chain node: enumerates normally except on the
    /// <see cref="ThrowOnEnumeration"/>-th enumeration, where it throws
    /// exactly once. <c>SaveAsync</c> enumerates every canvas node's Config
    /// twice before component capture (the save-start
    /// <c>SerializeSnapshot</c>, then <c>AssembleWorkflow</c>) and only then
    /// copies chain-node Configs inside <c>CollectComponentChain</c> — so
    /// the third enumeration lands inside the bad node's per-node capture
    /// try (#361), while the snapshot/assemble before it and the
    /// changed-during-save snapshot + undo re-baseline after it stay
    /// healthy. (The null-Id poison used above cannot do this: the by-id
    /// map build throws for EVERY node's capture, good ones included.)
    /// Installed through the backing field after <c>InitializeAsync</c> —
    /// no PropertyChanged, so no debounce snapshot enumerates it early and
    /// the count starts at zero entering <c>SaveAsync</c>.
    /// </summary>
    private sealed class ThrowOnNthEnumerationConfig : Dictionary<string, string>,
        IEnumerable<KeyValuePair<string, string>>
    {
        private const int ThrowOnEnumeration = 3;
        private int _enumerations;

        public ThrowOnNthEnumerationConfig(IDictionary<string, string> inner) : base(inner) { }

        public new IEnumerator<KeyValuePair<string, string>> GetEnumerator()
        {
            _enumerations++;
            if (_enumerations == ThrowOnEnumeration)
            {
                throw new InvalidOperationException(
                    "simulated component-capture failure (issue #371): Config enumeration throws during CaptureComponentChildren");
            }
            return base.GetEnumerator();
        }

        IEnumerator<KeyValuePair<string, string>> IEnumerable<KeyValuePair<string, string>>.GetEnumerator()
            => GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static void InstallThrowingConfig(FlowCanvasNode node)
    {
        var field = typeof(FlowCanvasNode).GetField(
            "_config", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        var original = (Dictionary<string, string>)field!.GetValue(node)!;
        field.SetValue(node, new ThrowOnNthEnumerationConfig(original));
    }

    /// <summary>
    /// Points the VM's tracked component sub-node map at the loaded
    /// sub-nodes — the pairing <c>EnsureComponentSubNodes</c> builds when a
    /// canvas is attached. Without it, <c>CollectComponentChain</c>'s
    /// fallback scan matches the FIRST "button0" sub-node for every parent,
    /// so two message nodes could never capture distinct chains here.
    /// </summary>
    private static void TrackComponentSubNode(FlowEditorViewModel vm, string parentNodeId, string subNodeId)
    {
        var field = typeof(FlowEditorViewModel).GetField(
            "_componentSubNodes", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        var map = (Dictionary<string, string>)field!.GetValue(vm)!;
        map[$"{parentNodeId}:button:0"] = subNodeId;
    }

    /// <summary>
    /// The deterministic child-row id for a component key (MD5 → GUID "N"),
    /// invoked via reflection so seeded rows carry the exact id the orphan
    /// sweep would compute — otherwise a seeded row the sweep should delete
    /// would survive the sweep's id lookup and the pin would be vacuous.
    /// </summary>
    private static string DeterministicWorkflowId(string componentKey)
    {
        var method = typeof(FlowEditorViewModel).GetMethod(
            "DeterministicWorkflowId", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return (string)method!.Invoke(null, new object[] { componentKey })!;
    }

    private static string ButtonKey(string workflowId, string parentNodeId) =>
        $"vyralwf:{workflowId}:{parentNodeId}:btn0";

    /// <summary>
    /// A flow with TWO message nodes, each carrying one wired button
    /// sub-chain: msgGood → btnsubGood → childGood ("good child hi") and
    /// msgBad → btnsubBad → childBad ("bad child hi"). msgGood precedes
    /// msgBad on the canvas, so its capture runs first.
    /// </summary>
    private static Workflow MakeWorkflowWithTwoButtonChildren(string workflowId, string commandId) => new()
    {
        Id = workflowId,
        Name = "Links flow",
        Enabled = true,
        Trigger = new WorkflowTrigger
        {
            Type = WorkflowTriggerTypes.Command,
            CommandName = "links349",
            CommandPrefix = "!"
        },
        SourceCommandId = commandId,
        Nodes =
        {
            new WorkflowNode
            {
                Id = "msgGood",
                Type = "send_message",
                Config = new Dictionary<string, string>
                {
                    ["text"] = "good parent",
                    ["Buttons"] = "[{\"label\":\"Good\",\"style\":\"Primary\"}]"
                },
                Next = "btnsubGood"
            },
            new WorkflowNode
            {
                Id = "btnsubGood",
                Type = "button_start",
                Config = new Dictionary<string, string> { ["ComponentKey"] = "button0" },
                Next = "childGood"
            },
            new WorkflowNode
            {
                Id = "childGood",
                Type = "send_message",
                Config = new Dictionary<string, string> { ["text"] = "good child hi" }
            },
            new WorkflowNode
            {
                Id = "msgBad",
                Type = "send_message",
                Config = new Dictionary<string, string>
                {
                    ["text"] = "bad parent",
                    ["Buttons"] = "[{\"label\":\"Bad\",\"style\":\"Primary\"}]"
                },
                Next = "btnsubBad"
            },
            new WorkflowNode
            {
                Id = "btnsubBad",
                Type = "button_start",
                Config = new Dictionary<string, string> { ["ComponentKey"] = "button0" },
                Next = "childBad"
            },
            new WorkflowNode
            {
                Id = "childBad",
                Type = "send_message",
                Config = new Dictionary<string, string> { ["text"] = "bad child hi" }
            }
        }
    };

    /// <summary>
    /// Seeds a pre-existing component child row for <paramref name="parentNodeId"/>
    /// (key <c>vyralwf:{workflowId}:{parentNodeId}:btn0</c>) under the
    /// deterministic id the sync step's orphan sweep computes, carrying a
    /// marker name/text a canvas-driven re-save would overwrite.
    /// </summary>
    private static async Task<string> SeedComponentChildRowAsync(
        IDataService svc, string workflowId, string parentNodeId, string marker)
    {
        string key = ButtonKey(workflowId, parentNodeId);
        var child = new Workflow
        {
            Id = DeterministicWorkflowId(key),
            Name = $"Links flow ▸ {marker}",
            Enabled = true,
            Category = "Component",
            ComponentKey = key,
            Trigger = new WorkflowTrigger
            {
                Type = WorkflowTriggerTypes.ButtonClick,
                Platform = "Discord"
            },
            Nodes =
            {
                new WorkflowNode
                {
                    Id = $"seed-{parentNodeId}",
                    Type = "send_message",
                    Config = new Dictionary<string, string> { ["text"] = marker }
                }
            }
        };
        await svc.SaveWorkflowAsync(WorkflowJson.ToRow(child));
        return key;
    }

    /// <summary>
    /// Loads the two-child flow, tracks both sub-nodes and poisons only the
    /// bad sub-chain node's Config (throw on its capture-time enumeration).
    /// </summary>
    private static async Task<FlowEditorViewModel> CreatePoisonedTwoChildEditorAsync(
        IDataService svc, string workflowId, string commandId)
    {
        var vm = CreateViewModel(svc);
        await vm.InitializeAsync(MakeWorkflowWithTwoButtonChildren(workflowId, commandId), null);
        TrackComponentSubNode(vm, "msgGood", "btnsubGood");
        TrackComponentSubNode(vm, "msgBad", "btnsubBad");
        InstallThrowingConfig(vm.Nodes.First(n => n.Id == "childBad"));
        return vm;
    }

    /// <summary>
    /// Runs the save on a pool thread behind the same 30s completion guard
    /// as the single-node capture test: a regression that lands the capture
    /// throw in SaveAsync's outer catch (MessageBox) must fail bounded and
    /// named, not hang the test thread's sync context.
    /// </summary>
    private static async Task RunSaveAsyncBoundedAsync(FlowEditorViewModel vm)
    {
        var saveTask = Task.Run(() => vm.SaveAsync());
        var winner = await Task.WhenAny(saveTask, Task.Delay(TimeSpan.FromSeconds(30)));
        Assert.True(winner == saveTask,
            $"SaveAsync did not complete within 30s (StatusText='{vm.StatusText}')");
        await saveTask;
    }

    private static List<Workflow> ComponentChildrenOf(string workflowId, IEnumerable<WorkflowEntity> rows) =>
        rows.Select(WorkflowJson.FromRow)
            .Where(w => w.ComponentKey != null &&
                        w.ComponentKey.StartsWith($"vyralwf:{workflowId}:", StringComparison.Ordinal))
            .ToList();

    /// <summary>
    /// #371 acceptance 1 — partial-capture survival: msgGood's child is
    /// captured before msgBad's capture throws, so the good child row must
    /// persist from THIS save, the bad child must be absent, and the save
    /// completes flagged with the captured-in-full warning.
    /// </summary>
    [Fact]
    public async Task SaveAsync_PartialCapture_GoodChildPersistedBadChildSkippedAndFlagged()
    {
        var inner = CreateInnerService();
        await inner.EnsureDatabaseCreatedAsync();
        var commandId = "cmd-issue371-partial";
        await SeedRowAsync(inner, commandId);
        var svc = CreateGatedService(inner, out var gated);

        var workflowId = Guid.NewGuid().ToString("N");
        var draftPath = DraftPathFor(workflowId);
        if (File.Exists(draftPath))
        {
            File.Delete(draftPath);
        }

        FlowEditorViewModel? vm = null;
        try
        {
            vm = await CreatePoisonedTwoChildEditorAsync(svc, workflowId, commandId);
            gated.ReleaseSaveGate.TrySetResult();

            await RunSaveAsyncBoundedAsync(vm);

            // Save completed as a save, flagged honestly: bad node skipped,
            // good child synced (exactly one).
            Assert.Contains("saved and live", vm.StatusText);
            Assert.Contains("component sub-flows could not be captured in full", vm.StatusText);
            Assert.Contains("(1 component sub-flow saved)", vm.StatusText);
            Assert.DoesNotContain("Save failed", vm.StatusText);
            // Issue #372 (rebased over #371): a partial capture is an
            // unsaved sub-persist — the good child synced but the bad
            // node's sub-flow was not captured, so the editor stays
            // dirty for the "SAVE again later" the status note promises.
            Assert.True(vm.IsDirty);

            var rows = await inner.GetWorkflowsAsync();
            Assert.Contains(workflowId, rows.Select(w => w.Id));

            var children = ComponentChildrenOf(workflowId, rows);

            // The good child captured before the throw was persisted by
            // this save, chain intact...
            var goodChild = children.FirstOrDefault(w => w.ComponentKey == ButtonKey(workflowId, "msgGood"));
            Assert.NotNull(goodChild);
            Assert.Contains(goodChild!.Nodes,
                n => n.Type == "send_message" &&
                     n.Config.TryGetValue("text", out string? t) && t == "good child hi");

            // ...and the throwing node's child was skipped entirely.
            Assert.DoesNotContain(children, w => w.ComponentKey == ButtonKey(workflowId, "msgBad"));
        }
        finally
        {
            await CleanupAsync(vm, draftPath, gated);
        }
    }

    /// <summary>
    /// #371 acceptance 2 — orphan-sweep-skip: with the same partial capture,
    /// pre-existing child rows absent from the capture (the bad node's
    /// previously saved child, and a child whose parent node is gone from
    /// the canvas) must NOT be swept — absence from a partial capture is
    /// capture loss, not an editor removal. The next complete save sweeps
    /// again; this save must delete nothing.
    /// </summary>
    [Fact]
    public async Task SaveAsync_PartialCapture_OrphanSweepSkipped_PreExistingRowsSurvive()
    {
        var inner = CreateInnerService();
        await inner.EnsureDatabaseCreatedAsync();
        var commandId = "cmd-issue371-sweep";
        await SeedRowAsync(inner, commandId);
        var svc = CreateGatedService(inner, out var gated);

        var workflowId = Guid.NewGuid().ToString("N");
        var draftPath = DraftPathFor(workflowId);
        if (File.Exists(draftPath))
        {
            File.Delete(draftPath);
        }

        FlowEditorViewModel? vm = null;
        try
        {
            // Pre-existing children: the bad node's last-saved child and an
            // orphan whose parent message node no longer exists.
            var badSeedKey = await SeedComponentChildRowAsync(inner, workflowId, "msgBad", "seeded bad child");
            var goneSeedKey = await SeedComponentChildRowAsync(inner, workflowId, "msgGone", "seeded orphan child");

            vm = await CreatePoisonedTwoChildEditorAsync(svc, workflowId, commandId);
            gated.ReleaseSaveGate.TrySetResult();

            await RunSaveAsyncBoundedAsync(vm);

            Assert.Contains("saved and live", vm.StatusText);
            Assert.Contains("component sub-flows could not be captured in full", vm.StatusText);
            Assert.Contains("(1 component sub-flow saved)", vm.StatusText);
            Assert.DoesNotContain("removed", vm.StatusText);
            Assert.DoesNotContain("Save failed", vm.StatusText);

            var children = ComponentChildrenOf(workflowId, await inner.GetWorkflowsAsync());

            // The good child was captured and persisted by THIS save...
            var goodChild = children.FirstOrDefault(w => w.ComponentKey == ButtonKey(workflowId, "msgGood"));
            Assert.NotNull(goodChild);
            Assert.Contains(goodChild!.Nodes,
                n => n.Type == "send_message" &&
                     n.Config.TryGetValue("text", out string? t) && t == "good child hi");

            // ...the bad node's pre-existing row survived the skipped
            // sweep untouched (seeded marker name/text, not a re-save)...
            var badChild = children.FirstOrDefault(w => w.ComponentKey == badSeedKey);
            Assert.NotNull(badChild);
            Assert.Equal("Links flow ▸ seeded bad child", badChild!.Name);
            Assert.Contains(badChild.Nodes,
                n => n.Config.TryGetValue("text", out string? t) && t == "seeded bad child");

            // ...and the orphan row — absent from the canvas AND from the
            // partial capture — survived too. Exactly these three children.
            var goneChild = children.FirstOrDefault(w => w.ComponentKey == goneSeedKey);
            Assert.NotNull(goneChild);
            Assert.Equal(3, children.Count);
        }
        finally
        {
            await CleanupAsync(vm, draftPath, gated);
        }
    }
}
