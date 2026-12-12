using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.Channels;
using VyralBot.Core.Services.Moderation;
using VyralBot.Data;
using VyralBot.Data.Entities;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #94: Discord streamfx ("!flashlights" / "!lightson" / "!lightsoff" /
/// "!streamdeck") channel gating is weaker than the "Discord mod channels only"
/// reply/help text claims.
///
/// Current bug (verified in ChatViewModel + ConnectedChannelService):
///  - IsStreamEffectChannelAsync passes when the connected-channel service is
///    null OR AcceptsCommandsAsync passes, and AcceptsCommandsAsync returns
///    true for EVERY channel when zero channels are configured (legacy rule).
///    So on a default install a Mod+ can run streamfx in any guild channel.
///  - Its mod-channel fallback resolves only the Primary bot's mod channel,
///    so a non-primary bot's mod channel is never matched.
///  - (!mod path in ModCommandEngine IS mod-channel-only — inconsistent.)
///
/// Acceptance pinned here:
///  - unconfigured => deny streamfx (strict check, no legacy allow-all, and
///    no allow when the connected-channel service is null)
///  - configured Mod/Admin-tagged channel OR configured mod channel => allow
///  - the mod channel is resolved for the ORIGIN bot, so a non-primary bot's
///    mod channel allows streamfx from that bot
///  - tier gating unchanged (ModTiers is not touched by this change)
/// ChatViewModel is a huge WPF view model that cannot be instantiated in a
/// unit test, so its wiring is pinned by source inspection (existing house
/// pattern, see StreamEffectDiscordOnlyTests); the strict channel check
/// itself is exercised behaviourally against ConnectedChannelService over a
/// real temp SQLite db. The legacy AcceptsCommandsAsync rule is unchanged
/// for the general tier-gated commands (Engine A); only streamfx uses the
/// strict AcceptsStreamEffectCommandsAsync check.
/// </summary>
public class StreamEffectChannelGatingTests
{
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

    private static string ChatViewModelSource()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate repo root containing ChatViewModel.cs from " + AppContext.BaseDirectory);
        return File.ReadAllText(Path.Combine(root,
            "VyralBot", "src", "VyralBot.UI", "ViewModels", "ChatViewModel.cs"));
    }

    /// <summary>Source of IsStreamEffectChannelAsync only (to the next member).</summary>
    private static string StreamEffectGateSource()
    {
        var src = ChatViewModelSource();
        var start = src.IndexOf("Task<bool> IsStreamEffectChannelAsync", StringComparison.Ordinal);
        Assert.True(start >= 0, "IsStreamEffectChannelAsync not found in ChatViewModel.cs");
        // Back up to the declaration line start.
        start = src.LastIndexOf('\n', start) + 1;
        var end = src.IndexOf("\n\tprivate async Task<string?> ResolveModChannelIdAsync", start, StringComparison.Ordinal);
        Assert.True(end > start, "End of IsStreamEffectChannelAsync not found");
        return src.Substring(start, end - start);
    }

    /// <summary>Source of the private ResolveModChannelIdAsync helper only.</summary>
    private static string ResolveModChannelSource()
    {
        var src = ChatViewModelSource();
        var start = src.IndexOf("Task<string?> ResolveModChannelIdAsync", StringComparison.Ordinal);
        Assert.True(start >= 0, "ChatViewModel.ResolveModChannelIdAsync not found");
        start = src.LastIndexOf('\n', start) + 1;
        var end = src.IndexOf("\n\tprivate void RememberDiscordBotOrigin", start, StringComparison.Ordinal);
        Assert.True(end > start, "End of ResolveModChannelIdAsync not found");
        return src.Substring(start, end - start);
    }

    // ------------------------------------------------------------------
    // Wiring: streamfx must not use the legacy allow-all rule, and a null
    // connected-channel service must not be an allow.
    // ------------------------------------------------------------------

    [Fact]
    public void StreamEffectGate_DoesNotUseLegacyAcceptsCommandsOrNullServiceAllow()
    {
        var gate = StreamEffectGateSource();

        // The legacy AcceptsCommandsAsync (rows==0 => true for every channel)
        // must not be the streamfx gate.
        Assert.DoesNotContain("AcceptsCommandsAsync", gate);
        // A missing connected-channel service must not short-circuit to allow.
        Assert.DoesNotContain("_connectedChannels == null", gate);
        // The strict streamfx check is what the gate consults.
        Assert.Contains("AcceptsStreamEffectCommandsAsync", gate);
    }

    [Fact]
    public void StreamEffectGate_ModChannelFallback_ResolvesPerOriginBot()
    {
        var gate = StreamEffectGateSource();
        var resolve = ResolveModChannelSource();

        // The gate forwards the origin bot id to the resolver.
        Assert.Contains("ResolveModChannelIdAsync(botId", gate);

        // The resolver takes the origin bot id and resolves that bot's mod
        // channel (reusing ModCommandEngine.ResolveModChannelIdAsync), rather
        // than only ever resolving the Primary bot's row.
        Assert.Contains("botId", resolve);
        Assert.Contains("ModCommandEngine.ResolveModChannelIdAsync", resolve);
        Assert.DoesNotContain(".Primary", resolve);
        Assert.DoesNotContain("_discordBotManager.Primary", resolve);
    }

    // ------------------------------------------------------------------
    // Behaviour: strict per-bot channel check (no legacy shortcut).
    // ------------------------------------------------------------------

    private static VyralBot.Data.IDataService CreateDataService()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vyral-test-{Guid.NewGuid():N}.db");
        return new VyralBot.Data.DapperDataService($"Data Source={path}", NullLogger<VyralBot.Data.DapperDataService>.Instance);
    }

    private static Task<bool> AcceptsStreamEffectAsync(ConnectedChannelService svc, string botId, string channelId)
        => svc.AcceptsStreamEffectCommandsAsync(botId, channelId);

    private static ConnectedChannel MakeChannel(string botId, string channelId, string purposes, bool monitoring = true) =>
        new() { BotId = botId, ChannelId = channelId, ChannelName = $"chan-{channelId}", Purposes = purposes, MonitoringEnabled = monitoring };

    [Fact]
    public async Task StrictCheck_Unconfigured_DeniesStreamfx()
    {
        var data = CreateDataService();
        await data.EnsureDatabaseCreatedAsync();
        var svc = new ConnectedChannelService(data);

        // Nothing configured for this bot: streamfx must be denied, even
        // though legacy AcceptsCommandsAsync allows every channel here.
        Assert.False(await AcceptsStreamEffectAsync(svc, "any-bot", "999"));
    }

    [Fact]
    public async Task StrictCheck_ConfiguredModOrAdminChannel_Allows_OthersDeny()
    {
        var data = CreateDataService();
        await data.EnsureDatabaseCreatedAsync();
        await data.UpsertConnectedChannelAsync(MakeChannel("bot1", "10", "Moderation"));
        await data.UpsertConnectedChannelAsync(MakeChannel("bot1", "11", "Logging"));
        await data.UpsertConnectedChannelAsync(MakeChannel("bot1", "12", "Moderation", monitoring: false));
        await data.UpsertConnectedChannelAsync(MakeChannel("bot1", "13", "Admin"));
        var svc = new ConnectedChannelService(data);

        Assert.True(await AcceptsStreamEffectAsync(svc, "bot1", "10"));
        Assert.True(await AcceptsStreamEffectAsync(svc, "bot1", "13"));
        Assert.False(await AcceptsStreamEffectAsync(svc, "bot1", "11"));
        Assert.False(await AcceptsStreamEffectAsync(svc, "bot1", "12"));
        Assert.False(await AcceptsStreamEffectAsync(svc, "bot1", "99"));
        // Per-bot: another bot with nothing configured is still denied.
        Assert.False(await AcceptsStreamEffectAsync(svc, "bot2", "10"));
    }

    // ------------------------------------------------------------------
    // Behaviour: per-origin-bot mod-channel resolution semantics that the
    // ChatViewModel fallback must reuse (ModCommandEngine static resolver).
    // ------------------------------------------------------------------

    [Fact]
    public async Task ResolveModChannel_NonPrimaryBot_ReturnsThatBotsChannel()
    {
        var data = new FakeDataService();
        data.DiscordBots.Add(new DiscordBot { Id = "bot-1", Name = "bot-1", ModChannelId = "primary-channel" });
        data.DiscordBots.Add(new DiscordBot { Id = "bot-2", Name = "bot-2", ModChannelId = "non-primary-channel" });

        // Origin bot is bot-2: its mod channel must resolve, not bot-1's.
        var resolved = await ModCommandEngine.ResolveModChannelIdAsync(data, "bot-2");

        Assert.Equal("non-primary-channel", resolved);
    }

    [Fact]
    public async Task ResolveModChannel_ConfiguredModChannelId_Wins()
    {
        var data = new FakeDataService();
        data.ConfigValues["Mod.ChannelId"] = "configured-channel";
        data.DiscordBots.Add(new DiscordBot { Id = "bot-1", Name = "bot-1", ModChannelId = "primary-channel" });
        data.DiscordBots.Add(new DiscordBot { Id = "bot-2", Name = "bot-2", ModChannelId = "non-primary-channel" });

        var resolved = await ModCommandEngine.ResolveModChannelIdAsync(data, "bot-2");

        Assert.Equal("configured-channel", resolved);
    }
}
