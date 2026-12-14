using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.UI.Services;
using VyralBot.UI.ViewModels;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #467: <c>SettingsViewModel.SaveAutomationSettingAsync</c> guards
/// re-entry with <c>_savingAutomationSettings</c> and simply returns when a
/// save is already in flight — no pending flag, no re-save. The guard is held
/// across <c>ClearStatusAfterDelayAsync()</c> (2s), so any automation toggle
/// made during that window (or during the DB writes / reload) is silently
/// dropped: the UI shows the new value but it is never persisted and reverts
/// on restart. The last toggle must always persist (and reload).
/// </summary>
public class Issue467AutomationSettingsSaveDropTests
{
    // ── Toggle during an in-flight save (gated Reload) ──────────────────

    [Fact]
    public async Task Toggle_MadeDuringInFlightSave_IsPersistedByReSave()
    {
        var data = new GatedDataService467(gateFirstReload: true);
        var vm = CreateVm(data);

        // First toggle: writes run synchronously, then the save parks inside
        // WorkflowTriggerService.ReloadSettingsAsync on the gate (guard held).
        vm.WorkflowsEnabled = false;
        await data.ReloadEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Second toggle while the first save is still in flight.
        vm.WorkflowCommandTriggersEnabled = false;

        data.ReleaseReload.TrySetResult();

        // The second toggle's value must eventually be persisted and the
        // settings reloaded again for it — not dropped with the guard return.
        await WaitUntilAsync(
            () => data.ConfigValues.TryGetValue("Automation.CommandTriggersEnabled", out var v) && v == "False"
                  && Volatile.Read(ref data.WorkflowsKeyReloadReads) >= 2,
            timeoutMs: 10000,
            because: $"second toggle persisted (CommandTriggersEnabled=False) and reloaded. " +
                     $"Actual persisted: CommandTriggersEnabled={data.ConfigValues.GetValueOrDefault("Automation.CommandTriggersEnabled", "<missing>")}, " +
                     $"reloadReads={Volatile.Read(ref data.WorkflowsKeyReloadReads)}");

        Assert.Equal("False", data.ConfigValues["Automation.CommandTriggersEnabled"]);
        Assert.Equal("False", data.ConfigValues["Automation.WorkflowsEnabled"]);
    }

    // ── Toggle during the 2s status-clear window ────────────────────────

    [Fact]
    public async Task Toggle_MadeDuringStatusClearWindow_IsPersisted()
    {
        var data = new GatedDataService467(gateFirstReload: false);
        var vm = CreateVm(data);

        vm.WorkflowsEnabled = false;

        // Wait until the first save has written all six values — at that point
        // the buggy code is inside ClearStatusAfterDelayAsync (2s) still
        // holding _savingAutomationSettings. Toggle immediately, well inside
        // the window.
        await WaitUntilAsync(
            () => data.ConfigValues.TryGetValue("Automation.WorkflowsEnabled", out var v) && v == "False"
                  && data.ConfigValues.ContainsKey("Automation.ExecutionHistoryRetentionDays"),
            timeoutMs: 10000,
            because: "first save's six writes landed");

        vm.WorkflowTimerTriggersEnabled = false;

        await WaitUntilAsync(
            () => data.ConfigValues.TryGetValue("Automation.TimerTriggersEnabled", out var v) && v == "False"
                  && Volatile.Read(ref data.WorkflowsKeyReloadReads) >= 2,
            timeoutMs: 10000,
            because: $"second toggle persisted (TimerTriggersEnabled=False) and reloaded. " +
                     $"Actual persisted: TimerTriggersEnabled={data.ConfigValues.GetValueOrDefault("Automation.TimerTriggersEnabled", "<missing>")}, " +
                     $"reloadReads={Volatile.Read(ref data.WorkflowsKeyReloadReads)}");

        Assert.Equal("False", data.ConfigValues["Automation.TimerTriggersEnabled"]);
        Assert.Equal("False", data.ConfigValues["Automation.WorkflowsEnabled"]);
    }

    // ── Harness ─────────────────────────────────────────────────────────

    private static SettingsViewModel CreateVm(GatedDataService467 data)
    {
        var vm = (SettingsViewModel)RuntimeHelpers.GetUninitializedObject(typeof(SettingsViewModel));
        SetField(vm, "_logger", NullLogger<SettingsViewModel>.Instance);
        SetField(vm, "_dataService", data);
        SetField(vm, "_workflowTriggerService", CreateWorkflowTriggerService(data));
        SetField(vm, "_categorySettingsLoaded", true);
        SetField(vm, "_automationSettingsSaveLock", new object());

        // Seed the automation backing fields directly (no hooks) to the same
        // defaults the field initializers would give a normally-constructed VM.
        SetField(vm, "_workflowsEnabled", true);
        SetField(vm, "_workflowCommandTriggersEnabled", true);
        SetField(vm, "_workflowEventTriggersEnabled", true);
        SetField(vm, "_workflowTimerTriggersEnabled", true);
        SetField(vm, "_workflowTimerIntervalSeconds", 60);
        SetField(vm, "_workflowHistoryRetentionDays", 90);
        return vm;
    }

    private static WorkflowTriggerService CreateWorkflowTriggerService(GatedDataService467 data)
    {
        // ReloadSettingsAsync only touches _dataService/_logger/_tickTimer
        // (null = not started), so an uninitialized shell with those two
        // fields set is enough — same pattern as Issue470's Settings VM.
        var svc = (WorkflowTriggerService)RuntimeHelpers.GetUninitializedObject(typeof(WorkflowTriggerService));
        SetField(svc, "_logger", NullLogger<WorkflowTriggerService>.Instance);
        SetField(svc, "_dataService", data);
        return svc;
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{target.GetType().Name}.{name} moved — update the #467 tests");
        field.SetValue(target, value);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs, string because)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        Assert.True(condition(), because);
    }

    /// <summary>
    /// Wave2TestDataService with a one-shot gate on the first config read
    /// (which is the first read inside ReloadSettingsAsync, after the six
    /// writes) and a counter of ReloadSettingsAsync passes (one
    /// "Automation.WorkflowsEnabled" read per pass).
    /// </summary>
    private sealed class GatedDataService467 : Wave2TestDataService
    {
        private int _gateArmed;

        public GatedDataService467(bool gateFirstReload)
        {
            _gateArmed = gateFirstReload ? 1 : 0;
        }

        public TaskCompletionSource ReloadEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseReload { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int WorkflowsKeyReloadReads;

        public override async Task<string?> GetConfigValueAsync(string key)
        {
            if (key == "Automation.WorkflowsEnabled")
            {
                Interlocked.Increment(ref WorkflowsKeyReloadReads);
            }

            if (Interlocked.Exchange(ref _gateArmed, 0) == 1)
            {
                ReloadEntered.TrySetResult();
                await ReleaseReload.Task;
            }

            return await base.GetConfigValueAsync(key);
        }
    }
}
