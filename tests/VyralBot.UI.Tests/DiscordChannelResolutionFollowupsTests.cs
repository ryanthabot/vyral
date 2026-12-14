using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Linking;
using VyralBot.Core.Services.Moderation;
using VyralBot.Data;
using VyralBot.Data.Entities;
using VyralBot.UI.Services;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #126 (held follow-ups from PR #100 review):
///
///  1. Missing-botId fallback in the streamfx channel resolver: when the
///     origin bot id is absent, resolution must fail closed for streamfx —
///     today <see cref="ModCommandEngine.ResolveModChannelIdAsync"/> falls
///     back to the first bot row with a ModChannelId set (the Primary allow),
///     and the ChatViewModel streamfx gate passes a possibly-null botId
///     straight into it with no guard.
///  2. The "!mod" path resolves the mod channel via the Primary bot only
///     (ModChannelIdProvider takes no bot id; App.xaml.cs wires it to
///     Primary) — so a non-primary bot's mod channel never matches (its
///     !mod commands are silently dropped) and Primary's channel
///     accidentally authorizes any other bot's commands. It must resolve
///     per origin bot like the streamfx strict check (#94).
///
/// Acceptance: missing-botId deny, non-primary bot mod-channel allow,
/// cross-bot channel deny. Tier gating unchanged. ChatViewModel/App wiring
/// is pinned by source inspection (house pattern, see
/// StreamEffectChannelGatingTests); the resolver and engine behaviour are
/// exercised directly.
///
/// The engine harness below wires ModChannelIdProvider the way App.xaml.cs
/// does (fixed in #126): per origin bot,
/// <c>botId =&gt; ResolveModChannelIdAsync(Data, botId)</c>.
/// </summary>
public class DiscordChannelResolutionFollowupsTests
{
    private const string PrimaryBotId = "bot-1";
    private const string PrimaryChannel = "primary-channel";
    private const string SecondaryBotId = "bot-2";
    private const string SecondaryChannel = "bot2-channel";
    private const string AdminSender = "999000";
    private const string AdminName = "boss";

    // ------------------------------------------------------------------
    // Part 1: missing origin bot id must fail closed (streamfx resolver).
    // ------------------------------------------------------------------

    [Fact]
    public async Task ResolveModChannel_MissingBotId_FailsClosed_NoFirstBotFallback()
    {
        var data = new FakeDataService();
        data.DiscordBots.Add(new DiscordBot { Id = PrimaryBotId, Name = PrimaryBotId, ModChannelId = PrimaryChannel });
        data.DiscordBots.Add(new DiscordBot { Id = SecondaryBotId, Name = SecondaryBotId, ModChannelId = SecondaryChannel });

        // Absent origin bot id: must NOT resolve to the first/Primary bot's
        // channel (that would let a streamfx command with unknown origin
        // bot pass in the Primary's mod channel).
        Assert.Null(await ModCommandEngine.ResolveModChannelIdAsync(data, null));
        Assert.Null(await ModCommandEngine.ResolveModChannelIdAsync(data, "  "));
        Assert.Null(await ModCommandEngine.ResolveModChannelIdAsync(data, ""));
    }

    [Fact]
    public void StreamEffectGate_MissingBotId_FailsClosed()
    {
        var gate = StreamEffectGateSource();

        // The streamfx gate must deny outright when the origin bot id is
        // absent, before consulting the connected-channel service or the
        // mod-channel resolver.
        Assert.Contains("IsNullOrWhiteSpace(botId)", gate);
    }

    // ------------------------------------------------------------------
    // Part 2: !mod resolves the mod channel per origin bot.
    // ------------------------------------------------------------------

    [Fact]
    public void ModChannelIdProvider_IsPerBotDelegate()
    {
        var property = typeof(ModCommandEngine).GetProperty(nameof(ModCommandEngine.ModChannelIdProvider));
        Assert.True(property != null, "ModCommandEngine.ModChannelIdProvider property is missing.");

        // The provider must receive the ORIGIN bot id so the channel can be
        // resolved for that bot (Func<string?, Task<string?>>), not a
        // bot-less Func<Task<string?>> that can only ever answer for Primary.
        Assert.Equal(typeof(Func<string?, Task<string?>>), property!.PropertyType);
    }

    [Fact]
    public void AppModWiring_ResolvesPerOriginBot_NotViaPrimary()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);

        var appSource = File.ReadAllText(Path.Combine(root,
            "VyralBot", "src", "VyralBot.UI", "App.xaml.cs"));
        var wiring = Extract(appSource, "modEngine.ModChannelIdProvider =", "modEngine.ModerationInvoker");

        // The mod-channel wiring (provider + subscriber pre-filter) must
        // resolve against each message's origin bot, never the Primary bot.
        Assert.DoesNotContain(".Primary", wiring);
    }

    [Fact]
    public async Task ModCommand_NonPrimaryBot_OwnModChannel_IsProcessed()
    {
        var t = new Harness();

        // bot-2 posting in bot-2's OWN mod channel: must be processed.
        await t.Engine.HandleMessageAsync(new ModChannelMessage(
            SecondaryChannel, AdminSender, AdminName, "!mod addcurrency @victim 50", SecondaryBotId));

        Assert.NotEmpty(t.Bot.SentMessages);
    }

    [Fact]
    public async Task ModCommand_CrossBot_PrimaryChannel_IsDenied()
    {
        var t = new Harness();

        // bot-2 posting in Primary (bot-1)'s mod channel: must be denied —
        // Primary's channel must not authorize another bot's commands.
        await t.Engine.HandleMessageAsync(new ModChannelMessage(
            PrimaryChannel, AdminSender, AdminName, "!mod addcurrency @victim 50", SecondaryBotId));

        Assert.Empty(t.Bot.SentMessages);
        Assert.Empty(t.Data.ModActions);
    }

    // ------------------------------------------------------------------
    // harness (mirrors ModCommandEngineTests.Harness; provider wired the
    // way App.xaml.cs wires it today — Primary-resolved — see class doc)
    // ------------------------------------------------------------------

    private sealed class Harness
    {
        public Harness()
        {
            Data = new FakeDataService();
            Data.DiscordBots.Add(new DiscordBot { Id = PrimaryBotId, Name = PrimaryBotId, ModChannelId = PrimaryChannel });
            Data.DiscordBots.Add(new DiscordBot { Id = SecondaryBotId, Name = SecondaryBotId, ModChannelId = SecondaryChannel });

            var roles = new FakeModRoleService();
            roles.Store[AdminSender] = "Admin";
            Bot = new FakeDiscordBot();
            var bus = new EventBus(NullLogger<EventBus>.Instance);
            var giveaways = new GiveawayService(
                Data, bus, new FakeLinkedAccounts(), new FakeViewerStatus(),
                NullLogger<GiveawayService>.Instance);
            var polls = new PollService(Data, NullLogger<PollService>.Instance);

            Engine = new ModCommandEngine(
                roles, new ModTierResolver(roles, Bot), Data, new FakeCurrencyService(), giveaways, polls, bus,
                NullLogger<ModCommandEngine>.Instance)
            {
                // App.xaml.cs wiring (fixed in #126): per origin bot.
                ModChannelIdProvider = botId => ModCommandEngine.ResolveModChannelIdAsync(Data, botId),
                BotResolver = _ => Bot,
            };
        }

        public FakeDataService Data { get; }
        public FakeDiscordBot Bot { get; }
        public ModCommandEngine Engine { get; }
    }

    // ------------------------------------------------------------------
    // source helpers (same technique as StreamEffectChannelGatingTests)
    // ------------------------------------------------------------------

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 16 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName,
                    "VyralBot", "src", "VyralBot.UI", "ViewModels", "ChatViewModel.cs");
                if (File.Exists(candidate))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        return null;
    }

    /// <summary>Source of IsStreamEffectChannelAsync only (to the next member).</summary>
    private static string StreamEffectGateSource()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate repo root containing ChatViewModel.cs from " + AppContext.BaseDirectory);
        var src = File.ReadAllText(Path.Combine(root,
            "VyralBot", "src", "VyralBot.UI", "ViewModels", "ChatViewModel.cs"));
        var start = src.IndexOf("Task<bool> IsStreamEffectChannelAsync", StringComparison.Ordinal);
        Assert.True(start >= 0, "IsStreamEffectChannelAsync not found in ChatViewModel.cs");
        start = src.LastIndexOf('\n', start) + 1;
        var end = src.IndexOf("\n\tprivate async Task<string?> ResolveModChannelIdAsync", start, StringComparison.Ordinal);
        Assert.True(end > start, "End of IsStreamEffectChannelAsync not found");
        return src.Substring(start, end - start);
    }

    private static string Extract(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Could not find '{startMarker}' in source.");
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"Could not find '{endMarker}' after '{startMarker}' in source.");
        return source[start..end];
    }
}
