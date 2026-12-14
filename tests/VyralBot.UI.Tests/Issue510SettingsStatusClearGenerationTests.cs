using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Chat;
using VyralBot.Core.Services.Linking;
using VyralBot.Data.Entities;
using VyralBot.UI.ViewModels;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #510 (extension of #504/PR #509): every Settings status-clear site
/// beyond the automation saves must be generation-stamped. An earlier save's
/// delayed (2s) clear must not erase a later save's status message early;
/// the later message clears only at its own expiry.
///
/// Site classes covered (one behavioural test each):
///  - SettingsViewModel shared-helper sites (representative:
///    SaveSimpleBoolSettingAsync via the ModAutoCreateChannel toggle — same
///    "Setting saved" text twice, so the schedule-time stamp is what
///    supersedes the first clear).
///  - SettingsViewModel ad-hoc inline clears (representative:
///    SaveSupportLinksAsync's inline Task.Delay + StatusMessage = null).
///  - ViewerHubViewModel shared-helper sites (SaveGoalAsync — different
///    message texts, so the change-hook stamp is exercised).
///  - Twitch/KickChatSettingsViewModel ad-hoc Status clears.
/// </summary>
public class Issue510SettingsStatusClearGenerationTests
{
    // ── Class 1: SettingsViewModel shared ClearStatusAfterDelayAsync ─────

    [Fact]
    public async Task SettingsHelperSite_SecondSaveMessage_SurvivesFirstClear()
    {
        var data = new Wave2TestDataService();
        var vm = CreateSettingsVm(data);

        vm.ModAutoCreateChannel = false; // SaveSimpleBoolSettingAsync (helper site)
        await WaitUntilAsync(
            () => vm.StatusMessage == "Setting saved",
            timeoutMs: 10000,
            because: "first save set its status message");
        var firstMessageAt = DateTime.UtcNow;

        await Task.Delay(1200);
        vm.ModAutoCreateChannel = true; // second save, SAME message text

        await AssertSurvivesFirstExpiryAsync(
            () => vm.StatusMessage, "Setting saved", firstMessageAt, clearedValue: null);
    }

    // ── Class 2: SettingsViewModel ad-hoc inline clear ───────────────────

    [Fact]
    public async Task SettingsAdHocSite_SecondSaveMessage_SurvivesFirstClear()
    {
        var data = new Wave2TestDataService();
        var vm = CreateSettingsVm(data);

        var first = InvokePrivateAsync(vm, "SaveSupportLinksAsync");
        await WaitUntilAsync(
            () => vm.StatusMessage == "Support links saved",
            timeoutMs: 10000,
            because: "first save set its status message");
        var firstMessageAt = DateTime.UtcNow;

        await Task.Delay(1200);
        var second = InvokePrivateAsync(vm, "SaveSupportLinksAsync");

        await AssertSurvivesFirstExpiryAsync(
            () => vm.StatusMessage, "Support links saved", firstMessageAt, clearedValue: null);

        await Task.WhenAll(first, second);
    }

    // ── Class 3: ViewerHubViewModel shared ClearStatusAfterDelayAsync ────

    [Fact]
    public async Task ViewerHubHelperSite_SecondSaveMessage_SurvivesFirstClear()
    {
        var vm = (ViewerHubViewModel)RuntimeHelpers.GetUninitializedObject(typeof(ViewerHubViewModel));
        SetField(vm, "_logger", NullLogger<ViewerHubViewModel>.Instance);
        SetField(vm, "_socialGoalService", new StubSocialGoalService());

        var firstRow = new SocialGoalRow(vm, new SocialGoal { Id = Guid.NewGuid(), Name = "Alpha" });
        var first = vm.SaveGoalAsync(firstRow);
        await WaitUntilAsync(
            () => vm.StatusMessage == "Goal 'Alpha' saved",
            timeoutMs: 10000,
            because: "first goal save set its status message");
        var firstMessageAt = DateTime.UtcNow;

        await Task.Delay(1200);
        var secondRow = new SocialGoalRow(vm, new SocialGoal { Id = Guid.NewGuid(), Name = "Beta" });
        var second = vm.SaveGoalAsync(secondRow);

        await AssertSurvivesFirstExpiryAsync(
            () => vm.StatusMessage, "Goal 'Beta' saved", firstMessageAt, clearedValue: null);

        await Task.WhenAll(first, second);
    }

    // ── Class 4: Twitch/Kick chat-settings ad-hoc Status clears ──────────

    [Fact]
    public async Task TwitchChatSettings_SecondSaveMessage_SurvivesFirstClear()
    {
        var vm = new TwitchChatSettingsViewModel(
            NullLogger<TwitchChatSettingsViewModel>.Instance,
            new StubChatEventSettingsService(),
            new IntegrationWave8DataService(),
            new RecordingEventBus());
        await vm.InitializeAsync();

        var first = InvokePrivateAsync(vm, "SaveSettingsAsync");
        await WaitUntilAsync(
            () => vm.Status == "Settings saved!",
            timeoutMs: 10000,
            because: "first save set its status message");
        var firstMessageAt = DateTime.UtcNow;

        await Task.Delay(1200);
        var second = InvokePrivateAsync(vm, "SaveSettingsAsync");

        await AssertSurvivesFirstExpiryAsync(
            () => vm.Status, "Settings saved!", firstMessageAt, clearedValue: "");

        await Task.WhenAll(first, second);
    }

    [Fact]
    public async Task KickChatSettings_SecondSaveMessage_SurvivesFirstClear()
    {
        var vm = new KickChatSettingsViewModel(
            NullLogger<KickChatSettingsViewModel>.Instance,
            new StubChatEventSettingsService(),
            new IntegrationWave8DataService());
        await vm.InitializeAsync();

        var first = InvokePrivateAsync(vm, "SaveSettingsAsync");
        await WaitUntilAsync(
            () => vm.Status == "Settings saved!",
            timeoutMs: 10000,
            because: "first save set its status message");
        var firstMessageAt = DateTime.UtcNow;

        await Task.Delay(1200);
        var second = InvokePrivateAsync(vm, "SaveSettingsAsync");

        await AssertSurvivesFirstExpiryAsync(
            () => vm.Status, "Settings saved!", firstMessageAt, clearedValue: "");

        await Task.WhenAll(first, second);
    }

    // ── Shared assertions / harness ──────────────────────────────────────

    /// <summary>
    /// At firstMessageAt + 2.4s the FIRST save's 2s clear has fired but the
    /// SECOND save's own expiry (~firstMessageAt + 3.2s) has not: the second
    /// message must still be shown. It must then clear at its own expiry.
    /// </summary>
    private static async Task AssertSurvivesFirstExpiryAsync(
        Func<string?> getStatus, string expectedMessage, DateTime firstMessageAt, string? clearedValue)
    {
        var pastFirstExpiry = firstMessageAt.AddMilliseconds(2400);
        var now = DateTime.UtcNow;
        if (now < pastFirstExpiry)
        {
            await Task.Delay(pastFirstExpiry - now);
        }

        Assert.Equal(expectedMessage, getStatus());

        await WaitUntilAsync(
            () => getStatus() == clearedValue,
            timeoutMs: 10000,
            because: "second save's message cleared at its own expiry");
    }

    private static SettingsViewModel CreateSettingsVm(Wave2TestDataService data)
    {
        var vm = (SettingsViewModel)RuntimeHelpers.GetUninitializedObject(typeof(SettingsViewModel));
        SetField(vm, "_logger", NullLogger<SettingsViewModel>.Instance);
        SetField(vm, "_dataService", data);
        SetField(vm, "_categorySettingsLoaded", true);
        SetField(vm, "_modAutoCreateChannel", true);
        SetField(vm, "_discordInviteUrl", string.Empty);
        SetField(vm, "_ideasUrl", string.Empty);
        return vm;
    }

    private static Task InvokePrivateAsync(object target, string methodName)
    {
        var method = target.GetType().GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{target.GetType().Name}.{methodName} moved — update the #510 tests");
        return (Task)(method.Invoke(target, null)
            ?? throw new InvalidOperationException($"{methodName} returned null"));
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{target.GetType().Name}.{name} moved — update the #510 tests");
        field.SetValue(target, value);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs, string because)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        Assert.True(condition(), because);
    }

    private sealed class StubSocialGoalService : ISocialGoalService
    {
        public Task SeedDefaultsAsync() => Task.CompletedTask;
        public Task EvaluateViewerAsync(string viewerId, string username, string platform) => Task.CompletedTask;
        public Task<IEnumerable<SocialGoal>> GetGoalsAsync() => Task.FromResult(Enumerable.Empty<SocialGoal>());
        public Task SaveGoalAsync(SocialGoal goal) => Task.CompletedTask;
        public Task DeleteGoalAsync(Guid id) => Task.CompletedTask;
        public Task<int> GetCompletionCountAsync(Guid goalId) => Task.FromResult(0);
    }

    private sealed class StubChatEventSettingsService : IChatEventSettingsService
    {
        public Task<ChatEventSetting?> GetSettingAsync(string platform, string eventType)
            => Task.FromResult<ChatEventSetting?>(null);

        public Task<IEnumerable<ChatEventSetting>> GetAllSettingsAsync(string? platform = null)
            => Task.FromResult(Enumerable.Empty<ChatEventSetting>());

        public Task SaveSettingAsync(ChatEventSetting setting) => Task.CompletedTask;
        public Task DeleteSettingAsync(Guid id) => Task.CompletedTask;

        public Task<bool> IsEventEnabledAsync(string platform, string eventType)
            => Task.FromResult(true);

        public Task<bool> IsAutoReplyEnabledAsync(string platform, string eventType)
            => Task.FromResult(false);

        public Task<string?> GetAutoReplyMessageAsync(string platform, string eventType)
            => Task.FromResult<string?>(null);

        public Task<(bool Enabled, string? SoundFile, int Volume)> GetSoundSettingsAsync(string platform, string eventType)
            => Task.FromResult((true, (string?)null, 100));

        public void InvalidateCache()
        {
        }
    }
}
