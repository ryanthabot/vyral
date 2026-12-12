using System;
using System.IO;
using System.Threading.Tasks;
using VyralBot.Core.Services.Moderation;
using VyralBot.Data;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression guard for issue #23: resolving the Discord mod channel must not
/// block on SQLite twice per chat message.
///
/// The engine's provider was a synchronous <c>Func&lt;string?&gt;</c>, so the DI
/// composition in App.xaml.cs was forced into sync-over-async
/// (<c>GetConfigValueAsync(...).GetAwaiter().GetResult()</c>, and on a
/// configured-miss <c>GetDiscordBotsAsync().GetAwaiter().GetResult()</c>) on a
/// provider that fires for EVERY DiscordChatMessageEvent — once in the App
/// subscriber filter and again inside
/// <see cref="ModCommandEngine.HandleMessageAsync"/>, even though both call
/// sites are already async. CONTEXT_MASTER forbids blocking waits.
///
/// These tests are deliberately reflection/source based so they compile
/// against both the old sync signature and the fixed async one: they fail
/// while the provider is sync or the App wiring blocks, and pass once the
/// provider is <c>Func&lt;Task&lt;string?&gt;&gt;</c> awaited at both call sites.
/// Resolution semantics (explicit Mod.ChannelId config wins; otherwise the
/// primary bot's ModChannelId, else the first bot with one set; empty = inert)
/// are pinned behaviourally by the Resolve_* tests below (via
/// <see cref="ModCommandEngine.ResolveModChannelIdAsync"/>) and do not change.
/// </summary>
public class ModChannelIdProviderAsyncTests
{
    private const string AppRelativePath = "VyralBot/src/VyralBot.UI/App.xaml.cs";
    private const string EngineRelativePath =
        "VyralBot/src/VyralBot.Core/Services/Moderation/ModCommandEngine.cs";

    [Fact]
    public void ModChannelIdProvider_IsAnAsyncDelegate()
    {
        var property = typeof(ModCommandEngine).GetProperty(nameof(ModCommandEngine.ModChannelIdProvider));
        Assert.True(property != null, "ModCommandEngine.ModChannelIdProvider property is missing.");

        // The provider backs onto SQLite (GetConfigValueAsync /
        // GetDiscordBotsAsync), so it must be awaitable rather than forcing
        // callers into .GetAwaiter().GetResult().
        Assert.Equal(typeof(Func<Task<string?>>), property!.PropertyType);
    }

    [Fact]
    public void AppModChannelWiring_DoesNotBlockOnSQLite()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);

        var appSource = File.ReadAllText(Path.Combine(root, AppRelativePath));
        var wiring = Extract(appSource, "modEngine.ModChannelIdProvider =", "modEngine.ModerationInvoker");

        Assert.DoesNotContain(".GetAwaiter().GetResult()", wiring);
        Assert.DoesNotContain("ModChannelIdProvider?.Invoke()", wiring);
    }

    [Fact]
    public void Engine_DoesNotInvokeProviderSynchronously()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);

        var engineSource = File.ReadAllText(Path.Combine(root, EngineRelativePath));

        // HandleMessageAsync is async, so it must await the provider instead
        // of invoking a sync delegate that blocks its handler thread.
        Assert.DoesNotContain("ModChannelIdProvider?.Invoke()", engineSource);
        Assert.Contains("await ModChannelIdProvider", engineSource);
    }

    // ------------------------------------------------------------------
    // Resolution semantics (must not change when going async): explicit
    // Mod.ChannelId config wins; otherwise the primary bot's ModChannelId,
    // else (no primary id) the first bot with one set; empty = inert.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Resolve_ConfiguredModChannelId_WinsOverBotRows()
    {
        var data = new FakeDataService();
        data.ConfigValues["Mod.ChannelId"] = "configured-channel";
        data.DiscordBots.Add(Bot("bot-1", "primary-channel"));
        data.DiscordBots.Add(Bot("bot-2", "other-channel"));

        var resolved = await ModCommandEngine.ResolveModChannelIdAsync(data, "bot-1");

        Assert.Equal("configured-channel", resolved);
    }

    [Fact]
    public async Task Resolve_Unconfigured_FallsBackToPrimaryBot()
    {
        var data = new FakeDataService();
        data.DiscordBots.Add(Bot("bot-1", "first-channel"));
        data.DiscordBots.Add(Bot("bot-2", "primary-channel"));

        var resolved = await ModCommandEngine.ResolveModChannelIdAsync(data, "bot-2");

        Assert.Equal("primary-channel", resolved);
    }

    [Fact]
    public async Task Resolve_UnconfiguredNoPrimary_FirstNonEmptyBotWins()
    {
        var data = new FakeDataService();
        data.DiscordBots.Add(Bot("bot-1", null));
        data.DiscordBots.Add(Bot("bot-2", "  "));
        data.DiscordBots.Add(Bot("bot-3", "first-set-channel"));
        data.DiscordBots.Add(Bot("bot-4", "later-channel"));

        var resolved = await ModCommandEngine.ResolveModChannelIdAsync(data, null);

        Assert.Equal("first-set-channel", resolved);
    }

    [Fact]
    public async Task Resolve_UnconfiguredPrimaryWithoutModChannel_ReturnsNull()
    {
        // Preserved prior semantics: when a primary bot id is supplied, its
        // row's ModChannelId is authoritative (null when unset) — the
        // first-bot-with-one fallback applies only when there is no primary.
        var data = new FakeDataService();
        data.DiscordBots.Add(Bot("bot-1", "other-channel"));
        data.DiscordBots.Add(Bot("bot-2", null));

        var resolved = await ModCommandEngine.ResolveModChannelIdAsync(data, "bot-2");

        Assert.Null(resolved);
    }

    [Fact]
    public async Task Resolve_NothingConfigured_ReturnsNull()
    {
        var data = new FakeDataService();
        data.DiscordBots.Add(Bot("bot-1", null));

        var resolved = await ModCommandEngine.ResolveModChannelIdAsync(data, null);

        Assert.Null(resolved);
    }

    private static DiscordBot Bot(string id, string? modChannelId)
        => new() { Id = id, Name = id, ModChannelId = modChannelId };

    private static string Extract(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Could not find '{startMarker}' in source.");
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"Could not find '{endMarker}' after '{startMarker}' in source.");
        return source[start..end];
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 12 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, AppRelativePath);
                if (File.Exists(candidate))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        return null;
    }
}
