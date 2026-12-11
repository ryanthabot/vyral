using System.IO;
using System.Text.RegularExpressions;
using VyralBot.Core.Services.Moderation;
using VyralBot.Data;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #23 reproduction: ModChannelIdProvider blocks on SQLite twice per
/// Discord message.
///
/// The provider was a synchronous <c>Func&lt;string?&gt;</c> wired in
/// App.xaml.cs to <c>GetConfigValueAsync(...).GetAwaiter().GetResult()</c>
/// and, on a configured-miss,
/// <c>GetDiscordBotsAsync().GetAwaiter().GetResult()</c>. It was invoked for
/// EVERY DiscordChatMessageEvent in the App subscriber filter and again
/// inside ModCommandEngine.HandleMessageAsync — both already async contexts —
/// so every Discord chat message sync-blocked a handler thread on SQLite,
/// violating the standing no-blocking-waits rule (CONTEXT_MASTER.md).
///
/// These tests compile against the current API (reflection + source scan) so
/// they fail at runtime today for exactly that reason, and pass once the
/// provider is an async delegate awaited at both call sites. Resolution
/// semantics are out of scope here: explicit Mod.ChannelId config wins,
/// otherwise primary bot's ModChannelId, else first bot with one set.
/// </summary>
public class ModChannelIdProviderAsyncTests
{
    [Fact]
    public void ModChannelIdProvider_IsAnAsyncDelegate()
    {
        var property = typeof(ModCommandEngine).GetProperty(nameof(ModCommandEngine.ModChannelIdProvider));
        Assert.NotNull(property);

        var type = property!.PropertyType;
        var args = type.IsGenericType ? type.GetGenericArguments() : Type.EmptyTypes;
        var resultType = args.Length > 0 ? args[^1] : null;

        var isAsync = resultType is not null
            && resultType.IsGenericType
            && resultType.GetGenericTypeDefinition() == typeof(Task<>)
            && resultType.GetGenericArguments()[0] == typeof(string);

        Assert.True(
            isAsync,
            $"ModChannelIdProvider must be an async delegate returning Task<string?> " +
            $"(e.g. Func<Task<string?>>), but is {type.FullName}. A sync Func<string?> forces " +
            $"the App wiring into GetAwaiter().GetResult() sync-over-async on the Discord hot path.");
    }

    [Fact]
    public void AppModChannelWiring_DoesNotBlockOnDataService()
    {
        var app = ReadRepoFile("VyralBot/src/VyralBot.UI/App.xaml.cs");

        var providerStart = app.IndexOf("modEngine.ModChannelIdProvider", StringComparison.Ordinal);
        Assert.True(providerStart >= 0, "App.xaml.cs no longer wires ModChannelIdProvider — update this guard with the new seam.");
        var providerEnd = app.IndexOf("modEngine.BotResolver", providerStart, StringComparison.Ordinal);
        Assert.True(providerEnd > providerStart, "Could not delimit the ModChannelIdProvider wiring block in App.xaml.cs.");
        var providerBlock = app[providerStart..providerEnd];

        Assert.DoesNotContain(".GetAwaiter().GetResult()", providerBlock);
        Assert.DoesNotContain(".Result", providerBlock);
        Assert.DoesNotContain(".Wait(", providerBlock);

        // The subscriber filter runs for every Discord message and must
        // await the (async) provider instead of invoking it synchronously.
        var subscriberStart = app.IndexOf("modEngine.DiscordChatSubscriber", StringComparison.Ordinal);
        Assert.True(subscriberStart >= 0, "App.xaml.cs no longer wires DiscordChatSubscriber.");
        var subscriberEnd = app.IndexOf("modEngine.ModerationInvoker", subscriberStart, StringComparison.Ordinal);
        Assert.True(subscriberEnd > subscriberStart, "Could not delimit the DiscordChatSubscriber block in App.xaml.cs.");
        var subscriberBlock = app[subscriberStart..subscriberEnd];

        Assert.DoesNotContain(".GetAwaiter().GetResult()", subscriberBlock);
        Assert.True(
            Regex.IsMatch(subscriberBlock, @"await[^;]*ModChannelIdProvider"),
            "The App DiscordChatMessageEvent subscriber must await ModChannelIdProvider, " +
            "not invoke it synchronously: " + subscriberBlock.Trim());
    }

    [Fact]
    public void EngineHandleMessage_AwaitsModChannelIdProvider()
    {
        var engine = ReadRepoFile("VyralBot/src/VyralBot.Core/Services/Moderation/ModCommandEngine.cs");

        Assert.True(
            Regex.IsMatch(engine, @"await[^;]*ModChannelIdProvider"),
            "ModCommandEngine.HandleMessageAsync must await ModChannelIdProvider (it is already " +
            "an async method); a bare synchronous Invoke() forces the provider to block on SQLite.");
    }

    // ------------------------------------------------------------------
    // Resolution semantics (must not change): explicit Mod.ChannelId config
    // wins (bot rows not even queried); otherwise primary bot's
    // ModChannelId; otherwise first bot with one set; else null (inert).
    // ------------------------------------------------------------------

    private static DiscordBot Bot(string id, string? modChannelId)
        => new() { Id = id, Name = id, ModChannelId = modChannelId };

    [Fact]
    public async Task ResolveAsync_ConfiguredModChannelId_Wins_And_SkipsBotRows()
    {
        var data = new FakeDataService();
        data.ConfigValues[ModChannelIdResolver.ConfigKey] = "configured-chan";
        data.BotRows.Add(Bot("bot-1", "bot-chan"));

        var resolved = await ModChannelIdResolver.ResolveAsync(data, primaryBotId: "bot-1");

        Assert.Equal("configured-chan", resolved);
        Assert.Equal(1, data.ConfigReadCount);
        Assert.Equal(0, data.BotRowsReadCount); // short-circuit: no second SQLite read
    }

    [Fact]
    public async Task ResolveAsync_Unconfigured_UsesPrimaryBotsModChannelId()
    {
        var data = new FakeDataService();
        data.BotRows.Add(Bot("bot-2", "other-chan"));
        data.BotRows.Add(Bot("bot-1", "primary-chan"));

        Assert.Equal("primary-chan", await ModChannelIdResolver.ResolveAsync(data, primaryBotId: "bot-1"));
        Assert.Equal(1, data.BotRowsReadCount);
    }

    [Fact]
    public async Task ResolveAsync_PrimaryBotWithoutModChannelId_DoesNotFallThroughToFirstBot()
    {
        // Original wiring: a named primary bot whose row has no ModChannelId
        // yields null (engine inert) — it does NOT fall back to another bot.
        var data = new FakeDataService();
        data.BotRows.Add(Bot("bot-2", "other-chan"));
        data.BotRows.Add(Bot("bot-1", null));

        Assert.Null(await ModChannelIdResolver.ResolveAsync(data, primaryBotId: "bot-1"));
    }

    [Fact]
    public async Task ResolveAsync_NoPrimary_UsesFirstBotWithNonEmptyModChannelId()
    {
        var data = new FakeDataService();
        data.BotRows.Add(Bot("bot-1", null));
        data.BotRows.Add(Bot("bot-2", "  "));
        data.BotRows.Add(Bot("bot-3", "first-set-chan"));
        data.BotRows.Add(Bot("bot-4", "later-chan"));

        Assert.Equal("first-set-chan", await ModChannelIdResolver.ResolveAsync(data, primaryBotId: null));
        Assert.Equal("first-set-chan", await ModChannelIdResolver.ResolveAsync(data, primaryBotId: "  "));
    }

    [Fact]
    public async Task ResolveAsync_NothingConfigured_ReturnsNull_EngineInert()
    {
        var data = new FakeDataService();
        data.ConfigValues[ModChannelIdResolver.ConfigKey] = "  ";
        data.BotRows.Add(Bot("bot-1", null));

        Assert.Null(await ModChannelIdResolver.ResolveAsync(data, primaryBotId: "bot-1"));
        Assert.Null(await ModChannelIdResolver.ResolveAsync(data, primaryBotId: null));
        Assert.Null(ModChannelIdResolver.PickModChannelId(null, Array.Empty<DiscordBot>(), null));
    }

    private static string ReadRepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException(
            $"Could not locate {relativePath} by walking up from {AppContext.BaseDirectory}.");
    }
}
