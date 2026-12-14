using System.IO;
using System.Reflection;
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
/// Issue #223 (follow-up of #98): when the four per-platform reply boxes were
/// never loaded from the linked Command row, the never-loaded guard rightly
/// skips the persist step so init blanks cannot overwrite the saved replies —
/// but <see cref="FlowEditorViewModel.SaveAsync"/> must tell the user. The
/// save itself succeeds (the workflow row is written and triggers reload);
/// only the per-platform replies are not saved, and the status text has to
/// say so instead of claiming unqualified success.
/// </summary>
public class FlowEditorSaveNeverLoadedWarningTests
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
        var path = Path.Combine(Path.GetTempPath(), $"vyral-issue223-{Guid.NewGuid():N}.db");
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
            Name = "!links223",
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
            CommandName = "links223",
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

    /// <summary>Puts the VM into the never-loaded state the #98 guard protects:</summary>
    private static void ForceNeverLoaded(FlowEditorViewModel vm)
    {
        var field = typeof(FlowEditorViewModel).GetField(
            "_platformResponsesLoaded", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        field!.SetValue(vm, false);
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
    public async Task SaveAsync_NeverLoaded_SavesWorkflowWarnsAboutRepliesAndPreservesRow()
    {
        var svc = CreateService();
        await svc.EnsureDatabaseCreatedAsync();
        var commandId = "cmd-issue223-never";
        var originalJson = await SeedRowAsync(svc, commandId);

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

            // Sanity: a normal open loads the boxes from the row.
            Assert.Equal("twitch links", vm.PlatformResponseTwitch);
            Assert.Equal("kick links", vm.PlatformResponseKick);

            // The streamer edits a reply in this session, but the boxes end
            // up in the never-loaded state (e.g. the row read failed at
            // open — exactly the state the #98 guard exists for).
            vm.PlatformResponseTwitch = "edited twitch reply (this session)";
            ForceNeverLoaded(vm);

            await vm.SaveAsync();

            // The workflow itself saved and went live...
            Assert.Contains("saved and live", vm.StatusText);
            Assert.Contains(workflowId, (await svc.GetWorkflowsAsync()).Select(w => w.Id));

            // ...the row's saved replies survived untouched (guard semantics
            // unchanged — the session edit was NOT persisted)...
            var row = await svc.GetCommandAsync(commandId);
            Assert.NotNull(row);
            Assert.Equal(originalJson, row!.PlatformResponsesJson);

            // ...but the status text must honestly say the per-platform
            // replies were not saved, instead of claiming full success.
            Assert.Contains("per-platform replies were not loaded", vm.StatusText);
            Assert.Contains("not saved", vm.StatusText);

            // Issue #372: the never-loaded skip is an unsaved
            // sub-persist, so the dirty clear must not present this
            // session's reply edit as saved.
            Assert.True(vm.IsDirty);
        }
        finally
        {
            await CleanupAsync(vm, draftPath);
        }
    }

    [Fact]
    public async Task SaveAsync_Loaded_PersistsRepliesWithoutNeverLoadedWarning()
    {
        var svc = CreateService();
        await svc.EnsureDatabaseCreatedAsync();
        var commandId = "cmd-issue223-loaded";
        await SeedRowAsync(svc, commandId);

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
            Assert.Equal("twitch links", vm.PlatformResponseTwitch);

            vm.PlatformResponseTwitch = "edited twitch reply (this session)";

            await vm.SaveAsync();

            Assert.Contains("saved and live", vm.StatusText);
            Assert.DoesNotContain("per-platform replies were not loaded", vm.StatusText);

            var row = await svc.GetCommandAsync(commandId);
            Assert.NotNull(row);
            var map = Command.ParsePlatformResponses(row!.PlatformResponsesJson);
            Assert.Equal("edited twitch reply (this session)", map.GetValueOrDefault("Twitch"));
            Assert.Equal("kick links", map.GetValueOrDefault("Kick"));
        }
        finally
        {
            await CleanupAsync(vm, draftPath);
        }
    }
}
