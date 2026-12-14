namespace VyralBot.Core.Services.Channels;

/// <summary>Registry of Discord channels a bot monitors, with purpose tags.</summary>
public interface IConnectedChannelService
{
    Task<List<VyralBot.Data.Entities.ConnectedChannel>> GetChannelsAsync(string botId);
    Task<VyralBot.Data.Entities.ConnectedChannel> UpsertAsync(VyralBot.Data.Entities.ConnectedChannel channel);
    Task DeleteAsync(string botId, string channelId);
    Task<bool> IsMonitoredAsync(string botId, string channelId);
    /// <summary>
    /// True when the channel may run tier-gated bot commands: it must exist, be monitored,
    /// and be tagged Moderation or Admin. LEGACY RULE: also true whenever the bot has ZERO
    /// configured channels, so existing behaviour (commands in any channel) is unchanged
    /// until the user configures the Connected Channels tab.
    /// </summary>
    Task<bool> AcceptsCommandsAsync(string botId, string channelId);
    /// <summary>
    /// Strict variant for stream-effect commands (!flashlights / !lightson /
    /// !lightsoff / !streamdeck), which can drive physical devices: true only
    /// when the channel is configured for this bot, is monitored, and is
    /// tagged Moderation or Admin. NO legacy allow-all — when nothing is
    /// configured (zero rows) this is false, unlike
    /// <see cref="AcceptsCommandsAsync"/> which keeps its legacy rule for the
    /// general tier-gated bot commands. Callers may additionally allow the
    /// bot's configured mod channel (see
    /// ModCommandEngine.ResolveModChannelIdAsync).
    /// </summary>
    Task<bool> AcceptsStreamEffectCommandsAsync(string botId, string channelId);
    Task<IReadOnlyList<VyralBot.Data.Entities.ConnectedChannel>> GetByPurposeAsync(string botId, string purpose);
}
