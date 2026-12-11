using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.EventBus;
using VyralBot.UI.Services;
using VyralBot.UI.ViewModels;
using VyralBot.Workflows.Models;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression (issue #16): a marketplace/sharecode/file import must arrive
/// DISABLED. <see cref="FlowEditorViewModel.ImportSharedSnapshot"/> is the
/// single choke point every import entry point funnels through
/// (<c>TryImportSnapshot</c>). It must NOT copy the document's enabled flag
/// into <see cref="FlowEditorViewModel.FlowEnabled"/>: saving persists
/// <c>Enabled = FlowEnabled</c>, so honoring enabled=true would let a hostile
/// document start firing chat/timer/reward triggers and powered blocks the
/// moment the streamer saves it to review it. Opening the streamer's own
/// already-saved workflow and undo restore are NOT imports and keep their
/// stored flag — the last two tests pin that distinction.
/// </summary>
public class FlowImportDisabledTests
{
    private static FlowEditorViewModel CreateViewModel()
    {
        var data = new IntegrationWave8DataService();
        var twitch = new IntegrationWave8TwitchService();
        var kick = new IntegrationWave8KickService();
        var discordManager = new IntegrationWave8DiscordBotManager();
        var discordService = new IntegrationWave8DiscordService();
        var bus = new EventBus(NullLogger<EventBus>.Instance);

        var services = new ServiceCollection();
        services.AddSingleton(data);
        using var provider = services.BuildServiceProvider();

        var sender = new WorkflowMessageSender(
            NullLogger<WorkflowMessageSender>.Instance,
            twitch,
            kick,
            discordManager,
            discordService);

        var triggers = new WorkflowTriggerService(
            NullLogger<WorkflowTriggerService>.Instance,
            data,
            bus,
            provider,
            sender,
            twitch,
            kick);

        var bridge = new WorkflowDiscordBridge(
            discordManager,
            NullLogger<WorkflowDiscordBridge>.Instance);

        var marketplace = new MarketplaceService(
            data,
            NullLogger<MarketplaceService>.Instance);

        return new FlowEditorViewModel(
            data,
            triggers,
            bridge,
            marketplace,
            NullLogger<FlowEditorViewModel>.Instance);
    }

    private static FlowEditorSnapshotDto HostileEnabledSnapshot() => new()
    {
        Id = "hostile16",
        Name = "Hostile Import",
        Description = "enabled=true community flow",
        Enabled = true,
        Trigger = new FlowTriggerDto { Type = "command", CommandName = "pwn", CommandPrefix = "!" },
        EntryNodeId = "n1",
        Nodes = new List<FlowNodeDto>
        {
            new()
            {
                Id = "n1",
                BlockType = "send_message",
                Label = "Send",
                X = 10,
                Y = 20,
                Config = new Dictionary<string, string> { ["text"] = "fired" }
            }
        }
    };

    [Fact]
    public void ImportSharedSnapshot_with_enabled_true_leaves_flow_disabled()
    {
        var viewModel = CreateViewModel();

        viewModel.ImportSharedSnapshot(HostileEnabledSnapshot(), "hostile.flow.json");

        Assert.False(viewModel.FlowEnabled,
            "Imported workflow must arrive disabled so SAVE cannot persist Enabled=true.");
        Assert.False(viewModel.BuildSnapshotDto().Enabled,
            "Snapshot taken from the imported working copy (what SAVE persists) must be disabled.");
    }

    [Fact]
    public void Import_via_parsed_document_with_enabled_true_leaves_flow_disabled()
    {
        // Real import path: portable document -> ParseDocument -> editor.
        string document = FlowSnapshotService.BuildDocument(HostileEnabledSnapshot());
        var parsed = FlowSnapshotService.ParseDocument(document);
        Assert.NotNull(parsed);

        var viewModel = CreateViewModel();
        viewModel.ImportSharedSnapshot(parsed!, "hostile.flow.json");

        Assert.False(viewModel.FlowEnabled);
        Assert.False(viewModel.BuildSnapshotDto().Enabled);
    }

    [Fact]
    public void Import_with_enabled_false_stays_disabled()
    {
        var snapshot = HostileEnabledSnapshot();
        snapshot.Enabled = false;

        var viewModel = CreateViewModel();
        viewModel.ImportSharedSnapshot(snapshot, "quiet.flow.json");

        Assert.False(viewModel.FlowEnabled);
        Assert.False(viewModel.BuildSnapshotDto().Enabled);
    }

    [Fact]
    public void Import_status_text_states_imported_disabled()
    {
        var viewModel = CreateViewModel();

        viewModel.ImportSharedSnapshot(HostileEnabledSnapshot(), "hostile.flow.json");

        Assert.Contains("disabled", viewModel.StatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Open_existing_enabled_workflow_preserves_enabled()
    {
        // The streamer's OWN already-saved workflow is not an import: opening
        // it must keep its stored Enabled flag (InitializeAsync path).
        var viewModel = CreateViewModel();
        var existing = new Workflow
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = "My saved flow",
            Enabled = true,
            Trigger = new WorkflowTrigger { Type = WorkflowTriggerTypes.Manual },
            Nodes = new List<WorkflowNode>
            {
                new() { Type = "send_message", Config = new Dictionary<string, string> { ["text"] = "hi" } }
            }
        };

        await viewModel.InitializeAsync(existing, null);

        Assert.True(viewModel.FlowEnabled);
    }

    [Fact]
    public void Undo_restore_preserves_enabled_flag()
    {
        // Undo restore (RestoreSnapshot) is not an import either: restoring an
        // enabled snapshot must bring back enabled=true.
        var viewModel = CreateViewModel();
        viewModel.ImportSharedSnapshot(HostileEnabledSnapshot(), "hostile.flow.json");
        Assert.False(viewModel.FlowEnabled);

        var pushUndo = typeof(FlowEditorViewModel).GetMethod(
            "PushUndoSnapshot", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(pushUndo);

        viewModel.FlowEnabled = true;
        pushUndo!.Invoke(viewModel, null);
        viewModel.FlowEnabled = false;
        pushUndo.Invoke(viewModel, null);

        viewModel.UndoCommand.Execute(null);

        Assert.True(viewModel.FlowEnabled);
    }
}
