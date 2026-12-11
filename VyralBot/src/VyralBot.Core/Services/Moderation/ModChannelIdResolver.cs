using VyralBot.Data;

namespace VyralBot.Core.Services.Moderation;

/// <summary>
/// Resolves the configured Discord mod-command channel snowflake id for
/// <see cref="ModCommandEngine.ModChannelIdProvider"/>.
///
/// Precedence (unchanged from the original synchronous App.xaml.cs wiring):
///   1. Explicit <c>Mod.ChannelId</c> config value — wins outright, and the
///      DiscordBots table is not even queried on this hit.
///   2. Otherwise the primary bot's <see cref="DiscordBot.ModChannelId"/> row.
///   3. Otherwise (no primary bot id) the first bot row with a non-empty
///      ModChannelId.
///   4. Otherwise null/empty — the engine is inert.
///
/// Async throughout: the resolution runs on the Discord chat hot path
/// (every message), so it must never block a handler thread on SQLite
/// (CONTEXT_MASTER no-blocking-waits rule, issue #23).
/// </summary>
public static class ModChannelIdResolver
{
    /// <summary>Config key holding the explicit mod channel snowflake id.</summary>
    public const string ConfigKey = "Mod.ChannelId";

    /// <summary>
    /// Awaits the explicit config first; only on a miss does it query the
    /// DiscordBots rows and pick per <see cref="PickModChannelId"/>.
    /// </summary>
    /// <param name="dataService">Per-profile data access (config + bot rows).</param>
    /// <param name="primaryBotId">Id of the primary running bot, if any.</param>
    public static async Task<string?> ResolveAsync(IDataService dataService, string? primaryBotId)
    {
        ArgumentNullException.ThrowIfNull(dataService);

        var configured = await dataService.GetConfigValueAsync(ConfigKey).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var botRows = await dataService.GetDiscordBotsAsync().ConfigureAwait(false);
        return PickModChannelId(configured, botRows, primaryBotId);
    }

    /// <summary>
    /// Pure precedence pick over already-fetched values: explicit config
    /// wins; else the primary bot's row ModChannelId (even when that row is
    /// missing/empty — no fall-through in that case, matching the original
    /// wiring); else the first row with a non-empty ModChannelId.
    /// </summary>
    public static string? PickModChannelId(
        string? configuredModChannelId,
        IEnumerable<DiscordBot> botRows,
        string? primaryBotId)
    {
        ArgumentNullException.ThrowIfNull(botRows);

        if (!string.IsNullOrWhiteSpace(configuredModChannelId))
        {
            return configuredModChannelId;
        }

        if (!string.IsNullOrWhiteSpace(primaryBotId))
        {
            return botRows.FirstOrDefault(b => string.Equals(b.Id, primaryBotId, StringComparison.Ordinal))?.ModChannelId;
        }

        return botRows.FirstOrDefault(b => !string.IsNullOrWhiteSpace(b.ModChannelId))?.ModChannelId;
    }
}
