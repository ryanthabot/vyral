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
/// Issue #304: when the per-platform reply persist step faults (the
/// <c>GetCommandAsync</c> read or the <c>SaveCommandAsync</c> write inside
/// <c>PersistPlatformResponsesAsync</c> throws), the failure is swallowed so
/// the save itself still succeeds — but <see cref="FlowEditorViewModel.SaveAsync"/>
/// must say so in the status text. Claiming the plain
/// "\"{name}\" saved and live — triggers reloaded." while the session's reply
/// edits silently did not persist is the same false-full-success class #223
/// fixed for the never-loaded guard path.
/// </summary>
public class FlowEditorSavePersistFailureWarningTests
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
    /// Delegates every call to the real inner service, except that the next
    /// <see cref="IDataService.GetCommandAsync"/> /
    /// <see cref="IDataService.SaveCommandAsync"/> call throws while the
    /// matching failure counter is armed. One-shot, so later calls in the
    /// same save (e.g. command-row adoption) proceed normally.
    /// </summary>
    private class FaultInjectingDataHandler : DispatchProxy
    {
        public IDataService Inner { get; set; } = null!;
        public int GetCommandFailuresRemaining { get; set; }
        public int SaveCommandFailuresRemaining { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod == null)
            {
                return null;
            }

            if (targetMethod.Name == nameof(IDataService.GetCommandAsync) && GetCommandFailuresRemaining > 0)
            {
                GetCommandFailuresRemaining--;
                throw new InvalidOperationException("simulated GetCommandAsync failure (issue #304)");
            }

            if (targetMethod.Name == nameof(IDataService.SaveCommandAsync) && SaveCommandFailuresRemaining > 0)
            {
                SaveCommandFailuresRemaining--;
                throw new InvalidOperationException("simulated SaveCommandAsync failure (issue #304)");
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

    private static IDataService CreateInnerService()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vyral-issue304-{Guid.NewGuid():N}.db");
        return new DapperDataService($"Data Source={path}", NullLogger<DapperDataService>.Instance);
    }

    private static IDataService CreateFaultInjectingService(IDataService inner, out FaultInjectingDataHandler handler)
    {
        var proxy = DispatchProxy.Create<IDataService, FaultInjectingDataHandler>();
        handler = (FaultInjectingDataHandler)(object)proxy;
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
            Name = "!links304",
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
            CommandName = "links304",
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
    public async Task SaveAsync_PersistReadThrows_SavesWorkflowButWarnsRepliesCouldNotBeSaved()
    {
        var inner = CreateInnerService();
        await inner.EnsureDatabaseCreatedAsync();
        var commandId = "cmd-issue304-get";
        var originalJson = await SeedRowAsync(inner, commandId);
        var svc = CreateFaultInjectingService(inner, out var fault);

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
            Assert.Equal("kick links", vm.PlatformResponseKick);

            vm.PlatformResponseTwitch = "edited twitch reply (this session)";

            // The persist step's GetCommandAsync read faults (one-shot).
            fault.GetCommandFailuresRemaining = 1;

            await vm.SaveAsync();

            // The workflow itself saved and went live...
            Assert.Contains("saved and live", vm.StatusText);
            Assert.Contains(workflowId, (await inner.GetWorkflowsAsync()).Select(w => w.Id));

            // ...the edited reply was NOT persisted (the read faulted) and
            // the row's saved replies survived untouched...
            var row = await inner.GetCommandAsync(commandId);
            Assert.NotNull(row);
            Assert.Equal(originalJson, row!.PlatformResponsesJson);

            // ...but the status text must honestly say the per-platform
            // replies could not be saved, not claim plain full success.
            Assert.Contains("per-platform replies could not be saved", vm.StatusText);

            // Issue #372: a failed sub-persist also gates the dirty
            // clear — the unsaved reply edit must stay dirty (draft
            // kept), not present as saved.
            Assert.True(vm.IsDirty);
        }
        finally
        {
            await CleanupAsync(vm, draftPath);
        }
    }

    [Fact]
    public async Task SaveAsync_PersistWriteThrows_SavesWorkflowButWarnsRepliesCouldNotBeSaved()
    {
        var inner = CreateInnerService();
        await inner.EnsureDatabaseCreatedAsync();
        var commandId = "cmd-issue304-save";
        var originalJson = await SeedRowAsync(inner, commandId);
        var svc = CreateFaultInjectingService(inner, out var fault);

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
            Assert.Equal("kick links", vm.PlatformResponseKick);

            vm.PlatformResponseTwitch = "edited twitch reply (this session)";

            // The persist step's SaveCommandAsync write faults (one-shot).
            fault.SaveCommandFailuresRemaining = 1;

            await vm.SaveAsync();

            // The workflow itself saved and went live...
            Assert.Contains("saved and live", vm.StatusText);
            Assert.Contains(workflowId, (await inner.GetWorkflowsAsync()).Select(w => w.Id));

            // ...the edited reply was NOT persisted (the write faulted) and
            // the row's saved replies survived untouched...
            var row = await inner.GetCommandAsync(commandId);
            Assert.NotNull(row);
            Assert.Equal(originalJson, row!.PlatformResponsesJson);

            // ...but the status text must honestly say the per-platform
            // replies could not be saved, not claim plain full success.
            Assert.Contains("per-platform replies could not be saved", vm.StatusText);
            Assert.DoesNotContain("per-platform replies were not loaded", vm.StatusText);

            // Issue #372: failed sub-persist keeps the editor dirty.
            Assert.True(vm.IsDirty);
        }
        finally
        {
            await CleanupAsync(vm, draftPath);
        }
    }

    [Fact]
    public async Task SaveAsync_LoadedAndPersisted_ShowsPlainSuccessWithoutFailureNote()
    {
        var inner = CreateInnerService();
        await inner.EnsureDatabaseCreatedAsync();
        var commandId = "cmd-issue304-persisted";
        await SeedRowAsync(inner, commandId);

        var workflowId = Guid.NewGuid().ToString("N");
        var draftPath = DraftPathFor(workflowId);
        if (File.Exists(draftPath))
        {
            File.Delete(draftPath);
        }

        FlowEditorViewModel? vm = null;
        try
        {
            vm = CreateViewModel(inner);
            await vm.InitializeAsync(MakeWorkflow(workflowId, commandId), null);
            Assert.Equal("twitch links", vm.PlatformResponseTwitch);

            vm.PlatformResponseTwitch = "edited twitch reply (this session)";

            await vm.SaveAsync();

            Assert.Contains("saved and live", vm.StatusText);
            Assert.DoesNotContain("per-platform replies could not be saved", vm.StatusText);
            Assert.DoesNotContain("per-platform replies were not loaded", vm.StatusText);

            var row = await inner.GetCommandAsync(commandId);
            Assert.NotNull(row);
            var map = Command.ParsePlatformResponses(row!.PlatformResponsesJson);
            Assert.Equal("edited twitch reply (this session)", map.GetValueOrDefault("Twitch"));
        }
        finally
        {
            await CleanupAsync(vm, draftPath);
        }
    }
}
