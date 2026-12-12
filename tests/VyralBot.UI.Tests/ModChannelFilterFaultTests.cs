using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services;
using VyralBot.Core.Services.Channels;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Moderation;
using VyralBot.Data.Entities;
using VyralBot.UI.Services;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #144 (follow-ups from PR #142 review):
/// 1. Fault-path channel gating: during a mod-channel resolution outage the
///    App subscriber filter (App.xaml.cs) currently forwards EVERY channel to
///    the engine (relying on the engine backstop to execute nothing). Tighten
///    so ordinary chatter is dropped at the filter during an outage, while
///    !mod/streamfx attempts are forwarded fault-flagged: the engine then
///    answers !mod attempts with the generic failure reply (plain verbs
///    get no engine reply — issue #168, see point 2 below), executes
///    nothing, and no fault escapes unhandled.
/// 2. Wrap AcceptsCommandsAsync faults in the App subscriber filter so a
///    throwing connected-channel service cannot fault the filter path:
///    fail closed for command attempts (fault-flagged forward, generic reply
///    for !mod attempts, no execution), pass-through for ordinary messages.
///    (Since issue #168 the engine fault reply is !mod-only — plain
///    stream-effect verbs are router-owned and pin silence here;
///    StreamEffectSingleReplyTests covers the composed subscribers.)
///
/// Pre-fix this file fails: ModChannelFilter does not exist, the App filter
/// calls AcceptsCommandsAsync unwrapped (a throw faults the subscriber), and
/// during a resolution outage it forwards all channels unconditionally.
/// #117 single-resolve threading and #79 resolution precedence (inside the
/// provider delegate) must be preserved: exactly one provider call per message.
/// </summary>
public class ModChannelFilterFaultTests
{
    private const string ModChannelId = "111222333";
    private const string OtherChannelId = "444555666";
    private const string BotId = "bot-1";
    private const string AdminSender = "999000";
    private const string AdminName = "boss";

    // ------------------------------------------------------------------
    // 1. Resolution outage (provider throws)
    // ------------------------------------------------------------------

    [Fact]
    public async Task ProviderThrows_ModAttempt_ForwardedFaulted_EngineRepliesGeneric_NoExecution_NoThrow()
    {
        var t = MakeEngine(_ => throw new InvalidOperationException("SQLite busy (test)"));
        t.Roles.Store[AdminSender] = "Admin";
        var handlerCalls = 0;

        // Must not throw; the !mod attempt gets the generic failure reply.
        await RunFilterAsync(t, "hello", "!mod kick @spammer", c => handlerCalls++);

        Assert.Equal(1, handlerCalls);
        var reply = Assert.Single(t.Bot.SentMessages);
        Assert.Equal("hello", reply.ChannelId);
        Assert.Contains("Something went wrong", reply.Content);
        Assert.Empty(t.Data.ModActions);
    }

    [Fact]
    public async Task ProviderThrows_OrdinaryChatter_DroppedAtFilter_HandlerNotInvoked()
    {
        var t = MakeEngine(_ => throw new InvalidOperationException("SQLite busy (test)"));
        var handlerCalls = 0;

        await RunFilterAsync(t, "hello", "hello everyone, nice stream", c => handlerCalls++);

        // Tightened: ordinary chatter is dropped at the filter during an
        // outage instead of being forwarded to the engine.
        Assert.Equal(0, handlerCalls);
        Assert.Empty(t.Bot.SentMessages);
        Assert.Empty(t.Data.ModActions);
    }

    [Fact]
    public async Task ProviderThrows_StreamFxAttempt_ForwardedFaulted_EngineStaysSilent_NoExecution()
    {
        // Issue #168: plain stream-effect verbs are owned by the router
        // subscriber, not the engine. The filter still forwards the attempt
        // fault-flagged (#144 fail-closed: no execution, no throw), but the
        // engine must NOT add its generic fault reply — under a partial
        // outage the router's independent gate can succeed and reply
        // "triggered", and the two replies must be mutually exclusive.
        // StreamEffectSingleReplyTests pins the composed both-subscribers
        // behaviour; here only the engine half is exercised.
        var t = MakeEngine(_ => throw new InvalidOperationException("SQLite busy (test)"));
        t.Roles.Store[AdminSender] = "Admin";
        var handlerCalls = 0;

        await RunFilterAsync(t, "hello", "!flashlights #00FFAA 7", c => handlerCalls++);

        Assert.Equal(1, handlerCalls);
        Assert.Empty(t.Bot.SentMessages);
        Assert.Empty(t.Data.ModActions);
    }

    [Fact]
    public async Task ProviderThrows_NonAttempts_DroppedAtFilter()
    {
        // Boundary precision: "!moderator ..." is not a !mod attempt and a
        // mid-sentence verb mention is not a streamfx attempt.
        Assert.False(ModChannelFilter.IsCommandAttempt("!moderator hello"));
        Assert.False(ModChannelFilter.IsCommandAttempt("hey !flashlights wow"));
        Assert.False(ModChannelFilter.IsCommandAttempt("ordinary chatter"));
        Assert.True(ModChannelFilter.IsCommandAttempt("!mod"));
        Assert.True(ModChannelFilter.IsCommandAttempt("!mod kick @x"));
        Assert.True(ModChannelFilter.IsCommandAttempt("!flashlights #fff"));
        Assert.True(ModChannelFilter.IsCommandAttempt("!mod flashlights #fff"));

        var t = MakeEngine(_ => throw new InvalidOperationException("SQLite busy (test)"));
        var handlerCalls = 0;
        await RunFilterAsync(t, "hello", "!moderator hello", c => handlerCalls++);
        await RunFilterAsync(t, "hello", "hey !flashlights wow", c => handlerCalls++);

        Assert.Equal(0, handlerCalls);
        Assert.Empty(t.Bot.SentMessages);
    }

    // ------------------------------------------------------------------
    // 2. AcceptsCommandsAsync faults (throwing connected-channel service)
    // ------------------------------------------------------------------

    [Fact]
    public async Task ThrowingConnectedChannels_ModAttempt_FailClosed_EngineRepliesGeneric_NoThrow()
    {
        var t = MakeEngine(_ => Task.FromResult<string?>(ModChannelId));
        t.Roles.Store[AdminSender] = "Admin";
        var handlerCalls = 0;

        // Must not throw out of the filter; !mod attempt fails closed with
        // the generic reply and executes nothing.
        await RunFilterAsync(t, OtherChannelId, "!mod kick @spammer", c => handlerCalls++,
            new ThrowingConnectedChannelService());

        Assert.Equal(1, handlerCalls);
        var reply = Assert.Single(t.Bot.SentMessages);
        Assert.Equal(OtherChannelId, reply.ChannelId);
        Assert.Contains("Something went wrong", reply.Content);
        Assert.Empty(t.Data.ModActions);
    }

    [Fact]
    public async Task ThrowingConnectedChannels_StreamFxAttempt_FailClosed_NoThrow()
    {
        // Issue #168 (see ProviderThrows_StreamFxAttempt above): forwarded
        // fault-flagged and executed nothing, but no engine fault reply for
        // a plain verb — the router subscriber owns that reply surface.
        var t = MakeEngine(_ => Task.FromResult<string?>(ModChannelId));
        var handlerCalls = 0;

        await RunFilterAsync(t, OtherChannelId, "!lightsoff", c => handlerCalls++,
            new ThrowingConnectedChannelService());

        Assert.Equal(1, handlerCalls);
        Assert.Empty(t.Bot.SentMessages);
        Assert.Empty(t.Data.ModActions);
    }

    [Fact]
    public async Task ThrowingConnectedChannels_Ordinary_PassThrough_NoThrow()
    {
        var t = MakeEngine(_ => Task.FromResult<string?>(ModChannelId));
        var handlerCalls = 0;

        // Ordinary messages pass through (forwarded normally; the engine
        // drops them because the channel is not the mod channel) and the
        // throwing service must not fault the filter.
        await RunFilterAsync(t, OtherChannelId, "just chatting", c => handlerCalls++,
            new ThrowingConnectedChannelService());

        Assert.Equal(1, handlerCalls);
        Assert.Empty(t.Bot.SentMessages);
        Assert.Empty(t.Data.ModActions);
    }

    // ------------------------------------------------------------------
    // Normal paths preserved (#117 single-resolve, forwarding rules)
    // ------------------------------------------------------------------

    [Fact]
    public async Task NormalPaths_ModChannelForwards_NonModGatedByAccepts_ProviderCalledOncePerMessage()
    {
        var providerCalls = 0;
        var decision1 = await ModChannelFilter.DecideAsync(
            "!mod", ModChannelId, BotId,
            _ => { providerCalls++; return Task.FromResult<string?>(ModChannelId); },
            new StubConnectedChannelService(accepts: false));
        Assert.Equal(ModChannelFilterDecisionKind.Forward, decision1.Kind);
        Assert.Equal(ModChannelId, decision1.ResolvedModChannelId);
        Assert.True(decision1.HasResolvedModChannelId);
        Assert.False(decision1.ModChannelResolutionFaulted);
        Assert.Equal(1, providerCalls);

        // Non-mod channel + AcceptsCommandsAsync false => drop at filter.
        var decision2 = await ModChannelFilter.DecideAsync(
            "!mod", OtherChannelId, BotId,
            _ => { providerCalls++; return Task.FromResult<string?>(ModChannelId); },
            new StubConnectedChannelService(accepts: false));
        Assert.Equal(ModChannelFilterDecisionKind.Drop, decision2.Kind);
        Assert.Equal(2, providerCalls);

        // Non-mod channel + AcceptsCommandsAsync true => forward threaded.
        var decision3 = await ModChannelFilter.DecideAsync(
            "whatever", OtherChannelId, BotId,
            _ => { providerCalls++; return Task.FromResult<string?>(ModChannelId); },
            new StubConnectedChannelService(accepts: true));
        Assert.Equal(ModChannelFilterDecisionKind.Forward, decision3.Kind);
        Assert.Equal(3, providerCalls);
    }

    [Fact]
    public void AppFilter_DelegatesToModChannelFilter_NoUnwrappedAcceptsCall()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        var appSource = File.ReadAllText(Path.Combine(
            root, "VyralBot/src/VyralBot.UI/App.xaml.cs"));

        Assert.Contains("ModChannelFilter.DecideAsync", appSource);
        // The filter lambda must not call AcceptsCommandsAsync directly
        // (unwrapped) any more — the helper wraps it.
        Assert.DoesNotContain("modChannels.AcceptsCommandsAsync", appSource);
    }

    // ------------------------------------------------------------------
    // Harness: faithful App-filter simulation over the real helper + engine.
    // ------------------------------------------------------------------

    private static async Task RunFilterAsync(
        Harness t, string channelId, string message, Action<int> onHandler,
        IConnectedChannelService? connectedChannels = null)
    {
        connectedChannels ??= new StubConnectedChannelService(accepts: true);
        var decision = await ModChannelFilter.DecideAsync(
            message, channelId, BotId,
            t.Engine.ModChannelIdProvider, connectedChannels).ConfigureAwait(false);
        if (decision.Kind == ModChannelFilterDecisionKind.Drop)
        {
            return;
        }

        onHandler(1);
        await t.Engine.HandleMessageAsync(new ModChannelMessage(
            channelId, AdminSender, AdminName, message, BotId)
        {
            ResolvedModChannelId = decision.ResolvedModChannelId,
            HasResolvedModChannelId = decision.HasResolvedModChannelId,
            ModChannelResolutionFaulted = decision.ModChannelResolutionFaulted
        }).ConfigureAwait(false);
    }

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

    private sealed class StubConnectedChannelService : IConnectedChannelService
    {
        private readonly bool _accepts;
        public StubConnectedChannelService(bool accepts) => _accepts = accepts;
        public Task<bool> AcceptsCommandsAsync(string botId, string channelId) => Task.FromResult(_accepts);
        public Task<bool> AcceptsStreamEffectCommandsAsync(string botId, string channelId) => Task.FromResult(false);
        public Task<List<ConnectedChannel>> GetChannelsAsync(string botId) => throw new NotImplementedException();
        public Task<ConnectedChannel> UpsertAsync(ConnectedChannel channel) => throw new NotImplementedException();
        public Task DeleteAsync(string botId, string channelId) => throw new NotImplementedException();
        public Task<bool> IsMonitoredAsync(string botId, string channelId) => throw new NotImplementedException();
        public Task<IReadOnlyList<ConnectedChannel>> GetByPurposeAsync(string botId, string purpose) => throw new NotImplementedException();
    }

    private sealed class ThrowingConnectedChannelService : IConnectedChannelService
    {
        public Task<bool> AcceptsCommandsAsync(string botId, string channelId)
            => throw new InvalidOperationException("connected channels store down (test)");
        public Task<bool> AcceptsStreamEffectCommandsAsync(string botId, string channelId)
            => throw new InvalidOperationException("connected channels store down (test)");
        public Task<List<ConnectedChannel>> GetChannelsAsync(string botId) => throw new NotImplementedException();
        public Task<ConnectedChannel> UpsertAsync(ConnectedChannel channel) => throw new NotImplementedException();
        public Task DeleteAsync(string botId, string channelId) => throw new NotImplementedException();
        public Task<bool> IsMonitoredAsync(string botId, string channelId) => throw new NotImplementedException();
        public Task<IReadOnlyList<ConnectedChannel>> GetByPurposeAsync(string botId, string purpose) => throw new NotImplementedException();
    }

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
