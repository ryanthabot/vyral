using System.IO;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.EventBus;
using VyralBot.Data;
using VyralBot.Data.Entities;
using VyralBot.Integrations.Discord;
using VyralBot.Integrations.Kick;
using VyralBot.Integrations.Twitch;
using VyralBot.Integrations.YouTube;
using VyralBot.UI.Services;
using VyralBot.UI.ViewModels;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #171 reproduction: ChatHubViewModel resolves platform status from
/// live truth at initialize time (ResolveLiveStatus, #148) but never
/// subscribes to PlatformConnectionChangedEvent, so a platform that
/// connects/disconnects while the Chat Hub page stays open leaves the tab
/// status frozen until the page is re-initialized — the same false-status
/// class #123/#148 fixed statically, now as a staleness window.
///
/// The behavioral tests drive the REAL EventBus + REAL
/// PlatformConnectionService over DispatchProxy fakes whose IsConnected
/// flags can flip mid-test (the way a live service drops its connection),
/// then publish PlatformConnectionChangedEvent exactly as the platform
/// chat services / PlatformConnectionService do. The five per-platform
/// settings sub-ViewModels are deliberately NOT registered in the test
/// provider: ChatHubViewModel.InitializeAsync logs and swallows that
/// resolution failure (existing try/catch), and the live-status load runs
/// before it — the subscription under test must be active for the page
/// regardless. TikTok stays hard-coded "Coming Soon" (#70/#148).
/// </summary>
public class Issue171ChatHubLiveStatusTests
{
    [Fact]
    public async Task PlatformConnectionChanged_RefreshesChatHubLiveStatus_WithoutReinitializing()
    {
        var harness = CreateHarness(twitchConnected: true);
        try
        {
            await harness.ViewModel.InitializeAsync();

            // Live at initialize: tab status resolves Connected (#148).
            Assert.True(harness.ViewModel.IsTwitchConnected);
            Assert.Equal("Connected", harness.ViewModel.TwitchStatus);

            // The Twitch service drops its connection while Chat Hub stays
            // open (token revoked, service stopped, reconnect from another
            // page, ...) and the change is published on the EventBus — the
            // exact signal ChatViewModel/MainViewModel already consume.
            harness.Twitch.IsConnected = false;
            await harness.EventBus.PublishAsync(new PlatformConnectionChangedEvent
            {
                Source = "test",
                Platform = "Twitch",
                Connected = false,
            });

            var refreshed = await WaitUntilAsync(() => !harness.ViewModel.IsTwitchConnected, timeoutMs: 5000);
            Assert.True(refreshed,
                $"ChatHub status stayed stale after PlatformConnectionChangedEvent: " +
                $"IsTwitchConnected={harness.ViewModel.IsTwitchConnected}, TwitchStatus='{harness.ViewModel.TwitchStatus}'. " +
                "Expected the live resolution to re-run without page re-initialization.");

            // Credentials are still stored, so the honest state is
            // Configured — not connected, mirrored onto the selected tab.
            Assert.Equal("Configured — not connected", harness.ViewModel.TwitchStatus);
            Assert.Equal("Configured — not connected", harness.ViewModel.CurrentPlatformStatus);

            // TikTok has no pipeline: a connection event must not resurrect it.
            Assert.False(harness.ViewModel.IsTikTokConnected);
            Assert.Equal("Coming Soon", harness.ViewModel.TiktokStatus);
        }
        finally
        {
            DisposeHarness(harness);
        }
    }

    [Fact]
    public async Task DisposingChatHubViewModel_UnsubscribesFromConnectionEvents()
    {
        var harness = CreateHarness(twitchConnected: true);
        try
        {
            await harness.ViewModel.InitializeAsync();
            Assert.True(harness.ViewModel.IsTwitchConnected);

            // Page disposal bookkeeping must drop the handler, or every
            // navigation stacks another subscription on the bus.
            if (harness.ViewModel is IDisposable disposable)
                disposable.Dispose();

            harness.Twitch.IsConnected = false;
            await harness.EventBus.PublishAsync(new PlatformConnectionChangedEvent
            {
                Source = "test",
                Platform = "Twitch",
                Connected = false,
            });

            // Give any (wrongly still-live) handler time to run, then the
            // frozen status must be untouched because nobody is listening.
            await Task.Delay(500);
            Assert.True(harness.ViewModel.IsTwitchConnected);
            Assert.Equal("Connected", harness.ViewModel.TwitchStatus);
        }
        finally
        {
            DisposeHarness(harness);
        }
    }

    [Fact]
    public void MainViewModel_DisposesChatHubViewModelExplicitly_WhenNavigatingAway()
    {
        // ChatHubViewModel is a DI singleton resolved through a child scope:
        // scope.Dispose() never runs a singleton's Dispose (the OBS/Restream/
        // StreamDeck trap documented in DisposeNonEssentialViewModelsAsync),
        // so MainViewModel must dispose the VM itself or its EventBus
        // subscription leaks across navigations.
        var source = ReadRepoFile("VyralBot/src/VyralBot.UI/ViewModels/MainViewModel.cs");
        Assert.Contains("_chatHubViewModel.Dispose();", source);
    }

    // ----------------------------------------------------------------------
    // Harness: real EventBus + real PlatformConnectionService, DispatchProxy
    // fakes for the live services and the data layer.
    // ----------------------------------------------------------------------

    private sealed record Harness(
        ChatHubViewModel ViewModel,
        EventBus EventBus,
        FlagHandler Twitch,
        ServiceProvider Provider);

    private static Harness CreateHarness(bool twitchConnected)
    {
        var twitch = CreateFlagProxy<ITwitchService>(twitchConnected);
        var kick = CreateFlagProxy<IKickService>(connected: false);
        var youtube = CreateFlagProxy<IYouTubeService>(connected: false);
        var discord = CreateFlagProxy<IDiscordService>(connected: false);
        var discordBots = CreateFlagProxy<IDiscordBotManager>(connected: false);
        var dataService = CreateDataProxy();

        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var platformConnectionService = new PlatformConnectionService(
            NullLogger<PlatformConnectionService>.Instance,
            new ServiceCollection().BuildServiceProvider(),
            dataService,
            twitch,
            kick,
            youtube,
            discord,
            discordBots,
            eventBus);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDataService>(dataService);
        services.AddSingleton<PlatformConnectionService>(platformConnectionService);
        services.AddSingleton<IEventBus>(eventBus);
        var provider = services.BuildServiceProvider();

        // ActivatorUtilities tolerates the constructor shape (the fix adds
        // the IEventBus dependency ChatViewModel/MainViewModel already take).
        var viewModel = ActivatorUtilities.CreateInstance<ChatHubViewModel>(provider);
        return new Harness(viewModel, eventBus, (FlagHandler)twitch, provider);
    }

    private static void DisposeHarness(Harness harness)
    {
        if (harness.ViewModel is IDisposable disposable)
            disposable.Dispose();
        harness.EventBus.Dispose();
        harness.Provider.Dispose();
    }

    private static T CreateFlagProxy<T>(bool connected) where T : class
    {
        var proxy = DispatchProxy.Create<T, FlagHandler>();
        ((FlagHandler)(object)proxy).IsConnected = connected;
        return proxy;
    }

    private static IDataService CreateDataProxy()
        => DispatchProxy.Create<IDataService, PlatformRowDataHandler>();

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return true;
            await Task.Delay(50);
        }
        return condition();
    }

    /// <summary>
    /// Flippable IsConnected for the platform service interfaces
    /// (ITwitchService / IKickService / IYouTubeService / IDiscordService)
    /// and an empty Connected list for IDiscordBotManager.
    /// </summary>
    public class FlagHandler : DispatchProxy
    {
        public bool IsConnected { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod?.Name switch
            {
                "get_IsConnected" => IsConnected,
                "get_Connected" => Array.Empty<IDiscordService>(),
                _ => ProxyDefaults.For(targetMethod?.ReturnType),
            };
        }
    }

    /// <summary>
    /// IDataService fake serving one configured Twitch row (credentials
    /// stored, DB row still says Connected — the stale-DB shape from #123)
    /// and no rows for the other platforms.
    /// </summary>
    public class PlatformRowDataHandler : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IDataService.GetPlatformByNameAsync))
            {
                var name = args?.FirstOrDefault() as string;
                Platform? row = string.Equals(name, "Twitch", StringComparison.OrdinalIgnoreCase)
                    ? new Platform { Name = "Twitch", AccessToken = "stored-token", Status = "Connected" }
                    : null;
                return Task.FromResult(row);
            }
            return ProxyDefaults.For(targetMethod?.ReturnType);
        }
    }

    private static class ProxyDefaults
    {
        public static object? For(Type? returnType)
        {
            if (returnType == null || returnType == typeof(void))
                return null;
            if (returnType == typeof(Task))
                return Task.CompletedTask;
            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var resultType = returnType.GetGenericArguments()[0];
                var fromResult = typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(resultType);
                return fromResult.Invoke(null, new object?[] { resultType.IsValueType ? Activator.CreateInstance(resultType) : null });
            }
            return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
        }
    }

    private static string ReadRepoFile(string relativePath)
    {
        var root = FindRepoRoot() ?? throw new InvalidOperationException("repo root not found");
        var path = Path.Combine(root, relativePath);
        Assert.True(File.Exists(path), $"Expected file at {path}");
        return File.ReadAllText(path);
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 12 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, "VyralBot/src/VyralBot.UI/ViewModels/MainViewModel.cs");
                if (File.Exists(candidate))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return null;
    }
}
