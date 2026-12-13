using System.IO;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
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
            Assert.False(vm.IsDirty);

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
}
