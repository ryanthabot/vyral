using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services;
using VyralBot.Core.Services.Channels;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Moderation;
using VyralBot.Core.Services.StreamEffects;
using VyralBot.Data.Entities;
using VyralBot.UI.Services;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #168 (held follow-up from PR #163 review): a plain stream-effect
/// verb ("!flashlights …", not "!mod flashlights …") must get exactly ONE
/// reply even across a transient partial resolution outage.
///
/// Production has two independent subscribers for the same Discord chat
/// message, each resolving gating on its own:
///   1. ChatViewModel.TryHandleStreamEffectCommandAsync — gates via
///      IsStreamEffectChannelAsync (AcceptsStreamEffectCommandsAsync OR its
///      own ResolveModChannelIdAsync), then StreamEffectCommandRouter
///      replies (✨ triggered / tier denial / usage) via SendDiscordReplyAsync.
///   2. The App subscriber filter (ModChannelFilter, #144) forwards to
///      ModCommandEngine; on a fault-flagged forward the engine's fault path
///      ALSO replied to plain verbs ("Something went wrong…") because
///      ReplyModChannelResolutionFaultAsync matched TryMatchVerb (#163).
///      Fix (#168): that fault reply is now !mod-only — plain verbs are
///      router-owned, so the engine stays silent for them on the fault path
///      (while still executing nothing) and the two replies are mutually
///      exclusive by ownership, in either subscriber order.
///
/// Under a partial outage the two resolutions can disagree (one succeeds,
/// the other faults — SQLite busy is transient between calls, and the
/// EventBus runs the subscribers concurrently so either order can happen).
/// These tests compose both subscribers faithfully over one capturing bot,
/// with the shared provider failing between the router's resolution and the
/// filter's resolution, and pin exactly one reply in total. #144 fail-closed
/// semantics (no execution on the fault path, ordinary chatter dropped)
/// and the "!mod" ownership of the engine fault reply are preserved.
/// </summary>
public class StreamEffectSingleReplyTests
{
    private const string ModChannelId = "111222333";
    private const string OtherChannelId = "444555666";
    private const string BotId = "bot-1";
    private const string AdminSender = "999000";
    private const string AdminName = "boss";

    [Fact]
    public async Task ProviderFailsBetweenRouterAndFilterResolution_PlainVerb_ExactlyOneReply()
    {
        // Transient outage between the two independent resolutions: the
        // router-side resolution (ChatViewModel.ResolveModChannelIdAsync)
        // succeeds, the filter-side resolution (same underlying provider leg
        // in DecideAsync) faults on its next call.
        var providerCalls = 0;
        // Per-bot provider signature (#157): the origin bot id is threaded
        // through both resolutions; the outage transition is what differs.
        Func<string?, Task<string?>> provider = _ =>
        {
            providerCalls++;
            return providerCalls == 1
                ? Task.FromResult<string?>(ModChannelId)
                : throw new InvalidOperationException("SQLite busy (test)");
        };
        var t = MakeHarness(provider);
        t.Roles.Store[AdminSender] = "Admin";

        // Subscriber 1 — ChatViewModel/router path (runs first in this
        // interleaving; EventBus dispatch order is not guaranteed).
        await RunRouterSubscriberAsync(t, ModChannelId, "!flashlights #00FFAA 7",
            isStreamEffectChannel: async () =>
            {
                // ChatViewModel.IsStreamEffectChannelAsync mod-channel leg:
                // ResolveModChannelIdAsync swallows faults to null.
                string? resolved;
                try { resolved = await provider(BotId); }
                catch { resolved = null; }
                return string.Equals(ModChannelId, resolved, StringComparison.OrdinalIgnoreCase);
            });

        // Subscriber 2 — App filter + ModCommandEngine path.
        await RunFilterAndEngineAsync(t, ModChannelId, "!flashlights #00FFAA 7",
            new StubConnectedChannelService(acceptsCommands: true));

        // Exactly one reply, and it is the router's: its gate resolved
        // healthy, so the effect fired and no engine fault reply joins it.
        var reply = AssertSingleReply(t);
        Assert.Contains("✨", reply.Content);
        Assert.Contains("flashlights", reply.Content);
    }

    [Fact]
    public async Task AcceptsCommandsFaultsInFilter_ButStreamEffectGateSucceeds_PlainVerb_ExactlyOneReply()
    {
        // Partial outage, other leg: mod-channel resolution is healthy and
        // the router's stream-effect gate succeeds, but AcceptsCommandsAsync
        // faults in the filter, so the engine is forwarded fault-flagged.
        var t = MakeHarness(_ => Task.FromResult<string?>(ModChannelId));
        t.Roles.Store[AdminSender] = "Admin";

        await RunRouterSubscriberAsync(t, OtherChannelId, "!lightsoff",
            isStreamEffectChannel: () => Task.FromResult(true));

        await RunFilterAndEngineAsync(t, OtherChannelId, "!lightsoff",
            new StubConnectedChannelService(
                acceptsCommands: () => throw new InvalidOperationException("connected channels store down (test)")));

        var reply = AssertSingleReply(t);
        Assert.Contains("✨", reply.Content);
        Assert.Contains("lightsoff", reply.Content);
    }

    [Fact]
    public async Task ModPrefixedVerb_ProviderThrows_ExactlyOneFaultReply_NoExecution()
    {
        // Control / ownership pin (passes before and must pass after the
        // fix): "!mod flashlights" belongs to the engine alone — the router
        // falls through (first token "mod") and the fault path replies once,
        // executing nothing (#144 fail-closed).
        var t = MakeHarness(_ => throw new InvalidOperationException("SQLite busy (test)"));
        t.Roles.Store[AdminSender] = "Admin";

        await RunRouterSubscriberAsync(t, ModChannelId, "!mod flashlights #00FFAA 7",
            isStreamEffectChannel: () => Task.FromResult(true)).ConfigureAwait(false);
        await RunFilterAndEngineAsync(t, ModChannelId, "!mod flashlights #00FFAA 7",
            new StubConnectedChannelService(acceptsCommands: true)).ConfigureAwait(false);

        var reply = Assert.Single(t.Bot.SentMessages);
        Assert.Contains("Something went wrong", reply.Content);
        Assert.Empty(t.Bus.Published);
        Assert.Empty(t.Data.ModActions);
    }

    // ----------------------------------------------------------------------
    // Production near-faithful subscriber simulations (see class doc).
    // ----------------------------------------------------------------------

    /// <summary>
    /// ChatViewModel.TryHandleStreamEffectCommandAsync: when the channel gate
    /// passes, a non-null router reply is sent through the Discord reply
    /// path (here: captured on the same bot the engine replies through, so
    /// the test counts every reply a viewer would see in the channel).
    /// </summary>
    private static async Task RunRouterSubscriberAsync(
        Harness t, string channelId, string message, Func<Task<bool>> isStreamEffectChannel)
    {
        if (!await isStreamEffectChannel().ConfigureAwait(false))
        {
            return;
        }

        var reply = await t.Router.TryHandleAsync(new StreamEffectCommandContext(
            BotId, GuildId: null, channelId, AdminSender, AdminName, message)).ConfigureAwait(false);
        if (reply != null)
        {
            t.Bot.SentMessages.Add((channelId, reply));
        }
    }

    /// <summary>
    /// App.xaml.cs subscriber filter + engine (same composition as
    /// ModChannelFilterFaultTests.RunFilterAsync).
    /// </summary>
    private static async Task RunFilterAndEngineAsync(
        Harness t, string channelId, string message, IConnectedChannelService connectedChannels)
    {
        var decision = await ModChannelFilter.DecideAsync(
            message, channelId, BotId, t.Engine.ModChannelIdProvider, connectedChannels).ConfigureAwait(false);
        if (decision.Kind == ModChannelFilterDecisionKind.Drop)
        {
            return;
        }

        await t.Engine.HandleMessageAsync(new ModChannelMessage(
            channelId, AdminSender, AdminName, message, BotId)
        {
            ResolvedModChannelId = decision.ResolvedModChannelId,
            HasResolvedModChannelId = decision.HasResolvedModChannelId,
            ModChannelResolutionFaulted = decision.ModChannelResolutionFaulted
        }).ConfigureAwait(false);
    }

    private static (string ChannelId, string Content) AssertSingleReply(Harness t)
    {
        Assert.True(
            t.Bot.SentMessages.Count == 1,
            $"Expected exactly one reply for a plain stream-effect verb across the outage transition, " +
            $"but got {t.Bot.SentMessages.Count}: " +
            string.Join(" | ", t.Bot.SentMessages.ConvertAll(m => $"[{m.ChannelId}] {m.Content}")));
        return t.Bot.SentMessages[0];
    }

    private sealed class Harness
    {
        public Harness(Func<string?, Task<string?>> modChannelProvider)
        {
            Data = new FakeDataService();
            Roles = new FakeModRoleService();
            Bot = new FakeDiscordBot();
            Bus = new RecordingEventBus();
            var giveaways = new GiveawayService(
                Data, Bus, new FakeLinkedAccounts(), new FakeViewerStatus(),
                NullLogger<GiveawayService>.Instance);
            var polls = new PollService(Data, NullLogger<PollService>.Instance);
            Engine = new ModCommandEngine(
                Roles, new ModTierResolver(Roles, Bot), Data, new FakeCurrencyService(),
                giveaways, polls, Bus, NullLogger<ModCommandEngine>.Instance)
            {
                ModChannelIdProvider = modChannelProvider,
                BotResolver = _ => Bot,
            };
            Router = new StreamEffectCommandRouter(new ModTierResolver(Roles, bot: null), Bus, Data);
        }

        public FakeDataService Data { get; }
        public FakeModRoleService Roles { get; }
        public FakeDiscordBot Bot { get; }
        public RecordingEventBus Bus { get; }
        public ModCommandEngine Engine { get; }
        public StreamEffectCommandRouter Router { get; }
    }

    private static Harness MakeHarness(Func<string?, Task<string?>> modChannelProvider) => new(modChannelProvider);

    private sealed class StubConnectedChannelService : IConnectedChannelService
    {
        private readonly Func<bool> _acceptsCommands;

        public StubConnectedChannelService(bool acceptsCommands)
            : this(() => acceptsCommands)
        {
        }

        public StubConnectedChannelService(Func<bool> acceptsCommands) => _acceptsCommands = acceptsCommands;

        public Task<bool> AcceptsCommandsAsync(string botId, string channelId) => Task.FromResult(_acceptsCommands());
        public Task<bool> AcceptsStreamEffectCommandsAsync(string botId, string channelId) => Task.FromResult(true);
        public Task<System.Collections.Generic.List<ConnectedChannel>> GetChannelsAsync(string botId) => throw new NotImplementedException();
        public Task<ConnectedChannel> UpsertAsync(ConnectedChannel channel) => throw new NotImplementedException();
        public Task DeleteAsync(string botId, string channelId) => throw new NotImplementedException();
        public Task<bool> IsMonitoredAsync(string botId, string channelId) => throw new NotImplementedException();
        public Task<System.Collections.Generic.IReadOnlyList<ConnectedChannel>> GetByPurposeAsync(string botId, string purpose) => throw new NotImplementedException();
    }
}
