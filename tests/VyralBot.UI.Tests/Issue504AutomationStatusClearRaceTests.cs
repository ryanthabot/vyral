using System;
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
/// Issue #504 (follow-up from PR #502/#467): <c>ClearStatusAfterDelayAsync()</c>
/// unconditionally nulls <c>StatusMessage</c> 2s after it is scheduled. When a
/// second automation save lands during the first save's status window, the
/// first save's delayed clear fires during the second save's window and erases
/// the second message early — the stale timer is not generation-checked.
/// A later save's message must survive its full window; the earlier save's
/// clear must not touch it, and the later message must still clear at its own
/// expiry.
/// </summary>
public class Issue504AutomationStatusClearRaceTests
{
    [Fact]
    public async Task EarlierSaveStatusClear_DoesNotEraseLaterSaveMessageEarly()
    {
        var data = new Wave2TestDataService();
        var vm = CreateVm(data);

        // First save: status message appears and its 2s clear is scheduled.
        vm.WorkflowsEnabled = false;
        await WaitUntilAsync(
            () => vm.StatusMessage == "Automation settings saved",
            timeoutMs: 10000,
            because: "first save set its status message");
        var firstMessageAt = DateTime.UtcNow;

        // Second save ~1.2s later — after the first clear was scheduled but
        // well before it fires (2s). Same status text as the first save.
        await Task.Delay(1200);
        vm.WorkflowCommandTriggersEnabled = false;
        await WaitUntilAsync(
            () => data.ConfigValues.TryGetValue("Automation.CommandTriggersEnabled", out var v) && v == "False",
            timeoutMs: 10000,
            because: "second toggle persisted");

        // Wait until just after the FIRST save's clear expiry
        // (firstMessageAt + 2s) but before the SECOND save's expiry
        // (second save + 2s ≈ firstMessageAt + 3.2s).
        var pastFirstExpiry = firstMessageAt.AddMilliseconds(2400);
        var now = DateTime.UtcNow;
        if (now < pastFirstExpiry)
        {
            await Task.Delay(pastFirstExpiry - now);
        }

        Assert.Equal("Automation settings saved", vm.StatusMessage);

        // The second message still clears at its own expiry.
        await WaitUntilAsync(
            () => vm.StatusMessage == null,
            timeoutMs: 10000,
            because: "second save's message cleared at its own expiry");
    }

    // ── Harness (same shell pattern as Issue467AutomationSettingsSaveDropTests) ──

    private static SettingsViewModel CreateVm(Wave2TestDataService data)
    {
        var vm = (SettingsViewModel)RuntimeHelpers.GetUninitializedObject(typeof(SettingsViewModel));
        SetField(vm, "_logger", NullLogger<SettingsViewModel>.Instance);
        SetField(vm, "_dataService", data);
        SetField(vm, "_workflowTriggerService", CreateWorkflowTriggerService(data));
        SetField(vm, "_categorySettingsLoaded", true);
        SetField(vm, "_automationSettingsSaveLock", new object());

        SetField(vm, "_workflowsEnabled", true);
        SetField(vm, "_workflowCommandTriggersEnabled", true);
        SetField(vm, "_workflowEventTriggersEnabled", true);
        SetField(vm, "_workflowTimerTriggersEnabled", true);
        SetField(vm, "_workflowTimerIntervalSeconds", 60);
        SetField(vm, "_workflowHistoryRetentionDays", 90);
        return vm;
    }

    private static WorkflowTriggerService CreateWorkflowTriggerService(Wave2TestDataService data)
    {
        var svc = (WorkflowTriggerService)RuntimeHelpers.GetUninitializedObject(typeof(WorkflowTriggerService));
        SetField(svc, "_logger", NullLogger<WorkflowTriggerService>.Instance);
        SetField(svc, "_dataService", data);
        return svc;
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{target.GetType().Name}.{name} moved — update the #504 tests");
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
}
