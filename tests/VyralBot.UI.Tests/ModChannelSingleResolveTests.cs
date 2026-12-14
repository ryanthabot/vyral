using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Moderation;
using VyralBot.UI.Services;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #117 regression guard: Discord mod-channel resolution must run
/// once per message, not twice (App subscriber filter in App.xaml.cs, then
/// ModCommandEngine), and a provider fault must surface as an engine
/// reply-path failure, never unhandled.
///
/// Pre-fix this file failed behaviourally: the counting provider was
/// invoked twice for one forwarded message, and a throwing provider
/// propagated straight out of <c>HandleMessageAsync</c> with no reply.
/// The fix threads the filter's resolution onto
/// <see cref="ModChannelMessage.ResolvedModChannelId"/> (with
/// <see cref="ModChannelMessage.HasResolvedModChannelId"/> distinguishing
/// "supplied, possibly null" from "not supplied"); direct callers without
/// a threaded value still resolve via the provider exactly once per
/// message, so there is no cache and a config/bot change is picked up by
/// the very next message. Resolution precedence itself
/// (<c>ModCommandEngine.ResolveModChannelIdAsync</c>) is unchanged and is
/// pinned by ModChannelIdProviderAsyncTests.
/// </summary>
public class ModChannelSingleResolveTests
{
    private const string ModChannelId = "111222333";
    private const string BotId = "bot-1";
    private const string AdminSender = "999000";
    private const string AdminName = "boss";

    [Fact]
    public async Task ProviderFault_SurfacesAsEngineReply_NotUnhandled()
    {
        var t = MakeEngine(_ => throw new InvalidOperationException("SQLite busy (test)"));
        t.Roles.Store[AdminSender] = "Admin";

        // Must not throw; the fault must surface through the reply path.
        await t.Engine.HandleMessageAsync(Msg("!mod kick @spammer"));

        var reply = Assert.Single(t.Bot.SentMessages);
        Assert.Equal(ModChannelId, reply.ChannelId);
        Assert.Contains("Something went wrong", reply.Content);
        Assert.Empty(t.Data.ModActions);
    }

    [Fact]
    public async Task FilterThenEngine_ResolvesModChannel_OncePerMessage()
    {
        var providerCalls = 0;
        var t = MakeEngine(_ =>
        {
            providerCalls++;
            return Task.FromResult<string?>(ModChannelId);
        });
        t.Roles.Store[AdminSender] = "Admin";

        // Faithful simulation of the App.xaml.cs subscriber filter: resolve
        // once to decide forwarding, thread the resolved value onto the
        // forwarded ModChannelMessage, engine handles it without resolving
        // again.
        async Task FilterAsync(ModChannelMessage e)
        {
            // Per origin bot (issue #126): the filter resolves for e.BotId.
            var modChannelId = await t.Engine.ModChannelIdProvider!(e.BotId).ConfigureAwait(false);
            var isModChannel = !string.IsNullOrWhiteSpace(e.ChannelId) &&
                string.Equals(e.ChannelId.Trim(), modChannelId?.Trim(), StringComparison.OrdinalIgnoreCase);
            if (!isModChannel)
            {
                return;
            }

            await t.Engine.HandleMessageAsync(
                new ModChannelMessage(e.ChannelId, e.SenderUserId, e.Username, e.Message, e.BotId)
                {
                    GuildId = e.GuildId,
                    ResolvedModChannelId = modChannelId,
                    HasResolvedModChannelId = true,
                    ModChannelResolutionFaulted = false
                })
                .ConfigureAwait(false);
        }

        await FilterAsync(Msg("!mod"));

        // The command was handled (usage reply in the mod channel)...
        Assert.Contains("Usage", Assert.Single(t.Bot.SentMessages).Content);
        // ...but resolving the channel must have hit storage only once.
        Assert.Equal(1, providerCalls);
    }

    [Fact]
    public async Task ThreadedNullResolution_IsAuthoritative_EngineDoesNotReResolve()
    {
        // The filter resolved "no mod channel" (null) but forwarded via the
        // AcceptsCommands path. That null is authoritative: the engine must
        // stay inert and must not call the provider again (a second call
        // could even observe a config changed mid-message).
        var providerCalls = 0;
        var t = MakeEngine(_ =>
        {
            providerCalls++;
            return Task.FromResult<string?>(ModChannelId);
        });
        t.Roles.Store[AdminSender] = "Admin";

        await t.Engine.HandleMessageAsync(new ModChannelMessage(
            ModChannelId, AdminSender, AdminName, "!mod kick @spammer", BotId)
        {
            ResolvedModChannelId = null,
            HasResolvedModChannelId = true
        });

        Assert.Equal(0, providerCalls);
        Assert.Empty(t.Bot.SentMessages);
        Assert.Empty(t.Data.ModActions);
    }

    [Fact]
    public async Task ThreadedFault_SurfacesAsEngineReply_WithoutCallingProvider()
    {
        var providerCalls = 0;
        var t = MakeEngine(_ =>
        {
            providerCalls++;
            return Task.FromResult<string?>(ModChannelId);
        });
        t.Roles.Store[AdminSender] = "Admin";

        await t.Engine.HandleMessageAsync(new ModChannelMessage(
            ModChannelId, AdminSender, AdminName, "!mod kick @spammer", BotId)
        {
            HasResolvedModChannelId = false,
            ModChannelResolutionFaulted = true
        });

        Assert.Equal(0, providerCalls);
        var reply = Assert.Single(t.Bot.SentMessages);
        Assert.Equal(ModChannelId, reply.ChannelId);
        Assert.Contains("Something went wrong", reply.Content);
        Assert.Empty(t.Data.ModActions);
    }

    [Fact]
    public async Task ThreadedFault_OnOrdinaryChatter_SendsNoReply()
    {
        // A resolution outage must not spam ordinary chat with error replies:
        // only actual !mod attempts get the fault reply.
        var t = MakeEngine(_ => Task.FromResult<string?>(ModChannelId));

        await t.Engine.HandleMessageAsync(new ModChannelMessage(
            ModChannelId, AdminSender, AdminName, "hello everyone", BotId)
        {
            ModChannelResolutionFaulted = true
        });

        Assert.Empty(t.Bot.SentMessages);
    }

    [Fact]
    public async Task Resolution_IsPerMessage_NoStaleCache_AfterConfigChange()
    {
        // No caching by design (threaded single-resolve): a config change is
        // picked up by the very next message. The provider is consulted once
        // per (unthreaded) message and the new value wins immediately.
        string? current = ModChannelId;
        var providerCalls = 0;
        var t = MakeEngine(_ =>
        {
            providerCalls++;
            return Task.FromResult<string?>(current);
        });
        t.Roles.Store[AdminSender] = "Admin";

        await t.Engine.HandleMessageAsync(Msg("!mod"));
        Assert.Contains("Usage", Assert.Single(t.Bot.SentMessages).Content);

        // Config moves the mod channel; the old channel is inert at once and
        // the new one carries commands — no stale cached value survives.
        current = "999888777";
        await t.Engine.HandleMessageAsync(Msg("!mod"));
        await t.Engine.HandleMessageAsync(Msg("!mod", channel: "999888777"));

        Assert.Equal(2, t.Bot.SentMessages.Count);
        Assert.Equal("999888777", t.Bot.SentMessages[1].ChannelId);
        Assert.Equal(3, providerCalls);
    }

    [Fact]
    public void AppFilter_ThreadsResolvedChannel_IntoEngineMessage()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);

        var appSource = File.ReadAllText(Path.Combine(
            root, "VyralBot/src/VyralBot.UI/App.xaml.cs"));
        var engineSource = File.ReadAllText(Path.Combine(
            root, "VyralBot/src/VyralBot.Core/Services/Moderation/ModCommandEngine.cs"));

        Assert.Contains("ResolvedModChannelId", appSource);
        Assert.Contains("HasResolvedModChannelId", engineSource);
    }

    private static ModChannelMessage Msg(string message, string? channel = ModChannelId)
        => new(channel, AdminSender, AdminName, message, BotId);

    private sealed class Harness
    {
        public Harness(Func<string?, Task<string?>> modChannel)
        {
            Data = new FakeDataService();
            Currency = new FakeCurrencyService();
            Roles = new FakeModRoleService();
            Bot = new FakeDiscordBot();
            Bus = new EventBus(NullLogger<EventBus>.Instance);
            var giveaways = new GiveawayService(
                Data, Bus, new FakeLinkedAccounts(), new FakeViewerStatus(),
                NullLogger<GiveawayService>.Instance);
            var polls = new PollService(Data, NullLogger<PollService>.Instance);
            Engine = new ModCommandEngine(
                Roles, new ModTierResolver(Roles, Bot), Data, Currency, giveaways, polls, Bus,
                NullLogger<ModCommandEngine>.Instance)
            {
                ModChannelIdProvider = modChannel,
                BotResolver = _ => Bot,
            };
        }

        public FakeDataService Data { get; }
        public FakeCurrencyService Currency { get; }
        public FakeModRoleService Roles { get; }
        public FakeDiscordBot Bot { get; }
        public IEventBus Bus { get; }
        public ModCommandEngine Engine { get; }
    }

    private static Harness MakeEngine(Func<string?, Task<string?>> modChannel) => new(modChannel);

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 12 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, "VyralBot/src/VyralBot.UI/App.xaml.cs");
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
