using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Threading;
using System.Threading.Tasks;
using VyralBot.Core.Services.Chat;

namespace VyralBot.UI.ViewModels;

public partial class KickChatSettingsViewModel : ViewModelBase
{
    private readonly ILogger<KickChatSettingsViewModel> _logger;
    private readonly IChatEventSettingsService _eventSettingsService;

    [ObservableProperty]
    private bool _isChatEnabled;

    [ObservableProperty]
    private bool _autoStartChat;

    [ObservableProperty]
    private bool _autoRepliesEnabled = true;

    [ObservableProperty]
    private string _status = "";

    // #510: bumped whenever a new status message is shown. A delayed clear
    // only clears while the generation it captured is still current, so an
    // earlier save's pending clear cannot erase a later save's message early.
    private int _statusGeneration;

    partial void OnStatusChanged(string value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            Interlocked.Increment(ref _statusGeneration);
        }
    }

    // Follow Event Settings
    [ObservableProperty]
    private bool _showFollowsInChat = true;

    [ObservableProperty]
    private bool _followAutoReplyEnabled = false;

    [ObservableProperty]
    private string _followAutoReplyMessage = "Thanks for the follow {username}! Welcome to the stream!";

    // Subscribe Event Settings
    [ObservableProperty]
    private bool _showSubscribesInChat = true;

    [ObservableProperty]
    private bool _subscribeAutoReplyEnabled = false;

    [ObservableProperty]
    private string _subscribeAutoReplyMessage = "Thanks for subscribing {username}! 🎉";

    // Gift Sub Event Settings
    [ObservableProperty]
    private bool _showGiftSubsInChat = true;

    [ObservableProperty]
    private bool _giftSubAutoReplyEnabled = false;

    [ObservableProperty]
    private string _giftSubAutoReplyMessage = "Thank you {gifter} for gifting {count} subs! 🎁";

    // Host Event Settings
    [ObservableProperty]
    private bool _showHostsInChat = true;

    [ObservableProperty]
    private bool _hostAutoReplyEnabled = false;

    [ObservableProperty]
    private string _hostAutoReplyMessage = "Thanks for the host {hoster}!";

    // Kicks Gifted Event Settings
    [ObservableProperty]
    private bool _showKicksGiftedInChat = true;

    [ObservableProperty]
    private bool _kicksGiftedAutoReplyEnabled = false;

    [ObservableProperty]
    private string _kicksGiftedAutoReplyMessage = "Thanks {sender} for the {amount} kicks!";

    // Reward Redeemed Event Settings
    [ObservableProperty]
    private bool _showRewardsInChat = true;

    [ObservableProperty]
    private bool _rewardAutoReplyEnabled = false;

    [ObservableProperty]
    private string _rewardAutoReplyMessage = "{username} redeemed {reward}!";

    // Stream Status Event Settings
    [ObservableProperty]
    private bool _showStreamStatusInChat = true;

    // Display preferences (badges/timestamps/compact) shared with the
    // YouTube/TikTok/Twitch/Discord quick-settings cards
    [ObservableProperty]
    private bool _showBadges = true;

    [ObservableProperty]
    private bool _showTimestamps;

    [ObservableProperty]
    private bool _compactMode;

    public KickChatSettingsViewModel(
        ILogger<KickChatSettingsViewModel> logger,
        IChatEventSettingsService eventSettingsService,
        VyralBot.Data.IDataService? dataService = null)
    {
        _logger = logger;
        _eventSettingsService = eventSettingsService;
        _dataService = dataService
            ?? App.ServiceProvider?.GetRequiredService<VyralBot.Data.IDataService>();
    }

    private readonly VyralBot.Data.IDataService? _dataService;
    private bool _isInitialized;

    public async Task InitializeAsync()
    {
        try
        {
            _logger.LogInformation("Loading Kick chat event settings...");

            // Load the chat routing + auto-start flags from the platform row
            if (_dataService != null)
            {
                var platform = await _dataService.GetPlatformByNameAsync("Kick");
                if (platform != null)
                {
                    _isInitialized = false;
                    IsChatEnabled = platform.KickChatEnabled;
                    AutoStartChat = platform.KickChatAutoStart;
                    _isInitialized = true;
                }
                else
                {
                    _isInitialized = true;
                }
            }
            else
            {
                _isInitialized = true;
            }

            // Load the auto-replies master toggle from config (default true).
            // Shares the "Kick.AutoRepliesEnabled" key with KickSettingsViewModel's
            // quick-settings toggle so both UIs stay in sync.
            if (_dataService != null)
            {
                _isInitialized = false;
                var storedAutoReplies = await _dataService.GetConfigValueAsync(AutoRepliesEnabledKey);
                AutoRepliesEnabled = !bool.TryParse(storedAutoReplies, out var autoRepliesEnabled) || autoRepliesEnabled;
                var storedShowBadges = await _dataService.GetConfigValueAsync(ShowBadgesKey);
                ShowBadges = !bool.TryParse(storedShowBadges, out var showBadges) || showBadges;
                var storedShowTimestamps = await _dataService.GetConfigValueAsync(ShowTimestampsKey);
                ShowTimestamps = bool.TryParse(storedShowTimestamps, out var showTimestamps) && showTimestamps;
                var storedCompactMode = await _dataService.GetConfigValueAsync(CompactModeKey);
                CompactMode = bool.TryParse(storedCompactMode, out var compactMode) && compactMode;
                _isInitialized = true;
            }

            // Load Follow settings
            var followSettings = await _eventSettingsService.GetSettingAsync("Kick", "Follow");
            if (followSettings != null)
            {
                ShowFollowsInChat = followSettings.ShowInChat;
                FollowAutoReplyEnabled = followSettings.AutoReplyEnabled;
                FollowAutoReplyMessage = followSettings.AutoReplyMessage ?? "Thanks for the follow {username}! Welcome to the stream!";
            }

            // Load Subscribe settings
            var subscribeSettings = await _eventSettingsService.GetSettingAsync("Kick", "Subscribe");
            if (subscribeSettings != null)
            {
                ShowSubscribesInChat = subscribeSettings.ShowInChat;
                SubscribeAutoReplyEnabled = subscribeSettings.AutoReplyEnabled;
                SubscribeAutoReplyMessage = subscribeSettings.AutoReplyMessage ?? "Thanks for subscribing {username}! 🎉";
            }

            // Load Gift Sub settings
            var giftSubSettings = await _eventSettingsService.GetSettingAsync("Kick", "GiftSub");
            if (giftSubSettings != null)
            {
                ShowGiftSubsInChat = giftSubSettings.ShowInChat;
                GiftSubAutoReplyEnabled = giftSubSettings.AutoReplyEnabled;
                GiftSubAutoReplyMessage = giftSubSettings.AutoReplyMessage ?? "Thank you {gifter} for gifting {count} subs! 🎁";
            }

            // Load Host settings
            var hostSettings = await _eventSettingsService.GetSettingAsync("Kick", "Host");
            if (hostSettings != null)
            {
                ShowHostsInChat = hostSettings.ShowInChat;
                HostAutoReplyEnabled = hostSettings.AutoReplyEnabled;
                HostAutoReplyMessage = hostSettings.AutoReplyMessage ?? "Thanks for the host {hoster}!";
            }

            // Load Kicks Gifted settings
            var kicksGiftedSettings = await _eventSettingsService.GetSettingAsync("Kick", "KicksGifted");
            if (kicksGiftedSettings != null)
            {
                ShowKicksGiftedInChat = kicksGiftedSettings.ShowInChat;
                KicksGiftedAutoReplyEnabled = kicksGiftedSettings.AutoReplyEnabled;
                KicksGiftedAutoReplyMessage = kicksGiftedSettings.AutoReplyMessage ?? "Thanks {sender} for the {amount} kicks!";
            }

            // Load Reward Redeemed settings
            var rewardSettings = await _eventSettingsService.GetSettingAsync("Kick", "RewardRedeemed");
            if (rewardSettings != null)
            {
                ShowRewardsInChat = rewardSettings.ShowInChat;
                RewardAutoReplyEnabled = rewardSettings.AutoReplyEnabled;
                RewardAutoReplyMessage = rewardSettings.AutoReplyMessage ?? "{username} redeemed {reward}!";
            }

            // Load Stream Status settings
            var streamStatusSettings = await _eventSettingsService.GetSettingAsync("Kick", "StreamStatus");
            if (streamStatusSettings != null)
            {
                ShowStreamStatusInChat = streamStatusSettings.ShowInChat;
            }

            _logger.LogInformation("Kick chat event settings loaded successfully");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load Kick chat event settings");
            Status = "Failed to load settings";
        }
    }

    partial void OnIsChatEnabledChanged(bool value)
    {
        if (_isInitialized && _dataService != null)
        {
            _ = PersistKickFlagsAsync(chatEnabled: value, autoStart: null);
        }
    }

    partial void OnAutoStartChatChanged(bool value)
    {
        if (_isInitialized && _dataService != null)
        {
            _ = PersistKickFlagsAsync(chatEnabled: null, autoStart: value);
        }
    }

    partial void OnAutoRepliesEnabledChanged(bool value)
    {
        if (_isInitialized && _dataService != null)
        {
            _ = PersistAutoRepliesEnabledAsync(value);
        }
    }

    partial void OnShowBadgesChanged(bool value)
    {
        if (_isInitialized && _dataService != null)
        {
            _ = PersistDisplayFlagAsync(ShowBadgesKey, value);
        }
    }

    partial void OnShowTimestampsChanged(bool value)
    {
        if (_isInitialized && _dataService != null)
        {
            _ = PersistDisplayFlagAsync(ShowTimestampsKey, value);
        }
    }

    partial void OnCompactModeChanged(bool value)
    {
        if (_isInitialized && _dataService != null)
        {
            _ = PersistDisplayFlagAsync(CompactModeKey, value);
        }
    }

    /// <summary>Persists a chat display preference (badges/timestamps/compact) to config.</summary>
    private async Task PersistDisplayFlagAsync(string key, bool value)
    {
        try
        {
            await _dataService!.SetConfigValueAsync(key, value.ToString());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error persisting Kick chat display flag {Key}", key);
        }
    }

    /// <summary>Config key backing the auto-replies master toggle (read by ChatViewModel's Kick event handlers). Shared with KickSettingsViewModel.</summary>
    private const string AutoRepliesEnabledKey = "Kick.AutoRepliesEnabled";

    private const string ShowBadgesKey = "Kick.ShowBadges";
    private const string ShowTimestampsKey = "Kick.ShowTimestamps";
    private const string CompactModeKey = "Kick.CompactMode";

    /// <summary>Persists the auto-replies master toggle to config.</summary>
    private async Task PersistAutoRepliesEnabledAsync(bool value)
    {
        try
        {
            await _dataService!.SetConfigValueAsync(AutoRepliesEnabledKey, value.ToString());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error persisting Kick auto-replies master toggle");
        }
    }

    /// <summary>
    /// Persists the KickChatEnabled / KickChatAutoStart platform flags (the auto-start
    /// flag is consumed at app launch by MainViewModel's startup auto-connect).
    /// </summary>
    private async Task PersistKickFlagsAsync(bool? chatEnabled, bool? autoStart)
    {
        try
        {
            var platform = await _dataService!.GetPlatformByNameAsync("Kick");
            if (platform != null)
            {
                if (chatEnabled.HasValue) platform.KickChatEnabled = chatEnabled.Value;
                if (autoStart.HasValue) platform.KickChatAutoStart = autoStart.Value;
                platform.UpdatedAt = DateTime.UtcNow;
                await _dataService.SavePlatformAsync(platform);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error persisting Kick chat flags");
        }
    }

    /// <summary>
    /// Mirrors a saved ChatEventSetting's sound fields into the EventSound_/EventVolume_
    /// config keys SoundService reads for real playback: the file name (empty string
    /// disables) and an invariant 0..1 volume string. Rows without a sound file are
    /// skipped so mappings made on the Sounds page are never cleared from here.
    /// </summary>
    private async Task PersistEventSoundConfigAsync(string playbackEventType, VyralBot.Data.Entities.ChatEventSetting setting)
    {
        if (_dataService == null)
        {
            return;
        }

        try
        {
            if (string.IsNullOrWhiteSpace(setting.SoundFile))
            {
                return;
            }

            await _dataService.SetConfigValueAsync($"EventSound_Kick_{playbackEventType}", setting.SoundEnabled ? setting.SoundFile : string.Empty);
            await _dataService.SetConfigValueAsync(
                $"EventVolume_Kick_{playbackEventType}",
                (Math.Clamp(setting.SoundVolume, 0, 100) / 100.0).ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist the event sound config for Kick/{EventType}", playbackEventType);
        }
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        try
        {
            _logger.LogInformation("Saving Kick chat event settings...");

            // Save the auto-replies master toggle + display prefs (mirrors the
            // toggles' own persist paths)
            if (_dataService != null)
            {
                await PersistAutoRepliesEnabledAsync(AutoRepliesEnabled);
                await PersistDisplayFlagAsync(ShowBadgesKey, ShowBadges);
                await PersistDisplayFlagAsync(ShowTimestampsKey, ShowTimestamps);
                await PersistDisplayFlagAsync(CompactModeKey, CompactMode);
            }

            // Save Follow settings
            var followSetting = await _eventSettingsService.GetSettingAsync("Kick", "Follow") ?? new VyralBot.Data.Entities.ChatEventSetting { Platform = "Kick", EventType = "Follow" };
            followSetting.ShowInChat = ShowFollowsInChat;
            followSetting.AutoReplyEnabled = FollowAutoReplyEnabled;
            followSetting.AutoReplyMessage = FollowAutoReplyMessage;
            await _eventSettingsService.SaveSettingAsync(followSetting);
            await PersistEventSoundConfigAsync("follow", followSetting);

            // Save Subscribe settings
            var subscribeSetting = await _eventSettingsService.GetSettingAsync("Kick", "Subscribe") ?? new VyralBot.Data.Entities.ChatEventSetting { Platform = "Kick", EventType = "Subscribe" };
            subscribeSetting.ShowInChat = ShowSubscribesInChat;
            subscribeSetting.AutoReplyEnabled = SubscribeAutoReplyEnabled;
            subscribeSetting.AutoReplyMessage = SubscribeAutoReplyMessage;
            await _eventSettingsService.SaveSettingAsync(subscribeSetting);
            await PersistEventSoundConfigAsync("subscribe", subscribeSetting);

            // Save Gift Sub settings
            var giftSubSetting = await _eventSettingsService.GetSettingAsync("Kick", "GiftSub") ?? new VyralBot.Data.Entities.ChatEventSetting { Platform = "Kick", EventType = "GiftSub" };
            giftSubSetting.ShowInChat = ShowGiftSubsInChat;
            giftSubSetting.AutoReplyEnabled = GiftSubAutoReplyEnabled;
            giftSubSetting.AutoReplyMessage = GiftSubAutoReplyMessage;
            await _eventSettingsService.SaveSettingAsync(giftSubSetting);
            await PersistEventSoundConfigAsync("giftsub", giftSubSetting);

            // Save Host settings
            var hostSetting = await _eventSettingsService.GetSettingAsync("Kick", "Host") ?? new VyralBot.Data.Entities.ChatEventSetting { Platform = "Kick", EventType = "Host" };
            hostSetting.ShowInChat = ShowHostsInChat;
            hostSetting.AutoReplyEnabled = HostAutoReplyEnabled;
            hostSetting.AutoReplyMessage = HostAutoReplyMessage;
            await _eventSettingsService.SaveSettingAsync(hostSetting);
            await PersistEventSoundConfigAsync("host", hostSetting);

            // Save Kicks Gifted settings
            var kicksGiftedSetting = await _eventSettingsService.GetSettingAsync("Kick", "KicksGifted") ?? new VyralBot.Data.Entities.ChatEventSetting { Platform = "Kick", EventType = "KicksGifted" };
            kicksGiftedSetting.ShowInChat = ShowKicksGiftedInChat;
            kicksGiftedSetting.AutoReplyEnabled = KicksGiftedAutoReplyEnabled;
            kicksGiftedSetting.AutoReplyMessage = KicksGiftedAutoReplyMessage;
            await _eventSettingsService.SaveSettingAsync(kicksGiftedSetting);
            await PersistEventSoundConfigAsync("kicks_gifted", kicksGiftedSetting);

            // Save Reward Redeemed settings
            var rewardSetting = await _eventSettingsService.GetSettingAsync("Kick", "RewardRedeemed") ?? new VyralBot.Data.Entities.ChatEventSetting { Platform = "Kick", EventType = "RewardRedeemed" };
            rewardSetting.ShowInChat = ShowRewardsInChat;
            rewardSetting.AutoReplyEnabled = RewardAutoReplyEnabled;
            rewardSetting.AutoReplyMessage = RewardAutoReplyMessage;
            await _eventSettingsService.SaveSettingAsync(rewardSetting);
            await PersistEventSoundConfigAsync("redemption", rewardSetting);

            // Save Stream Status settings
            var streamStatusSetting = await _eventSettingsService.GetSettingAsync("Kick", "StreamStatus") ?? new VyralBot.Data.Entities.ChatEventSetting { Platform = "Kick", EventType = "StreamStatus" };
            streamStatusSetting.ShowInChat = ShowStreamStatusInChat;
            streamStatusSetting.AutoReplyEnabled = false;
            streamStatusSetting.AutoReplyMessage = null;
            await _eventSettingsService.SaveSettingAsync(streamStatusSetting);

            _logger.LogInformation("Kick chat event settings saved successfully");
            Status = "Settings saved!";
            await ClearStatusAfterDelayAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save Kick chat event settings");
            Status = "Failed to save settings";
        }
    }

    private async Task ClearStatusAfterDelayAsync()
    {
        // #510: stamp this clear with a fresh generation. Incrementing here
        // (not only in OnStatusChanged) matters when a later save sets the
        // SAME message text: the property setter is then a no-op and no
        // change hook fires, but this save must still supersede any earlier
        // save's pending clear.
        var generation = Interlocked.Increment(ref _statusGeneration);
        await Task.Delay(2000);
        if (Volatile.Read(ref _statusGeneration) == generation)
        {
            Status = "";
        }
    }
}
