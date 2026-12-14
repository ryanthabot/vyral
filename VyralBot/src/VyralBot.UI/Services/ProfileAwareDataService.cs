using Microsoft.Extensions.Logging;
using VyralBot.Core.Services.Profiles;
using VyralBot.Data;
using VyralBot.Data.Entities;
using System.IO;
using Microsoft.Data.Sqlite;

namespace VyralBot.UI.Services;

/// <summary>
/// Profile-aware data service that dynamically switches database based on current profile.
/// </summary>
public class ProfileAwareDataService : IDataService
{
    private readonly IProfileService _profileService;
    private readonly ILogger<DapperDataService> _logger;

    // Issue #434: the (profile name, service) pair is published as ONE volatile
    // snapshot, installed under _sync only after the new service is fully
    // constructed. No thread can observe name B with profile A's service (nor
    // a name whose service has not been built yet): the fast path returns the
    // snapshot only on an exact name match, and any mismatch takes _sync,
    // where the profile name is re-resolved and a matching service is built
    // and published before returning.
    private readonly object _sync = new();
    private volatile CurrentService? _snapshot;

    private sealed record CurrentService(string ProfileName, DapperDataService Service);

    public ProfileAwareDataService(IProfileService profileService, ILogger<DapperDataService> logger)
    {
        _profileService = profileService ?? throw new ArgumentNullException(nameof(profileService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private DapperDataService GetCurrentService()
    {
        while (true)
        {
            var profileName = _profileService.GetCurrentProfileName() ?? "temp";

            // Fast path: lock-free, and only an exact (name, service) pair match.
            var snapshot = _snapshot;
            if (snapshot != null && snapshot.ProfileName == profileName)
                return snapshot.Service;

            lock (_sync)
            {
                // Re-resolve under the lock: the profile may have changed while
                // this thread was waiting, and another thread may already have
                // published the service for the now-current profile.
                profileName = _profileService.GetCurrentProfileName() ?? "temp";
                snapshot = _snapshot;
                if (snapshot != null && snapshot.ProfileName == profileName)
                    return snapshot.Service;

                // Construct the new service completely BEFORE publishing
                // anything, so the name is never visible ahead of its service.
                var profileDataPath = _profileService.GetProfileDataPath(profileName);
                Directory.CreateDirectory(profileDataPath);

                var dbPath = Path.Combine(profileDataPath, "vyralbot.db");
                var connectionString = $"Data Source={dbPath}";
                var service = new DapperDataService(connectionString, _logger);

                _logger.LogInformation("Switching to database for profile: {ProfileName} at {DbPath}", profileName, dbPath);

                // Publish only if this profile is still current; if the profile
                // changed during construction, discard the stale service and
                // resolve the new profile instead of caching the wrong pair.
                if ((_profileService.GetCurrentProfileName() ?? "temp") == profileName)
                {
                    _snapshot = new CurrentService(profileName, service);
                    return service;
                }
            }
            // Profile changed during construction: loop and resolve the
            // now-current profile (its service is never the stale one above).
        }
    }

    /// <summary>
    /// Clears the current database connection to allow file operations on the database.
    /// </summary>
    public void ClearConnection()
    {
        // Same discipline as GetCurrentService (#434): clearing happens under
        // _sync, so a repoint paused mid-construction cannot republish a stale
        // (name, service) pair after the cache was cleared — it either
        // publishes before the clear (and is then nulled here) or constructs
        // after it (with pools already cleared).
        lock (_sync)
        {
            _snapshot = null;

            // Force close all SQLite connection pools to release file locks
            SqliteConnection.ClearAllPools();

            // Force garbage collection to release any remaining handles
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        _logger.LogInformation("Cleared database connection cache and SQLite pools");
    }

    public Task EnsureDatabaseCreatedAsync() => GetCurrentService().EnsureDatabaseCreatedAsync();

    public Task<IEnumerable<Platform>> GetPlatformsAsync() => GetCurrentService().GetPlatformsAsync();
    public Task<Platform?> GetPlatformByNameAsync(string name) => GetCurrentService().GetPlatformByNameAsync(name);
    public Task<Platform?> GetPlatformByIdAsync(Guid id) => GetCurrentService().GetPlatformByIdAsync(id);
    public Task SavePlatformAsync(Platform platform) => GetCurrentService().SavePlatformAsync(platform);
    public Task DeletePlatformAsync(Guid id) => GetCurrentService().DeletePlatformAsync(id);

    // Discord multi-bot support (DiscordBots table)
    public Task<IEnumerable<DiscordBot>> GetDiscordBotsAsync() => GetCurrentService().GetDiscordBotsAsync();
    public Task SaveDiscordBotAsync(DiscordBot bot) => GetCurrentService().SaveDiscordBotAsync(bot);
    public Task DeleteDiscordBotAsync(string id) => GetCurrentService().DeleteDiscordBotAsync(id);

    // ===== W1T4 watchtime/points gating: per-bot assigned Discord channels =====
    public Task<string?> GetAssignedChannelIdsAsync(string botId) => GetCurrentService().GetAssignedChannelIdsAsync(botId);
    public Task SetAssignedChannelIdsAsync(string botId, string channelIds) => GetCurrentService().SetAssignedChannelIdsAsync(botId, channelIds);

    // Workflow operations (visual automation engine, VyralBot.Workflows)
    public Task<IEnumerable<WorkflowEntity>> GetWorkflowsAsync() => GetCurrentService().GetWorkflowsAsync();
    public Task SaveWorkflowAsync(WorkflowEntity workflow) => GetCurrentService().SaveWorkflowAsync(workflow);
    public Task DeleteWorkflowAsync(string id) => GetCurrentService().DeleteWorkflowAsync(id);
    public Task<IEnumerable<WorkflowExecution>> GetWorkflowExecutionsAsync(string? workflowId = null, int limit = 50) => GetCurrentService().GetWorkflowExecutionsAsync(workflowId, limit);
    public Task SaveWorkflowExecutionAsync(WorkflowExecution execution) => GetCurrentService().SaveWorkflowExecutionAsync(execution);

    public Task<string?> GetConfigValueAsync(string key) => GetCurrentService().GetConfigValueAsync(key);
    public Task SetConfigValueAsync(string key, string value, string? category = null) => GetCurrentService().SetConfigValueAsync(key, value, category);
    public Task<bool> DeleteConfigValueAsync(string key, string? category = null) => GetCurrentService().DeleteConfigValueAsync(key, category);
    public Task<IEnumerable<Config>> GetConfigsByCategoryAsync(string category) => GetCurrentService().GetConfigsByCategoryAsync(category);

    // Data management (Settings → Data Management)
    public Task<IReadOnlyDictionary<string, int>> GetDataInventoryAsync() => GetCurrentService().GetDataInventoryAsync();
    public Task DeleteAllChatMessagesAsync() => GetCurrentService().DeleteAllChatMessagesAsync();
    public Task DeleteEventLogsAsync() => GetCurrentService().DeleteEventLogsAsync();
    public Task DeleteWorkflowExecutionsAsync(string? workflowId = null, DateTime? olderThan = null) => GetCurrentService().DeleteWorkflowExecutionsAsync(workflowId, olderThan);
    public Task<bool> CompactDatabaseAsync() => GetCurrentService().CompactDatabaseAsync();

    public Task<IEnumerable<Trigger>> GetTriggersAsync(bool? enabledOnly = null) => GetCurrentService().GetTriggersAsync(enabledOnly);
    public Task<Trigger?> GetTriggerByIdAsync(Guid id) => GetCurrentService().GetTriggerByIdAsync(id);
    public Task SaveTriggerAsync(Trigger trigger) => GetCurrentService().SaveTriggerAsync(trigger);
    public Task DeleteTriggerAsync(Guid id) => GetCurrentService().DeleteTriggerAsync(id);

    public Task<IEnumerable<BotAction>> GetActionsAsync() => GetCurrentService().GetActionsAsync();
    public Task<BotAction?> GetActionByIdAsync(Guid id) => GetCurrentService().GetActionByIdAsync(id);
    public Task SaveActionAsync(BotAction action) => GetCurrentService().SaveActionAsync(action);
    public Task DeleteActionAsync(Guid id) => GetCurrentService().DeleteActionAsync(id);

    public Task<IEnumerable<EventLog>> GetEventLogsAsync(int limit = 100) => GetCurrentService().GetEventLogsAsync(limit);
    public Task LogEventAsync(EventLog log) => GetCurrentService().LogEventAsync(log);

    public Task<WebServerSettings> GetWebServerSettingsAsync() => GetCurrentService().GetWebServerSettingsAsync();
    public Task SaveWebServerSettingsAsync(WebServerSettings settings) => GetCurrentService().SaveWebServerSettingsAsync(settings);
    public Task<IEnumerable<WebhookSubscription>> GetWebhookSubscriptionsAsync(string? platform = null) => GetCurrentService().GetWebhookSubscriptionsAsync(platform);
    public Task SaveWebhookSubscriptionAsync(WebhookSubscription subscription) => GetCurrentService().SaveWebhookSubscriptionAsync(subscription);
    public Task DeleteWebhookSubscriptionAsync(string id) => GetCurrentService().DeleteWebhookSubscriptionAsync(id);
    public Task DeleteWebhookSubscriptionsByPlatformAsync(string platform) => GetCurrentService().DeleteWebhookSubscriptionsByPlatformAsync(platform);

    // Chat message operations
    public Task<bool> SaveChatMessageAsync(Data.Entities.ChatMessage message) => GetCurrentService().SaveChatMessageAsync(message);
    public Task<IEnumerable<Data.Entities.ChatMessage>> GetChatMessagesAsync(string platform, string channel, int limit = 200) => GetCurrentService().GetChatMessagesAsync(platform, channel, limit);
    public Task DeleteChatMessagesAsync(string platform, string channel) => GetCurrentService().DeleteChatMessagesAsync(platform, channel);

    // Chat event settings operations
    public Task<ChatEventSetting?> GetChatEventSettingAsync(string platform, string eventType) => GetCurrentService().GetChatEventSettingAsync(platform, eventType);
    public Task<IEnumerable<ChatEventSetting>> GetAllChatEventSettingsAsync(string? platform = null) => GetCurrentService().GetAllChatEventSettingsAsync(platform);
    public Task SaveChatEventSettingAsync(ChatEventSetting setting) => GetCurrentService().SaveChatEventSettingAsync(setting);
    public Task DeleteChatEventSettingAsync(Guid id) => GetCurrentService().DeleteChatEventSettingAsync(id);

    // Event statistics operations
    public Task SaveEventStatisticAsync(EventStatistic statistic) => GetCurrentService().SaveEventStatisticAsync(statistic);
    public Task<IEnumerable<EventStatistic>> GetEventStatisticsAsync(string? platform = null, string? eventType = null, int limit = 100, DateTime? startDate = null, DateTime? endDate = null) => GetCurrentService().GetEventStatisticsAsync(platform, eventType, limit, startDate, endDate);
    public Task<IEnumerable<EventStatistic>> GetEventStatisticsByUsernameAsync(string username, string? platform = null) => GetCurrentService().GetEventStatisticsByUsernameAsync(username, platform);
    public Task<int> DeleteEventStatisticsAsync() => GetCurrentService().DeleteEventStatisticsAsync();

    // Currency operations
    public Task<CurrencySetting?> GetCurrencySettingsAsync() => GetCurrentService().GetCurrencySettingsAsync();
    public Task SaveCurrencySettingsAsync(CurrencySetting settings) => GetCurrentService().SaveCurrencySettingsAsync(settings);
    public Task<UserCurrency?> GetUserCurrencyAsync(string username, string platform) => GetCurrentService().GetUserCurrencyAsync(username, platform);
    public Task<IEnumerable<UserCurrency>> GetUserCurrenciesAsync(string username) => GetCurrentService().GetUserCurrenciesAsync(username);
    public Task<IEnumerable<UserCurrency>> GetCurrencyLeaderboardAsync(int limit = 10, string? platform = null) => GetCurrentService().GetCurrencyLeaderboardAsync(limit, platform);
    public Task<IEnumerable<UserCurrency>> GetCurrencyUsersPagedAsync(int limit, int offset, string? platform = null) => GetCurrentService().GetCurrencyUsersPagedAsync(limit, offset, platform);
    public Task SaveUserCurrencyAsync(UserCurrency currency) => GetCurrentService().SaveUserCurrencyAsync(currency);
    public Task SaveCurrencyTransactionAsync(CurrencyTransaction transaction) => GetCurrentService().SaveCurrencyTransactionAsync(transaction);
    public Task<IEnumerable<CurrencyTransaction>> GetCurrencyTransactionsAsync(string? username = null, string? platform = null, int limit = 100) => GetCurrentService().GetCurrencyTransactionsAsync(username, platform, limit);
    public Task<(long UserCount, long TotalBalance)> GetCurrencyEconomyTotalsAsync() => GetCurrentService().GetCurrencyEconomyTotalsAsync();
    public Task<(long Earned, long Spent)> GetCurrencyTransactionTotalsSinceAsync(DateTime since) => GetCurrentService().GetCurrencyTransactionTotalsSinceAsync(since);
    // Currency seasons (Wave 15 loyalty seasons) — forwarded like every other member.
    public Task<IEnumerable<CurrencySeason>> GetCurrencySeasonsAsync(int limit = 20) => GetCurrentService().GetCurrencySeasonsAsync(limit);
    public Task<CurrencySeason?> GetCurrentCurrencySeasonAsync() => GetCurrentService().GetCurrentCurrencySeasonAsync();
    public Task<(CurrencySeason NewSeason, int ResetBalances)> StartCurrencySeasonAsync(string name, string? topJson, bool resetBalances) => GetCurrentService().StartCurrencySeasonAsync(name, topJson, resetBalances);
    public Task<CurrencyReward?> GetCurrencyRewardAsync(string id) => GetCurrentService().GetCurrencyRewardAsync(id);
    public Task<IEnumerable<CurrencyReward>> GetCurrencyRewardsAsync(bool? enabledOnly = null) => GetCurrentService().GetCurrencyRewardsAsync(enabledOnly);
    public Task SaveCurrencyRewardAsync(CurrencyReward reward) => GetCurrentService().SaveCurrencyRewardAsync(reward);
    public Task DeleteCurrencyRewardAsync(string id) => GetCurrentService().DeleteCurrencyRewardAsync(id);
    public Task<CurrencyRedemption?> GetCurrencyRedemptionAsync(string id) => GetCurrentService().GetCurrencyRedemptionAsync(id);
    public Task<IEnumerable<CurrencyRedemption>> GetCurrencyRedemptionsAsync(string? status = null, string? username = null) => GetCurrentService().GetCurrencyRedemptionsAsync(status, username);
    public Task SaveCurrencyRedemptionAsync(CurrencyRedemption redemption) => GetCurrentService().SaveCurrencyRedemptionAsync(redemption);
    public Task DeleteCurrencyRedemptionAsync(string id) => GetCurrentService().DeleteCurrencyRedemptionAsync(id);

    // Linked account operations
    public Task<LinkedAccount?> GetLinkedAccountAsync(string username, string platform) => GetCurrentService().GetLinkedAccountAsync(username, platform);
    public Task<IEnumerable<LinkedAccount>> GetLinkedAccountsByViewerIdAsync(string viewerId) => GetCurrentService().GetLinkedAccountsByViewerIdAsync(viewerId);
    public Task<string?> GetViewerIdAsync(string username, string platform) => GetCurrentService().GetViewerIdAsync(username, platform);
    public Task SaveLinkedAccountAsync(LinkedAccount account) => GetCurrentService().SaveLinkedAccountAsync(account);
    public Task DeleteLinkedAccountAsync(string id) => GetCurrentService().DeleteLinkedAccountAsync(id);

    // Link code operations
    public Task<LinkCode?> GetLinkCodeAsync(string code) => GetCurrentService().GetLinkCodeAsync(code);
    public Task SaveLinkCodeAsync(LinkCode code) => GetCurrentService().SaveLinkCodeAsync(code);
    public Task InvalidateLinkCodesForViewerAsync(string viewerId) => GetCurrentService().InvalidateLinkCodesForViewerAsync(viewerId);
    public Task<IEnumerable<LinkCode>> GetActiveLinkCodesAsync() => GetCurrentService().GetActiveLinkCodesAsync();
    public Task<IEnumerable<LinkCode>> GetRecentLinkCodesAsync(int limit = 50) => GetCurrentService().GetRecentLinkCodesAsync(limit);
    public Task<IEnumerable<LinkCode>> GetUnredeemedLinkCodesByViewerAsync(string viewerId) => GetCurrentService().GetUnredeemedLinkCodesByViewerAsync(viewerId);
    public Task DeleteLinkCodeAsync(string id) => GetCurrentService().DeleteLinkCodeAsync(id);
    public Task SaveDiscordDmMessageAsync(DiscordDmMessage message) => GetCurrentService().SaveDiscordDmMessageAsync(message);
    public Task<IEnumerable<DiscordDmMessage>> GetDiscordDmHistoryAsync(string username) => GetCurrentService().GetDiscordDmHistoryAsync(username);
    public Task<IEnumerable<(string Username, string? BotUsername, DateTime LastAt, int Total)>> GetDiscordDmConversationsAsync() => GetCurrentService().GetDiscordDmConversationsAsync();
    public Task<IEnumerable<DiscordDmMessage>> SearchDiscordDmMessagesAsync(string query) => GetCurrentService().SearchDiscordDmMessagesAsync(query);
    public Task ClearDiscordDmHistoryAsync(string? username) => GetCurrentService().ClearDiscordDmHistoryAsync(username);
    public Task<IEnumerable<LinkedAccount>> GetAllLinkedAccountsAsync() => GetCurrentService().GetAllLinkedAccountsAsync();
    public Task UpdateLinkedAccountViewerAsync(string accountId, string newViewerId) => GetCurrentService().UpdateLinkedAccountViewerAsync(accountId, newViewerId);
    public Task DeleteLinkedAccountsByViewerIdAsync(string viewerId) => GetCurrentService().DeleteLinkedAccountsByViewerIdAsync(viewerId);

    // Viewer platform status operations
    public Task<ViewerPlatformStatus?> GetViewerPlatformStatusAsync(string username, string platform) => GetCurrentService().GetViewerPlatformStatusAsync(username, platform);
    public Task SaveViewerPlatformStatusAsync(ViewerPlatformStatus status) => GetCurrentService().SaveViewerPlatformStatusAsync(status);
    public Task<IEnumerable<ViewerPlatformStatus>> GetViewerStatusesByViewerIdAsync(string viewerId) => GetCurrentService().GetViewerStatusesByViewerIdAsync(viewerId);

    // Viewer preferences operations
    public Task<ViewerPreferences?> GetViewerPreferencesAsync(string viewerId) => GetCurrentService().GetViewerPreferencesAsync(viewerId);
    public Task SaveViewerPreferencesAsync(ViewerPreferences preferences) => GetCurrentService().SaveViewerPreferencesAsync(preferences);

    // Social goal operations
    public Task<IEnumerable<SocialGoal>> GetSocialGoalsAsync() => GetCurrentService().GetSocialGoalsAsync();
    public Task<SocialGoal?> GetSocialGoalAsync(Guid id) => GetCurrentService().GetSocialGoalAsync(id);
    public Task SaveSocialGoalAsync(SocialGoal goal) => GetCurrentService().SaveSocialGoalAsync(goal);
    public Task DeleteSocialGoalAsync(Guid id) => GetCurrentService().DeleteSocialGoalAsync(id);
    public Task<ViewerGoalCompletion?> GetViewerGoalCompletionAsync(Guid goalId, string viewerId) => GetCurrentService().GetViewerGoalCompletionAsync(goalId, viewerId);
    public Task SaveViewerGoalCompletionAsync(ViewerGoalCompletion completion) => GetCurrentService().SaveViewerGoalCompletionAsync(completion);
    public Task<int> GetGoalCompletionCountAsync(Guid goalId) => GetCurrentService().GetGoalCompletionCountAsync(goalId);
    public Task<IEnumerable<ViewerGoalCompletion>> GetViewerGoalCompletionsByViewerIdAsync(string viewerId) => GetCurrentService().GetViewerGoalCompletionsByViewerIdAsync(viewerId);

    // Viewer streak operations
    public Task<ViewerStreak?> GetViewerStreakAsync(string username, string platform) => GetCurrentService().GetViewerStreakAsync(username, platform);
    public Task SaveViewerStreakAsync(ViewerStreak streak) => GetCurrentService().SaveViewerStreakAsync(streak);

    // Loyalty tier operations
    public Task<IEnumerable<LoyaltyTier>> GetLoyaltyTiersAsync() => GetCurrentService().GetLoyaltyTiersAsync();
    public Task<LoyaltyTier?> GetLoyaltyTierAsync(string id) => GetCurrentService().GetLoyaltyTierAsync(id);
    public Task SaveLoyaltyTierAsync(LoyaltyTier tier) => GetCurrentService().SaveLoyaltyTierAsync(tier);
    public Task DeleteLoyaltyTierAsync(string id) => GetCurrentService().DeleteLoyaltyTierAsync(id);

    // Currency game settings operations
    public Task<CurrencyGameSetting?> GetCurrencyGameSettingAsync(string gameType) => GetCurrentService().GetCurrencyGameSettingAsync(gameType);
    public Task<IEnumerable<CurrencyGameSetting>> GetCurrencyGameSettingsAsync() => GetCurrentService().GetCurrencyGameSettingsAsync();
    public Task SaveCurrencyGameSettingAsync(CurrencyGameSetting setting) => GetCurrentService().SaveCurrencyGameSettingAsync(setting);

    // Viewer perk operations
    public Task<IEnumerable<ViewerPerk>> GetActiveViewerPerksAsync(string username, string platform) => GetCurrentService().GetActiveViewerPerksAsync(username, platform);
    public Task<IEnumerable<ViewerPerk>> GetViewerPerksByTypeAsync(string username, string platform, string perkType) => GetCurrentService().GetViewerPerksByTypeAsync(username, platform, perkType);
    public Task SaveViewerPerkAsync(ViewerPerk perk) => GetCurrentService().SaveViewerPerkAsync(perk);
    public Task ExpireViewerPerksAsync() => GetCurrentService().ExpireViewerPerksAsync();

    // Currency boost operations
    public Task<CurrencyBoost?> GetCurrencyBoostAsync(string id) => GetCurrentService().GetCurrencyBoostAsync(id);
    public Task<IEnumerable<CurrencyBoost>> GetActiveBoostsAsync(string? platform = null) => GetCurrentService().GetActiveBoostsAsync(platform);
    public Task<IEnumerable<CurrencyBoost>> GetBoostHistoryAsync(int limit = 50) => GetCurrentService().GetBoostHistoryAsync(limit);
    public Task SaveCurrencyBoostAsync(CurrencyBoost boost) => GetCurrentService().SaveCurrencyBoostAsync(boost);
    public Task ExpireBoostsAsync() => GetCurrentService().ExpireBoostsAsync();

    // Currency auction operations
    public Task<CurrencyAuction?> GetCurrencyAuctionAsync(string id) => GetCurrentService().GetCurrencyAuctionAsync(id);
    public Task<CurrencyAuction?> GetActiveAuctionAsync() => GetCurrentService().GetActiveAuctionAsync();
    public Task<IEnumerable<CurrencyAuction>> GetAuctionHistoryAsync(int limit = 20) => GetCurrentService().GetAuctionHistoryAsync(limit);
    public Task SaveCurrencyAuctionAsync(CurrencyAuction auction) => GetCurrentService().SaveCurrencyAuctionAsync(auction);
    public Task SaveCurrencyAuctionBidAsync(CurrencyAuctionBid bid) => GetCurrentService().SaveCurrencyAuctionBidAsync(bid);
    public Task<IEnumerable<CurrencyAuctionBid>> GetAuctionBidsAsync(string auctionId) => GetCurrentService().GetAuctionBidsAsync(auctionId);

    // Bank account operations
    public Task<UserBankAccount?> GetUserBankAccountAsync(string username, string platform) => GetCurrentService().GetUserBankAccountAsync(username, platform);
    public Task<IEnumerable<UserBankAccount>> GetAllBankAccountsAsync() => GetCurrentService().GetAllBankAccountsAsync();
    public Task SaveUserBankAccountAsync(UserBankAccount account) => GetCurrentService().SaveUserBankAccountAsync(account);

    // Currency decay operations
    public Task<IEnumerable<UserCurrency>> GetInactiveUsersForDecayAsync(DateTime cutoffDate) => GetCurrentService().GetInactiveUsersForDecayAsync(cutoffDate);

    // Command operations
    public Task<Command?> GetCommandAsync(string id) => GetCurrentService().GetCommandAsync(id);
    public Task<Command?> GetCommandByNameAsync(string name) => GetCurrentService().GetCommandByNameAsync(name);
    public Task<IEnumerable<Command>> GetCommandsAsync(bool? enabledOnly = null, bool? builtInOnly = null) => GetCurrentService().GetCommandsAsync(enabledOnly, builtInOnly);
    public Task<IEnumerable<Command>> GetCommandsByBotAsync(string botId) => GetCurrentService().GetCommandsByBotAsync(botId);
    public Task SaveCommandAsync(Command command) => GetCurrentService().SaveCommandAsync(command);
    public Task DeleteCommandAsync(string id) => GetCurrentService().DeleteCommandAsync(id);
    public Task IncrementCommandUsageAsync(string id) => GetCurrentService().IncrementCommandUsageAsync(id);
    public Task<CommandCooldown?> GetCommandCooldownAsync(string commandId, string? username, string platform) => GetCurrentService().GetCommandCooldownAsync(commandId, username, platform);
    public Task SaveCommandCooldownAsync(CommandCooldown cooldown) => GetCurrentService().SaveCommandCooldownAsync(cooldown);
    public Task DeleteExpiredCooldownsAsync() => GetCurrentService().DeleteExpiredCooldownsAsync();

    // Command timer operations
    public Task<IEnumerable<CommandTimer>> GetCommandTimersAsync() => GetCurrentService().GetCommandTimersAsync();
    public Task SaveCommandTimerAsync(CommandTimer timer) => GetCurrentService().SaveCommandTimerAsync(timer);
    public Task DeleteCommandTimerAsync(string id) => GetCurrentService().DeleteCommandTimerAsync(id);

    // Quote operations (chat quote database)
    public Task<Quote> AddQuoteAsync(Quote quote) => GetCurrentService().AddQuoteAsync(quote);
    public Task<Quote?> GetQuoteByNumberAsync(int number) => GetCurrentService().GetQuoteByNumberAsync(number);
    public Task<Quote?> GetRandomQuoteAsync() => GetCurrentService().GetRandomQuoteAsync();
    public Task<IEnumerable<Quote>> SearchQuotesAsync(string searchText, int limit = 20) => GetCurrentService().SearchQuotesAsync(searchText, limit);
    public Task<IEnumerable<Quote>> GetQuotesAsync() => GetCurrentService().GetQuotesAsync();
    public Task<bool> DeleteQuoteAsync(int number) => GetCurrentService().DeleteQuoteAsync(number);
    public Task<int> GetQuoteCountAsync() => GetCurrentService().GetQuoteCountAsync();

    // Song request operations (chat-driven song queue)
    public Task<SongRequest> AddSongRequestAsync(SongRequest request) => GetCurrentService().AddSongRequestAsync(request);
    public Task<IEnumerable<SongRequest>> GetSongQueueAsync() => GetCurrentService().GetSongQueueAsync();
    public Task<SongRequest?> GetCurrentSongRequestAsync() => GetCurrentService().GetCurrentSongRequestAsync();
    public Task<bool> SetSongRequestStatusAsync(int id, string status) => GetCurrentService().SetSongRequestStatusAsync(id, status);
    public Task<int> GetQueuedSongRequestCountAsync() => GetCurrentService().GetQueuedSongRequestCountAsync();
    public Task<int> GetQueuedSongRequestCountByUserAsync(string requestedBy) => GetCurrentService().GetQueuedSongRequestCountByUserAsync(requestedBy);
    public Task<int> ClearSongRequestsAsync() => GetCurrentService().ClearSongRequestsAsync();
    public Task<int> UpdateSongRequestTitleAsync(string youtubeId, string title, int? durationSeconds) => GetCurrentService().UpdateSongRequestTitleAsync(youtubeId, title, durationSeconds);

    // AutoReplyRule operations
    public Task<IEnumerable<AutoReplyRule>> GetAutoReplyRulesAsync() => GetCurrentService().GetAutoReplyRulesAsync();
    public Task<IEnumerable<AutoReplyRule>> GetAutoReplyRulesByPlatformAndEventAsync(string platform, string eventType) => GetCurrentService().GetAutoReplyRulesByPlatformAndEventAsync(platform, eventType);
    public Task<AutoReplyRule?> GetAutoReplyRuleAsync(int id) => GetCurrentService().GetAutoReplyRuleAsync(id);
    public Task<int> SaveAutoReplyRuleAsync(AutoReplyRule rule) => GetCurrentService().SaveAutoReplyRuleAsync(rule);
    public Task DeleteAutoReplyRuleAsync(int id) => GetCurrentService().DeleteAutoReplyRuleAsync(id);
    public Task IncrementRuleTriggerCountAsync(int id) => GetCurrentService().IncrementRuleTriggerCountAsync(id);

    // Giveaway operations
    public Task<IEnumerable<Giveaway>> GetGiveawaysAsync() => GetCurrentService().GetGiveawaysAsync();
    public Task<Giveaway?> GetGiveawayAsync(Guid id) => GetCurrentService().GetGiveawayAsync(id);
    public Task<Giveaway?> GetActiveGiveawayAsync() => GetCurrentService().GetActiveGiveawayAsync();
    public Task SaveGiveawayAsync(Giveaway giveaway) => GetCurrentService().SaveGiveawayAsync(giveaway);
    public Task DeleteGiveawayAsync(Guid id) => GetCurrentService().DeleteGiveawayAsync(id);
    public Task<IEnumerable<GiveawayEntry>> GetGiveawayEntriesAsync(Guid giveawayId) => GetCurrentService().GetGiveawayEntriesAsync(giveawayId);
    public Task<GiveawayEntry?> GetGiveawayEntryAsync(Guid giveawayId, string username, string platform) => GetCurrentService().GetGiveawayEntryAsync(giveawayId, username, platform);
    public Task SaveGiveawayEntryAsync(GiveawayEntry entry) => GetCurrentService().SaveGiveawayEntryAsync(entry);
    public Task<int> GetGiveawayEntryCountAsync(Guid giveawayId) => GetCurrentService().GetGiveawayEntryCountAsync(giveawayId);
    public Task<int> GetGiveawayUniqueParticipantsAsync(Guid giveawayId) => GetCurrentService().GetGiveawayUniqueParticipantsAsync(giveawayId);
    public Task<IEnumerable<GiveawayEntry>> GetGiveawayEntriesForUserAsync(string username, string platform) => GetCurrentService().GetGiveawayEntriesForUserAsync(username, platform);

    // Poll operations
    public Task<IEnumerable<Poll>> GetPollsAsync() => GetCurrentService().GetPollsAsync();
    public Task<Poll?> GetPollAsync(Guid id) => GetCurrentService().GetPollAsync(id);
    public Task<Poll?> GetActivePollAsync() => GetCurrentService().GetActivePollAsync();
    public Task SavePollAsync(Poll poll) => GetCurrentService().SavePollAsync(poll);
    public Task DeletePollAsync(Guid id) => GetCurrentService().DeletePollAsync(id);
    public Task<IEnumerable<PollVote>> GetPollVotesAsync(Guid pollId) => GetCurrentService().GetPollVotesAsync(pollId);
    public Task<PollVote?> GetPollVoteAsync(Guid pollId, string username, string platform) => GetCurrentService().GetPollVoteAsync(pollId, username, platform);
    public Task SavePollVoteAsync(PollVote vote) => GetCurrentService().SavePollVoteAsync(vote);
    public Task<int> GetPollVoteCountAsync(Guid pollId) => GetCurrentService().GetPollVoteCountAsync(pollId);
    public Task<Dictionary<int, int>> GetPollVoteResultsAsync(Guid pollId) => GetCurrentService().GetPollVoteResultsAsync(pollId);

    // Watchtime operations
    public Task<UserWatchtime?> GetUserWatchtimeAsync(string username, string platform) => GetCurrentService().GetUserWatchtimeAsync(username, platform);
    public Task<IEnumerable<UserWatchtime>> GetAllUserWatchtimeAsync() => GetCurrentService().GetAllUserWatchtimeAsync();
    public Task<IEnumerable<UserWatchtime>> GetTopWatchtimeUsersAsync(int limit = 10) => GetCurrentService().GetTopWatchtimeUsersAsync(limit);
    public Task<IEnumerable<UserWatchtime>> GetActiveViewersAsync() => GetCurrentService().GetActiveViewersAsync();
    public Task SaveUserWatchtimeAsync(UserWatchtime watchtime) => GetCurrentService().SaveUserWatchtimeAsync(watchtime);
    public Task<int> GetTotalActiveViewersCountAsync() => GetCurrentService().GetTotalActiveViewersCountAsync();
    public Task ResetStreamSessionMinutesAsync() => GetCurrentService().ResetStreamSessionMinutesAsync();
    public Task DeactivateInactiveViewersAsync(DateTime inactiveSince) => GetCurrentService().DeactivateInactiveViewersAsync(inactiveSince);
    public Task<int> DeactivateAllViewersAsync() => GetCurrentService().DeactivateAllViewersAsync();
    public Task<bool> HasAnyActivityAsync(string username) => GetCurrentService().HasAnyActivityAsync(username);

    // Variable operations
    public Task<Variable?> GetVariableAsync(string id) => GetCurrentService().GetVariableAsync(id);
    public Task<Variable?> GetVariableByNameAsync(string name) => GetCurrentService().GetVariableByNameAsync(name);
    public Task<IEnumerable<Variable>> GetVariablesAsync() => GetCurrentService().GetVariablesAsync();
    public Task<IEnumerable<Variable>> GetVariablesByCategoryAsync(string category) => GetCurrentService().GetVariablesByCategoryAsync(category);
    public Task<IEnumerable<string>> GetVariableCategoriesAsync() => GetCurrentService().GetVariableCategoriesAsync();
    public Task SaveVariableAsync(Variable variable) => GetCurrentService().SaveVariableAsync(variable);
    public Task DeleteVariableAsync(string id) => GetCurrentService().DeleteVariableAsync(id);
    public Task UpdateVariableValueAsync(string name, string? value) => GetCurrentService().UpdateVariableValueAsync(name, value);

    // Mod system + platform earnings operations
    public Task SaveModActionAsync(ModAction action) => GetCurrentService().SaveModActionAsync(action);
    public Task<IEnumerable<ModAction>> GetModActionsAsync(int limit = 200) => GetCurrentService().GetModActionsAsync(limit);
    public Task<IEnumerable<ModAction>> GetModActionsForViewerAsync(string username, string userId, int limit = 100) => GetCurrentService().GetModActionsForViewerAsync(username, userId, limit);
    public Task SaveModRoleAssignmentAsync(ModRoleAssignment assignment) => GetCurrentService().SaveModRoleAssignmentAsync(assignment);
    public Task DeleteModRoleAssignmentAsync(string discordUserId) => GetCurrentService().DeleteModRoleAssignmentAsync(discordUserId);
    public Task<IEnumerable<ModRoleAssignment>> GetModRoleAssignmentsAsync() => GetCurrentService().GetModRoleAssignmentsAsync();
    public Task<ModRoleAssignment?> GetModRoleAssignmentAsync(string discordUserId) => GetCurrentService().GetModRoleAssignmentAsync(discordUserId);
    public Task SavePlatformEarningsAsync(PlatformEarnings earnings) => GetCurrentService().SavePlatformEarningsAsync(earnings);
    public Task<IEnumerable<PlatformEarnings>> GetPlatformEarningsAsync(string viewerId) => GetCurrentService().GetPlatformEarningsAsync(viewerId);
    public Task AddPlatformEarningsAsync(string viewerId, string platform, long earned, long spent) => GetCurrentService().AddPlatformEarningsAsync(viewerId, platform, earned, spent);

    // ===== Discord multi-bot: monitored channels, role→mod-tier mapping, OBS scene collections =====
    public Task<List<ConnectedChannel>> GetConnectedChannelsAsync(string botId) => GetCurrentService().GetConnectedChannelsAsync(botId);
    public Task<ConnectedChannel> UpsertConnectedChannelAsync(ConnectedChannel channel) => GetCurrentService().UpsertConnectedChannelAsync(channel);
    public Task DeleteConnectedChannelAsync(string botId, string channelId) => GetCurrentService().DeleteConnectedChannelAsync(botId, channelId);
    public Task<int> CountConnectedChannelsAsync(string botId) => GetCurrentService().CountConnectedChannelsAsync(botId);
    public Task<List<DiscordRoleTierAssignment>> GetRoleTierAssignmentsAsync(string botId) => GetCurrentService().GetRoleTierAssignmentsAsync(botId);
    public Task UpsertRoleTierAssignmentAsync(DiscordRoleTierAssignment assignment) => GetCurrentService().UpsertRoleTierAssignmentAsync(assignment);
    public Task DeleteRoleTierAssignmentAsync(string botId, string discordRoleId) => GetCurrentService().DeleteRoleTierAssignmentAsync(botId, discordRoleId);
    public Task<List<ObsSceneCollection>> GetObsSceneCollectionsAsync() => GetCurrentService().GetObsSceneCollectionsAsync();
    public Task<ObsSceneCollection?> GetObsSceneCollectionAsync(int id) => GetCurrentService().GetObsSceneCollectionAsync(id);
    public Task<ObsSceneCollection> SaveObsSceneCollectionAsync(ObsSceneCollection collection) => GetCurrentService().SaveObsSceneCollectionAsync(collection);
    public Task DeleteObsSceneCollectionAsync(int id) => GetCurrentService().DeleteObsSceneCollectionAsync(id);
}
