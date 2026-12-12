using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace VyralBot.UI.ViewModels;

/// <summary>
/// Legacy Twitch settings page, relabeled (issue #97): there is no separate
/// Twitch settings surface here — connection management lives on the
/// Connections page (PlatformsViewModel) and chat event settings in the
/// Chat hub (TwitchChatSettingsViewModel). The Settings → Platforms Twitch
/// card routes to Connections instead of this page.
/// </summary>
public partial class TwitchSettingsViewModel : ViewModelBase
{
    private readonly ILogger<TwitchSettingsViewModel> _logger;

    [ObservableProperty]
    private string _statusMessage = "Manage your Twitch connection in Connections (Home → Connections → Twitch); chat event settings are in the Chat hub.";

    public TwitchSettingsViewModel(ILogger<TwitchSettingsViewModel> logger)
    {
        _logger = logger;
    }

    public async Task InitializeAsync()
    {
        _logger.LogInformation("Initializing Twitch settings");
        await Task.CompletedTask;
    }
}
