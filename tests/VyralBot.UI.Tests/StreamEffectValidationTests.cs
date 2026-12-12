using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services;
using VyralBot.Core.Services.Moderation;
using VyralBot.Core.Services.StreamEffects;
using VyralBot.UI.Services;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #25 reproduction: both Discord stream-effect entry points
/// (<see cref="StreamEffectCommandRouter"/> and <see cref="ModCommandEngine"/>)
/// must validate arguments BEFORE claiming success. Invalid input gets a
/// ❌ usage reply, publishes zero StreamEffectEvents and writes zero audit
/// rows. Tier-denial behaviour is unchanged and is not exercised here
/// (callers hold a sufficient tier).
///
/// Consumer-derived rules (from StreamEffectSubscriber):
///   - streamdeck needs a non-empty action (the subscriber drops an empty
///     one with only a log warning — chat must not be told it triggered).
///   - a flashlights colour, when present, must parse as Hue expects:
///     #RRGGBB (exactly six hex digits after '#').
/// </summary>
public class StreamEffectValidationTests
{
    private const string BotId = "bot-1";
    // Same channel for both harnesses so the byte-identical comparison below
    // compares like with like.
    private const string ChannelId = "555666777";
    private const string ModChannelId = ChannelId;
    private const string AdminSender = "999000";
    private const string ModSender = "222222";

    // ------------------------------------------------------------------
    // Router path ("!streamdeck" / "!flashlights ..." typed directly)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Router_BareStreamDeck_RepliesUsage_WithoutPublishingOrAuditing()
    {
        var t = MakeRouter();
        t.Roles.Store[AdminSender] = "Admin";

        var reply = await t.Router.TryHandleAsync(Ctx("!streamdeck", senderId: AdminSender, username: "boss"));

        Assert.NotNull(reply);
        Assert.Contains("❌", reply);
        Assert.DoesNotContain("triggered", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(t.Bus.Published.OfType<StreamEffectEvent>());
        Assert.Empty(t.Data.ModActions);
    }

    [Theory]
    [InlineData("#ZZZ")]
    [InlineData("#12345")]
    [InlineData("#GGGGGG")]
    [InlineData("#12x")]
    [InlineData("red")]
    public async Task Router_Flashlights_WithInvalidColor_RepliesUsage_WithoutPublishingOrAuditing(string color)
    {
        var t = MakeRouter();
        t.Roles.Store[ModSender] = "Mod";

        var reply = await t.Router.TryHandleAsync(Ctx($"!flashlights {color}", senderId: ModSender, username: "lamps"));

        Assert.NotNull(reply);
        Assert.Contains("❌", reply);
        Assert.DoesNotContain("triggered", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(t.Bus.Published.OfType<StreamEffectEvent>());
        Assert.Empty(t.Data.ModActions);
    }

    // ------------------------------------------------------------------
    // ModCommandEngine path ("!mod streamdeck" / "!mod flashlights ...")
    // ------------------------------------------------------------------

    [Fact]
    public async Task Engine_BareStreamDeck_RepliesUsage_WithoutPublishingOrAuditing()
    {
        var t = MakeEngine();
        t.Roles.Store[AdminSender] = "Admin";

        await t.Engine.HandleMessageAsync(Msg("!mod streamdeck", senderId: AdminSender, username: "boss"));

        var reply = Assert.Single(t.Bot.SentMessages);
        Assert.Contains("❌", reply.Content);
        Assert.DoesNotContain("triggered", reply.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(t.Bus.Published.OfType<StreamEffectEvent>());
        Assert.Empty(t.Data.ModActions);
    }

    [Theory]
    [InlineData("#ZZZ")]
    [InlineData("#12345")]
    [InlineData("#GGGGGG")]
    [InlineData("#12x")]
    [InlineData("red")]
    public async Task Engine_Flashlights_WithInvalidColor_RepliesUsage_WithoutPublishingOrAuditing(string color)
    {
        var t = MakeEngine();
        t.Roles.Store[ModSender] = "Mod";

        await t.Engine.HandleMessageAsync(Msg($"!mod flashlights {color}", senderId: ModSender, username: "lamps"));

        var reply = Assert.Single(t.Bot.SentMessages);
        Assert.Contains("❌", reply.Content);
        Assert.DoesNotContain("triggered", reply.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(t.Bus.Published.OfType<StreamEffectEvent>());
        Assert.Empty(t.Data.ModActions);
    }

    // ------------------------------------------------------------------
    // Audit-before-publish: an audit failure must fire nothing, on either path
    // ------------------------------------------------------------------

    [Fact]
    public async Task Router_AuditFailure_PublishesNothing()
    {
        var t = MakeRouter();
        t.Roles.Store[ModSender] = "Mod";
        t.Data.ThrowOnSaveModAction = true;

        // The router propagates the audit failure (as before the unification).
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => t.Router.TryHandleAsync(Ctx("!flashlights #00FFAA 3", senderId: ModSender, username: "lamps")));

        Assert.Empty(t.Bus.Published.OfType<StreamEffectEvent>());
        Assert.Empty(t.Data.ModActions);
    }

    [Fact]
    public async Task Engine_AuditFailure_PublishesNothing()
    {
        var t = MakeEngine();
        t.Roles.Store[ModSender] = "Mod";
        t.Data.ThrowOnSaveModAction = true;

        await t.Engine.HandleMessageAsync(Msg("!mod flashlights #00FFAA 3", senderId: ModSender, username: "lamps"));

        // The engine surfaces the failure as its generic ❌ reply — and,
        // critically, no effect was published before the audit attempt.
        var reply = Assert.Single(t.Bot.SentMessages);
        Assert.Contains("❌", reply.Content);
        Assert.DoesNotContain("triggered", reply.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(t.Bus.Published.OfType<StreamEffectEvent>());
        Assert.Empty(t.Data.ModActions);
    }

    // ------------------------------------------------------------------
    // Valid input: both entry points produce identical event/reply/audit
    // ------------------------------------------------------------------

    [Fact]
    public async Task ValidFlashlights_ProduceIdenticalEventReplyAndAudit_OnBothPaths()
    {
        var router = MakeRouter();
        router.Roles.Store[ModSender] = "Mod";
        var routerReply = await router.Router.TryHandleAsync(
            Ctx("!flashlights #00FFAA 7", senderId: ModSender, username: "lamps"));

        var engine = MakeEngine();
        engine.Roles.Store[ModSender] = "Mod";
        await engine.Engine.HandleMessageAsync(
            Msg("!mod flashlights #00FFAA 7", senderId: ModSender, username: "lamps"));
        var engineReply = Assert.Single(engine.Bot.SentMessages).Content;

        Assert.Equal(routerReply, engineReply);

        var routerEvt = Assert.Single(router.Bus.Published.OfType<StreamEffectEvent>());
        var engineEvt = Assert.Single(engine.Bus.Published.OfType<StreamEffectEvent>());
        Assert.Equal(routerEvt.Source, engineEvt.Source);
        Assert.Equal(routerEvt.EffectType, engineEvt.EffectType);
        Assert.Equal(routerEvt.Payload, engineEvt.Payload);
        Assert.Equal(routerEvt.RequestedBy, engineEvt.RequestedBy);
        Assert.Equal(routerEvt.ChannelId, engineEvt.ChannelId);

        var routerAudit = Assert.Single(router.Data.ModActions);
        var engineAudit = Assert.Single(engine.Data.ModActions);
        Assert.Equal("streamfx:flashlights", engineAudit.Action);
        Assert.Equal(routerAudit.Action, engineAudit.Action);
        Assert.Equal(routerAudit.ModUsername, engineAudit.ModUsername);
        Assert.Equal(routerAudit.ModUserId, engineAudit.ModUserId);
        Assert.Equal(routerAudit.TargetUsername, engineAudit.TargetUsername);
        Assert.Equal(routerAudit.TargetUserId, engineAudit.TargetUserId);
        Assert.Equal(routerAudit.Details, engineAudit.Details);
    }

    // ------------------------------------------------------------------
    // helpers (shared fakes live in ModCommandEngineTests.cs)
    // ------------------------------------------------------------------

    private static StreamEffectCommandContext Ctx(
        string message, string senderId = AdminSender, string username = "boss")
        => new(BotId, GuildId: null, ChannelId, senderId, username, message);

    private static ModChannelMessage Msg(
        string message, string senderId = AdminSender, string username = "boss")
        => new(ModChannelId, senderId, username, message, BotId);

    private sealed class RouterHarness
    {
        public FakeDataService Data { get; } = new();
        public FakeModRoleService Roles { get; } = new();
        public RecordingEventBus Bus { get; } = new();
        public StreamEffectCommandRouter Router { get; }

        public RouterHarness()
        {
            Router = new StreamEffectCommandRouter(new ModTierResolver(Roles, bot: null), Bus, Data);
        }
    }

    private static RouterHarness MakeRouter() => new();

    private sealed class EngineHarness
    {
        public FakeDataService Data { get; } = new();
        public FakeModRoleService Roles { get; } = new();
        public FakeDiscordBot Bot { get; } = new();
        public RecordingEventBus Bus { get; } = new();
        public ModCommandEngine Engine { get; }

        public EngineHarness()
        {
            var giveaways = new GiveawayService(
                Data, Bus, new FakeLinkedAccounts(), new FakeViewerStatus(),
                NullLogger<GiveawayService>.Instance);
            var polls = new PollService(Data, NullLogger<PollService>.Instance);
            Engine = new ModCommandEngine(
                Roles, new ModTierResolver(Roles, Bot), Data, new FakeCurrencyService(),
                giveaways, polls, Bus, NullLogger<ModCommandEngine>.Instance)
            {
                ModChannelIdProvider = () => Task.FromResult<string?>(ModChannelId),
                BotResolver = _ => Bot,
            };
        }
    }

    private static EngineHarness MakeEngine() => new();
}
