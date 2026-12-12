using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.EventBus.Events;
using VyralBot.Data;
using VyralBot.Data.Entities;
using VyralBot.UI.Services;

namespace VyralBot.UI.ViewModels;

public partial class ChatHubViewModel : ViewModelBase, IDisposable
{
    private readonly ILogger<ChatHubViewModel> _logger;
    private readonly IServiceProvider _serviceProvider;
    private readonly IDataService _dataService;
    private readonly PlatformConnectionService _platformConnectionService;
    private readonly IEventBus _eventBus;

    // Live connection-state subscription (#171): the page must refresh its
    // tab statuses when a platform connects/disconnects while Chat Hub
    // stays open, not only at InitializeAsync. Stored so Dispose (called
    // by MainViewModel when navigating away — this VM is a DI singleton,
    // so its child-scope disposal alone would never run it) can drop it.
    private Guid? _platformConnectionSubscriptionId;

    [ObservableProperty]
    private string _selectedPlatform = "Twitch";

    [ObservableProperty]
    private bool _isTwitchConnected;

    [ObservableProperty]
    private bool _isKickConnected;

    [ObservableProperty]
    private bool _isYouTubeConnected;

    [ObservableProperty]
    private bool _isTikTokConnected;

    [ObservableProperty]
    private bool _isDiscordConnected;

    // Live-resolved status text per platform (see ResolveLiveStatus): the DB
    // row alone is never echoed as Connected (issue #131, same rule as #123).
    [ObservableProperty]
    private string _twitchStatus = "Not connected";

    [ObservableProperty]
    private string _kickStatus = "Not connected";

    [ObservableProperty]
    private string _youTubeStatus = "Not connected";

    [ObservableProperty]
    private string _tiktokStatus = "Coming Soon";

    [ObservableProperty]
    private string _discordStatus = "Not connected";

    [ObservableProperty]
    private TwitchChatSettingsViewModel? _twitchSettings;

    [ObservableProperty]
    private KickChatSettingsViewModel? _kickSettings;

    [ObservableProperty]
    private YoutubeChatSettingsViewModel? _youtubeSettings;

    [ObservableProperty]
    private TiktokChatSettingsViewModel? _tiktokSettings;

    [ObservableProperty]
    private DiscordChatSettingsViewModel? _discordSettings;

    [ObservableProperty]
    private bool _isCurrentPlatformConnected;

    /// <summary>Honest live status text for the selected tab ("Connected" / "Configured — not connected" / "Error — not connected" / "Not connected"; TikTok: "Coming Soon").</summary>
    [ObservableProperty]
    private string _currentPlatformStatus = "Not connected";

    [ObservableProperty]
    private ViewModelBase? _currentPlatformSettings;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string? _connectionActionMessage;

    public ChatHubViewModel(
        ILogger<ChatHubViewModel> logger,
        IServiceProvider serviceProvider,
        IDataService dataService,
        PlatformConnectionService platformConnectionService,
        IEventBus eventBus)
    {
        _logger = logger;
        _serviceProvider = serviceProvider;
        _dataService = dataService;
        _platformConnectionService = platformConnectionService;
        _eventBus = eventBus;
    }

    public async Task InitializeAsync()
    {
        try
        {
            _logger.LogInformation("Initializing ChatHub...");

            // Subscribe before the first load so no connection change is
            // missed while the page initializes, and so the tab statuses
            // track live connects/disconnects for as long as the page is
            // open (#171 — same pattern as ChatViewModel). Guarded: this
            // VM is a singleton re-initialized on every navigation, and
            // Dispose (navigation away) clears the id so the next visit
            // re-subscribes exactly once.
            if (_platformConnectionSubscriptionId == null)
            {
                _platformConnectionSubscriptionId = await _eventBus.SubscribeAsync<PlatformConnectionChangedEvent>(OnPlatformConnectionChangedAsync);
            }

            await LoadPlatformConnectionsAsync();

            TwitchSettings = _serviceProvider.GetRequiredService<TwitchChatSettingsViewModel>();
            KickSettings = _serviceProvider.GetRequiredService<KickChatSettingsViewModel>();
            YoutubeSettings = _serviceProvider.GetRequiredService<YoutubeChatSettingsViewModel>();
            TiktokSettings = _serviceProvider.GetRequiredService<TiktokChatSettingsViewModel>();
            DiscordSettings = _serviceProvider.GetRequiredService<DiscordChatSettingsViewModel>();

            await TwitchSettings.InitializeAsync();
            await KickSettings.InitializeAsync();
            await YoutubeSettings.InitializeAsync();
            await TiktokSettings.InitializeAsync();
            await DiscordSettings.InitializeAsync();

            UpdateCurrentPlatform();

            _logger.LogInformation("ChatHub initialized successfully");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error initializing ChatHub");
        }
    }

    private async Task LoadPlatformConnectionsAsync()
    {
        try
        {
            var twitch = await _dataService.GetPlatformByNameAsync("Twitch");
            (IsTwitchConnected, TwitchStatus) = ResolveLiveStatus("Twitch", twitch);

            var kick = await _dataService.GetPlatformByNameAsync("Kick");
            (IsKickConnected, KickStatus) = ResolveLiveStatus("Kick", kick);

            var youtube = await _dataService.GetPlatformByNameAsync("YouTube");
            (IsYouTubeConnected, YouTubeStatus) = ResolveLiveStatus("YouTube", youtube);

            // No TikTok pipeline exists: a legacy "Connected" row is not a
            // live connection and must not render as one (same rule as the
            // Platforms page).
            IsTikTokConnected = false;
            TiktokStatus = "Coming Soon";

            var discord = await _dataService.GetPlatformByNameAsync("Discord");
            (IsDiscordConnected, DiscordStatus) = ResolveLiveStatus("Discord", discord);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error loading platform connections");
        }
    }

    /// <summary>
    /// Resolves a tab's status from LIVE truth first
    /// (<see cref="PlatformConnectionService.IsPlatformConnected"/>), falling
    /// back to the persisted row only to distinguish "Configured — not
    /// connected" (credentials stored, service down / token expired) and
    /// "Error" from plain "Not connected". Mirrors
    /// PlatformsViewModel.ResolveLiveStatus (#123/#131) — the DB row's Status
    /// alone is never echoed as Connected.
    /// </summary>
    private (bool IsConnected, string Status) ResolveLiveStatus(string platformName, Platform? platform)
    {
        if (_platformConnectionService.IsPlatformConnected(platformName))
            return (true, "Connected");

        if (string.Equals(platform?.Status, "Error", StringComparison.OrdinalIgnoreCase))
            return (false, "Error — not connected");

        var isConfigured = platform != null && !string.IsNullOrEmpty(platform.AccessToken);
        return isConfigured
            ? (false, "Configured — not connected")
            : (false, "Not connected");
    }

    /// <summary>
    /// Refreshes the tab statuses from live truth whenever any platform's
    /// connection state changes (#171). Handlers run on the EventBus thread
    /// pool — marshal the observable-property writes to the UI thread (same
    /// pattern as MainViewModel.OnPlatformConnectionChangedAsync); when no
    /// WPF application exists (design-time/tests) run inline.
    /// </summary>
    private async Task OnPlatformConnectionChangedAsync(PlatformConnectionChangedEvent e)
    {
        _logger.LogInformation("Platform connection changed: {Platform} -> {Connected}", e.Platform, e.Connected);

        if (System.Windows.Application.Current is { } app)
        {
            await app.Dispatcher.InvokeAsync(async () =>
            {
                await LoadPlatformConnectionsAsync();
                UpdateCurrentPlatform();
            });
        }
        else
        {
            await LoadPlatformConnectionsAsync();
            UpdateCurrentPlatform();
        }
    }

    /// <summary>
    /// Drops the EventBus subscription so navigating away does not leak a
    /// handler per visit. MainViewModel calls this explicitly when it
    /// disposes the Chat Hub page: the VM is a DI singleton resolved via a
    /// child scope, and scope disposal never disposes singletons (same
    /// trap as Obs/Restream). The next InitializeAsync re-subscribes.
    /// </summary>
    public void Dispose()
    {
        if (_platformConnectionSubscriptionId is { } subscriptionId)
        {
            _eventBus.Unsubscribe(subscriptionId);
            _platformConnectionSubscriptionId = null;
        }
    }

    private void UpdateCurrentPlatform()
    {
        switch (SelectedPlatform)
        {
            case "Twitch":
                CurrentPlatformSettings = TwitchSettings;
                IsCurrentPlatformConnected = IsTwitchConnected;
                CurrentPlatformStatus = TwitchStatus;
                break;
            case "Kick":
                CurrentPlatformSettings = KickSettings;
                IsCurrentPlatformConnected = IsKickConnected;
                CurrentPlatformStatus = KickStatus;
                break;
            case "YouTube":
                CurrentPlatformSettings = YoutubeSettings;
                IsCurrentPlatformConnected = IsYouTubeConnected;
                CurrentPlatformStatus = YouTubeStatus;
                break;
            case "TikTok":
                CurrentPlatformSettings = TiktokSettings;
                IsCurrentPlatformConnected = IsTikTokConnected;
                CurrentPlatformStatus = TiktokStatus;
                break;
            case "Discord":
                CurrentPlatformSettings = DiscordSettings;
                IsCurrentPlatformConnected = IsDiscordConnected;
                CurrentPlatformStatus = DiscordStatus;
                break;
        }
    }

    [RelayCommand]
    private void SelectPlatform(string platform)
    {
        SelectedPlatform = platform;
    }

    /// <summary>
    /// Moderator shortcut chip: publishes a NavigateToPageEvent so MainViewModel
    /// routes to the Moderator page (same embedded-surface pattern as the chat
    /// quick-actions popup) without holding a MainViewModel reference.
    /// </summary>
    [RelayCommand]
    private void NavigateToModerator()
    {
        try
        {
            if (_serviceProvider.GetService<IEventBus>() is { } eventBus)
            {
                _ = eventBus.PublishAsync(new NavigateToPageEvent { PageKey = AppPages.Moderator, Source = "System" });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to publish NavigateToPageEvent for the Moderator page");
        }
    }

    /// <summary>True when the selected platform supports connect/disconnect from here (TikTok is not implemented yet).</summary>
    public bool IsCurrentPlatformManageable => SelectedPlatform is "Twitch" or "Kick" or "YouTube" or "Discord";

    /// <summary>
    /// True when the selected platform has a chat pipeline VyralBot can actually read and
    /// send through (Twitch/Kick/YouTube/Discord do; TikTok has no chat service at all).
    /// Gates the Chat Hub settings controls so they never imply live TikTok behavior.
    /// </summary>
    public bool IsCurrentPlatformChatAvailable => SelectedPlatform is not "TikTok";

    /// <summary>True when the selected platform supports manual OAuth token refresh (YouTube refreshes on connect; Discord bot tokens don't expire).</summary>
    public bool CanRefreshCurrentPlatformTokens => SelectedPlatform is "Twitch" or "Kick";

    /// <summary>Tab highlight flags — RadioButton.IsChecked needs a bool; SelectedPlatform is a string.</summary>
    public bool IsTwitchSelected => string.Equals(SelectedPlatform, "Twitch", StringComparison.Ordinal);

    public bool IsKickSelected => string.Equals(SelectedPlatform, "Kick", StringComparison.Ordinal);

    public bool IsYouTubeSelected => string.Equals(SelectedPlatform, "YouTube", StringComparison.Ordinal);

    public bool IsTiktokSelected => string.Equals(SelectedPlatform, "TikTok", StringComparison.Ordinal);

    public bool IsDiscordSelected => string.Equals(SelectedPlatform, "Discord", StringComparison.Ordinal);

    [RelayCommand]
    private async Task ConnectCurrentPlatformAsync()
    {
        await RunConnectionActionAsync(() => _platformConnectionService.ConnectAsync(SelectedPlatform, refreshTokensFirst: true));
    }

    [RelayCommand]
    private async Task DisconnectCurrentPlatformAsync()
    {
        await RunConnectionActionAsync(() => _platformConnectionService.DisconnectAsync(SelectedPlatform));
    }

    [RelayCommand]
    private async Task RefreshCurrentPlatformTokensAsync()
    {
        await RunConnectionActionAsync(() => _platformConnectionService.RefreshTokensAsync(SelectedPlatform));
    }

    private async Task RunConnectionActionAsync(Func<Task<(bool Success, string Message)>> action)
    {
        if (IsBusy || !IsCurrentPlatformManageable)
        {
            return;
        }

        try
        {
            IsBusy = true;
            ConnectionActionMessage = null;

            var (success, message) = await action();
            ConnectionActionMessage = message;
            _logger.LogInformation("ChatHub {Platform} action: {Message}", SelectedPlatform, message);

            await LoadPlatformConnectionsAsync();
            UpdateCurrentPlatform();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ChatHub connection action failed for {Platform}", SelectedPlatform);
            ConnectionActionMessage = $"Action failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnSelectedPlatformChanged(string value)
    {
        UpdateCurrentPlatform();
        OnPropertyChanged(nameof(IsCurrentPlatformManageable));
        OnPropertyChanged(nameof(IsCurrentPlatformChatAvailable));
        OnPropertyChanged(nameof(CanRefreshCurrentPlatformTokens));
        OnPropertyChanged(nameof(IsTwitchSelected));
        OnPropertyChanged(nameof(IsKickSelected));
        OnPropertyChanged(nameof(IsYouTubeSelected));
        OnPropertyChanged(nameof(IsTiktokSelected));
        OnPropertyChanged(nameof(IsDiscordSelected));
        ConnectionActionMessage = null;
    }
}
