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
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #98: restoring an unsaved flow-editor draft for an adopted
/// command flow blanks the per-platform reply boxes (the draft branch of
/// <see cref="FlowEditorViewModel.InitializeAsync"/> never loads them from
/// the linked Command row, and the snapshot DTO carries no such field), so
/// the next SAVE's persist step builds null JSON from the blank boxes and
/// overwrites the row's PlatformResponsesJson with null — silent loss.
/// </summary>
public class FlowEditorDraftPlatformResponsesTests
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

    private static IDataService CreateService()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vyral-issue98-{Guid.NewGuid():N}.db");
        return new DapperDataService($"Data Source={path}", NullLogger<DapperDataService>.Instance);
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

    /// <summary>Invokes the private save-time persist step SaveAsync calls after EnsureCommandRowAsync.</summary>
    private static async Task InvokePersistPlatformResponsesAsync(FlowEditorViewModel vm, Workflow workflow)
    {
        var method = typeof(FlowEditorViewModel).GetMethod(
            "PersistPlatformResponsesAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        var task = (Task)method!.Invoke(vm, new object[] { workflow })!;
        await task;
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
            Name = "!links98",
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
            CommandName = "links98",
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

    private static FlowEditorSnapshotDto MakeDraft(
        string workflowId, Dictionary<string, string>? platformResponses = null) => new()
        {
            Id = workflowId,
            Name = "Links flow (draft edit)",
            Enabled = true,
            Trigger = new FlowTriggerDto
            {
                Type = WorkflowTriggerTypes.Command,
                CommandName = "links98",
                CommandPrefix = "!"
            },
            PlatformResponses = platformResponses,
            Nodes = new List<FlowNodeDto>
            {
                new()
                {
                    Id = "draft-node-1",
                    BlockType = "send_message",
                    Label = "Send Message",
                    X = 10,
                    Y = 20,
                    Config = new Dictionary<string, string> { ["text"] = "hi" }
                }
            }
        };

    private static async Task WriteDraftAsync(string path, FlowEditorSnapshotDto draft)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(draft, JsonOpts.Indented));
    }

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

    [Fact]
    public async Task DraftRestore_ThenSaveStep_PreservesExistingPlatformResponsesJson()
    {
        var svc = CreateService();
        await svc.EnsureDatabaseCreatedAsync();

        var commandId = "cmd-issue98";
        var originalJson = Command.BuildPlatformResponsesJson(new Dictionary<string, string?>
        {
            ["Twitch"] = "twitch links",
            ["Kick"] = "kick links"
        });
        Assert.NotNull(originalJson);

        await svc.SaveCommandAsync(new Command
        {
            Id = commandId,
            Name = "!links98",
            Response = "default links",
            Permission = "Everyone",
            PlatformResponsesJson = originalJson
        });

        var workflowId = Guid.NewGuid().ToString("N");
        var workflow = new Workflow
        {
            Id = workflowId,
            Name = "Links flow",
            Enabled = true,
            Trigger = new WorkflowTrigger
            {
                Type = WorkflowTriggerTypes.Command,
                CommandName = "links98",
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

        // Legacy-shape draft as written by autosave before the fix: a plain
        // FlowEditorSnapshotDto with NO per-platform responses field.
        var draftPath = DraftPathFor(workflowId);
        Directory.CreateDirectory(Path.GetDirectoryName(draftPath)!);
        var draft = new FlowEditorSnapshotDto
        {
            Id = workflowId,
            Name = "Links flow (draft edit)",
            Enabled = true,
            Trigger = new FlowTriggerDto
            {
                Type = WorkflowTriggerTypes.Command,
                CommandName = "links98",
                CommandPrefix = "!"
            },
            Nodes = new List<FlowNodeDto>
            {
                new()
                {
                    Id = "draft-node-1",
                    BlockType = "send_message",
                    Label = "Send Message",
                    X = 10,
                    Y = 20,
                    Config = new Dictionary<string, string> { ["text"] = "hi" }
                }
            }
        };
        await File.WriteAllTextAsync(draftPath, JsonSerializer.Serialize(draft, JsonOpts.Indented));

        FlowEditorViewModel? vm = null;
        try
        {
            vm = CreateViewModel(svc);
            await vm.InitializeAsync(workflow, null);

            // Draft branch must leave the boxes showing the linked row's replies.
            Assert.Equal("twitch links", vm.PlatformResponseTwitch);
            Assert.Equal("kick links", vm.PlatformResponseKick);

            // The next SAVE's persist step must not wipe the row.
            await InvokePersistPlatformResponsesAsync(vm, workflow);

            var row = await svc.GetCommandAsync(commandId);
            Assert.NotNull(row);
            var map = Command.ParsePlatformResponses(row!.PlatformResponsesJson);
            Assert.Equal("twitch links", map.GetValueOrDefault("Twitch"));
            Assert.Equal("kick links", map.GetValueOrDefault("Kick"));
        }
        finally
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
    }

    [Fact]
    public async Task NeverLoaded_PersistStep_DoesNotOverwriteExistingResponses()
    {
        // Guard: a VM whose boxes were never loaded (InitializeAsync never
        // ran its load paths) must not let the persist step wipe the row
        // with init blanks.
        var svc = CreateService();
        await svc.EnsureDatabaseCreatedAsync();
        var commandId = "cmd-issue98-never";
        var originalJson = await SeedRowAsync(svc, commandId);

        var vm = CreateViewModel(svc);
        try
        {
            Assert.Equal(string.Empty, vm.PlatformResponseTwitch);
            // And no snapshot/draft written from this state may masquerade
            // as an authoritative all-blank clear on a later reopen.
            Assert.Null(vm.BuildSnapshotDto().PlatformResponses);

            await InvokePersistPlatformResponsesAsync(
                vm, MakeWorkflow(Guid.NewGuid().ToString("N"), commandId));

            var row = await svc.GetCommandAsync(commandId);
            Assert.NotNull(row);
            Assert.Equal(originalJson, row!.PlatformResponsesJson);
        }
        finally
        {
            await CleanupAsync(vm, DraftPathFor(Guid.NewGuid().ToString("N")));
        }
    }

    [Fact]
    public async Task IntentionalClear_AfterLoad_StillPersistsNull()
    {
        // The guard must not trap intentional clears: load from the row,
        // clear every box, save step → row goes back to NULL.
        var svc = CreateService();
        await svc.EnsureDatabaseCreatedAsync();
        var commandId = "cmd-issue98-clear";
        await SeedRowAsync(svc, commandId);

        var workflowId = Guid.NewGuid().ToString("N");
        var draftPath = DraftPathFor(workflowId);
        if (File.Exists(draftPath))
        {
            File.Delete(draftPath);
        }

        var vm = CreateViewModel(svc);
        try
        {
            var workflow = MakeWorkflow(workflowId, commandId);
            await vm.InitializeAsync(workflow, null);
            Assert.Equal("twitch links", vm.PlatformResponseTwitch);

            vm.PlatformResponseTwitch = string.Empty;
            vm.PlatformResponseKick = string.Empty;
            await InvokePersistPlatformResponsesAsync(vm, workflow);

            var row = await svc.GetCommandAsync(commandId);
            Assert.NotNull(row);
            Assert.Null(row!.PlatformResponsesJson);
        }
        finally
        {
            await CleanupAsync(vm, draftPath);
        }
    }

    [Fact]
    public async Task DraftWithCarriedResponses_SnapshotWinsOverRow()
    {
        // A draft carrying the new snapshot field is authoritative, even
        // where it differs from (or blanks out) the linked row.
        var svc = CreateService();
        await svc.EnsureDatabaseCreatedAsync();
        var commandId = "cmd-issue98-carried";
        await SeedRowAsync(svc, commandId);

        var workflowId = Guid.NewGuid().ToString("N");
        var draftPath = DraftPathFor(workflowId);
        await WriteDraftAsync(draftPath, MakeDraft(workflowId, new Dictionary<string, string>
        {
            ["Twitch"] = "draft twitch"
        }));

        var vm = CreateViewModel(svc);
        try
        {
            var workflow = MakeWorkflow(workflowId, commandId);
            await vm.InitializeAsync(workflow, null);

            Assert.Equal("draft twitch", vm.PlatformResponseTwitch);
            Assert.Equal(string.Empty, vm.PlatformResponseKick);

            await InvokePersistPlatformResponsesAsync(vm, workflow);

            var row = await svc.GetCommandAsync(commandId);
            Assert.NotNull(row);
            var map = Command.ParsePlatformResponses(row!.PlatformResponsesJson);
            var only = Assert.Single(map);
            Assert.Equal("Twitch", only.Key);
            Assert.Equal("draft twitch", only.Value);
        }
        finally
        {
            await CleanupAsync(vm, draftPath);
        }
    }

    [Fact]
    public async Task SnapshotDtoFromBoxes_CarriesPlatformResponses()
    {
        var svc = CreateService();
        await svc.EnsureDatabaseCreatedAsync();
        var commandId = "cmd-issue98-snapshot";
        await SeedRowAsync(svc, commandId);

        var workflowId = Guid.NewGuid().ToString("N");
        var draftPath = DraftPathFor(workflowId);
        if (File.Exists(draftPath))
        {
            File.Delete(draftPath);
        }

        var vm = CreateViewModel(svc);
        try
        {
            await vm.InitializeAsync(MakeWorkflow(workflowId, commandId), null);
            vm.PlatformResponseYouTube = "youtube links";

            var dto = vm.BuildSnapshotDto();

            Assert.NotNull(dto.PlatformResponses);
            Assert.Equal("twitch links", dto.PlatformResponses!["Twitch"]);
            Assert.Equal("kick links", dto.PlatformResponses!["Kick"]);
            Assert.Equal("youtube links", dto.PlatformResponses!["YouTube"]);
            Assert.Equal(string.Empty, dto.PlatformResponses!["Discord"]);
        }
        finally
        {
            await CleanupAsync(vm, draftPath);
        }
    }

    [Fact]
    public void ExportImport_RoundTripsAndSanitizesPlatformResponses()
    {
        var snapshot = new FlowEditorSnapshotDto
        {
            Id = "f-issue98",
            Name = "Links flow",
            PlatformResponses = new Dictionary<string, string>
            {
                ["twitch"] = "  twitch links  ",
                ["Kick"] = "kick links",
                ["TikTok"] = "no chat pipeline — dropped",
                ["Discord"] = "   "
            }
        };

        var parsed = FlowSnapshotService.ParseDocument(FlowSnapshotService.BuildDocument(snapshot));

        Assert.NotNull(parsed);
        Assert.NotNull(parsed!.PlatformResponses);
        Assert.Equal(2, parsed.PlatformResponses!.Count);
        Assert.Equal("twitch links", parsed.PlatformResponses!["Twitch"]); // canonical key + trimmed
        Assert.Equal("kick links", parsed.PlatformResponses!["Kick"]);
    }
}
