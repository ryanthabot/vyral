using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Data;
using VyralBot.UI.Services;
using VyralBot.UI.ViewModels;
using VyralBot.Workflows.Models;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Behavioural pins (issue #111, held follow-up from #16/#69): the editor
/// VM itself — not just the import sanitizer — must land imports disabled
/// and keep the streamer's own enabled flag on restore/open.
///  - <c>TryImportSnapshot</c> forces <c>FlowEnabled=false</c> and says so
///    in <c>StatusText</c>, even when handed an enabled=true DTO directly
///    (bypassing <c>FlowSnapshotService.ParseDocument</c>);
///  - <c>RestoreSnapshot</c> (undo) copies <c>dto.Enabled</c> verbatim;
///  - opening an existing workflow (<c>InitializeAsync</c>) copies
///    <c>Workflow.Enabled</c> verbatim.
/// The pre-existing <see cref="ImportedWorkflowEnabledTests"/> pin the
/// sanitizer/DTO layer only; forcing FlowEnabled=dto.Enabled in
/// TryImportSnapshot (or stripping Enabled in RestoreSnapshot) would
/// still pass them. The VM is built with its real constructor on an STA
/// thread (it creates DispatcherTimers); the trigger/bridge services it
/// merely stores are uninitialized stand-ins, and IDataService is a
/// defaults-returning proxy.
/// </summary>
public class FlowEditorImportSnapshotTests
{
    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    /// <summary>IDataService proxy returning defaults (completed tasks / empty results).</summary>
    private class DataServiceProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => DefaultFor(targetMethod?.ReturnType);

        private static object? DefaultFor(Type? returnType)
        {
            if (returnType == null) return null;
            if (returnType == typeof(Task)) return Task.CompletedTask;
            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var resultType = returnType.GetGenericArguments()[0];
                return typeof(FlowEditorImportSnapshotTests)
                    .GetMethod(nameof(MakeCompleted), BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(resultType)
                    .Invoke(null, null);
            }

            return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
        }

        private static Task<T?> MakeCompleted<T>() => Task.FromResult<T?>(default);
    }

    private static void InvokeOnSta(Func<Task> action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                // No sync-context capture: awaits resume on the thread pool,
                // DispatcherTimers stay bound to this STA thread (un-pumped).
                SynchronizationContext.SetSynchronizationContext(null);
                action().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "STA work timed out");
        if (error != null)
        {
            throw error;
        }
    }

    private static FlowEditorViewModel CreateViewModel()
    {
        var dataService = DispatchProxy.Create<IDataService, DataServiceProxy>();
        var triggerService = (WorkflowTriggerService)RuntimeHelpers.GetUninitializedObject(typeof(WorkflowTriggerService));
        var discordBridge = (WorkflowDiscordBridge)RuntimeHelpers.GetUninitializedObject(typeof(WorkflowDiscordBridge));
        var marketplace = new MarketplaceService(null!, NullLogger<MarketplaceService>.Instance);
        return new FlowEditorViewModel(
            dataService,
            triggerService,
            discordBridge,
            marketplace,
            NullLogger<FlowEditorViewModel>.Instance);
    }

    private static FlowEditorSnapshotDto Snapshot(bool enabled) => new()
    {
        Id = "imported1",
        Name = "Imported Flow",
        Description = "arrives with Enabled=" + enabled,
        Enabled = enabled,
        Trigger = new FlowTriggerDto { Type = WorkflowTriggerTypes.Manual },
        EntryNodeId = "n1",
        Nodes = new List<FlowNodeDto>
        {
            new()
            {
                Id = "n1",
                BlockType = "send_message",
                Label = "Fire",
                X = 10,
                Y = 20,
                Config = new Dictionary<string, string> { ["text"] = "hi" }
            }
        }
    };

    private static bool InvokeTryImport(FlowEditorViewModel vm, FlowEditorSnapshotDto? dto, string sourceLabel)
    {
        var method = typeof(FlowEditorViewModel).GetMethod(
                "TryImportSnapshot", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("TryImportSnapshot moved — update the #111 tests");
        return (bool)method.Invoke(vm, new object?[] { dto, sourceLabel })!;
    }

    private static void InvokeRestore(FlowEditorViewModel vm, bool enabled)
    {
        var json = JsonSerializer.Serialize(Snapshot(enabled), new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        var method = typeof(FlowEditorViewModel).GetMethod(
                "RestoreSnapshot", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("RestoreSnapshot moved — update the #111 tests");
        method.Invoke(vm, new object[] { json });
    }

    // ------------------------------------------------------------------
    // TryImportSnapshot: always disabled + status text
    // ------------------------------------------------------------------

    [Fact]
    public void TryImportSnapshot_enabledDto_landsDisabledWithStatusText()
    {
        InvokeOnSta(() =>
        {
            var vm = CreateViewModel();

            var imported = InvokeTryImport(vm, Snapshot(enabled: true), "test import");

            Assert.True(imported);
            Assert.False(vm.FlowEnabled,
                "TryImportSnapshot must force FlowEnabled=false even for an enabled=true DTO.");
            Assert.Equal("Imported Flow", vm.FlowName);
            Assert.Contains("imported disabled", vm.StatusText);
            Assert.Contains("test import", vm.StatusText);

            return Task.CompletedTask;
        });
    }

    [Fact]
    public void TryImportSnapshot_nullDto_failsWithStatusText()
    {
        InvokeOnSta(() =>
        {
            var vm = CreateViewModel();

            var imported = InvokeTryImport(vm, null, "test import");

            Assert.False(imported);
            Assert.Contains("Import failed", vm.StatusText);

            return Task.CompletedTask;
        });
    }

    // ------------------------------------------------------------------
    // RestoreSnapshot: preserves the stored Enabled flag verbatim
    // ------------------------------------------------------------------

    [Fact]
    public void RestoreSnapshot_preservesStoredEnabledFlag()
    {
        InvokeOnSta(() =>
        {
            var vm = CreateViewModel();

            InvokeRestore(vm, enabled: true);
            Assert.True(vm.FlowEnabled,
                "RestoreSnapshot must preserve dto.Enabled=true (undo of own work).");

            InvokeRestore(vm, enabled: false);
            Assert.False(vm.FlowEnabled,
                "RestoreSnapshot must preserve dto.Enabled=false verbatim.");

            return Task.CompletedTask;
        });
    }

    // ------------------------------------------------------------------
    // Open-existing: InitializeAsync preserves Workflow.Enabled verbatim
    // ------------------------------------------------------------------

    [Fact]
    public void InitializeAsync_openExisting_preservesEnabledFlag()
    {
        InvokeOnSta(async () =>
        {
            var enabledVm = CreateViewModel();
            await enabledVm.InitializeAsync(new Workflow
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = "Existing Enabled",
                Enabled = true,
                Trigger = new WorkflowTrigger { Type = WorkflowTriggerTypes.Manual },
                Nodes = new List<WorkflowNode>()
            }, "Twitch");
            Assert.True(enabledVm.FlowEnabled,
                "Opening an existing enabled workflow must preserve Enabled=true.");

            var disabledVm = CreateViewModel();
            await disabledVm.InitializeAsync(new Workflow
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = "Existing Disabled",
                Enabled = false,
                Trigger = new WorkflowTrigger { Type = WorkflowTriggerTypes.Manual },
                Nodes = new List<WorkflowNode>()
            }, "Twitch");
            Assert.False(disabledVm.FlowEnabled,
                "Opening an existing disabled workflow must preserve Enabled=false.");
        });
    }
}
