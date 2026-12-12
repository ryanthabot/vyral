using Microsoft.Extensions.Logging;
using VyralBot.Data;
using VyralBot.Api.Services;
using VyralBot.Core.Services.ProcessManagement;
using System;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;

namespace VyralBot.UI.ViewModels;

/// <summary>
/// Ngrok Setup wizard - standalone setup for ngrok integration
/// </summary>
public partial class NgrokSetupWizardViewModel : BaseOAuthSetupViewModel
{
    // Configuration Properties
    public override string WizardTitle => "Ngrok Setup";
    public override string PlatformName => "Ngrok";
    public override string Step1Title => "Step 1: Install Ngrok";
    public override string Step1ButtonText => "DOWNLOAD FROM MICROSOFT STORE";
    public override string Step2Title => "Step 2: Sign in to ngrok";
    public override string Step2ButtonText => "OPEN NGROK SIGN IN";
    public override string Step3Title => "Step 3: Access ngrok Dashboard";
    public override string Step3ButtonText => "OPEN NGROK DASHBOARD";
    public override string Step4Title => "Step 4: Verify Ngrok Setup";

    // Ngrok-specific properties
    [ObservableProperty]
    private bool _isNgrokInstalled = false;
    
    [ObservableProperty]
    private string _statusMessage = "";
    
    [ObservableProperty]
    private bool _tokenSaved = false;
    
    [ObservableProperty]
    private bool _testPassed = false;
    
    [ObservableProperty]
    private bool _isTesting = false;
    
    [ObservableProperty]
    private string _publicUrl = "";

    private string? _savedNgrokAuth;

    private readonly NgrokService _ngrokService;
    private readonly WebServerService _webServerService;
    private readonly IProcessManager _processManager;
    private readonly IServiceProvider _serviceProvider;

    public NgrokSetupWizardViewModel(
        ILogger<NgrokSetupWizardViewModel> logger,
        IDataService dataService,
        NgrokService ngrokService,
        WebServerService webServerService,
        IProcessManager processManager,
        IServiceProvider serviceProvider)
        : base(logger, dataService)
    {
        _ngrokService = ngrokService;
        _webServerService = webServerService;
        _processManager = processManager;
        _serviceProvider = serviceProvider;
        _ = CheckInstallationAsync();
        _ = RestoreSavedTokenAsync();
    }

    // Ngrok Step 1 Commands — store deep link goes through the tracked
    // ProcessManager like every other external process (zero-orphans rule).
    [RelayCommand]
    private async Task OpenStep1ExternalAsync()
    {
        try
        {
            _logger.LogInformation("Opening Microsoft Store for ngrok download");
            await _processManager.StartProcessAsync(new ProcessStartInfo
            {
                FileName = "ms-windows-store://pdp/?productid=9MVS1J51GMK6",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open Microsoft Store");
        }
    }

    [RelayCommand]
    private async Task CheckInstallationAsync()
    {
        try
        {
            // Same tracked-process + bounded-5s probe as
            // WebServerSettingsViewModel.ProbeNgrokVersionAsync: both pipes
            // are captured into pumps BEFORE the wait and the post-exit
            // drain shares the same deadline, because the ProcessManager
            // disposes exited processes (OnProcessExited) and a grandchild
            // holding a pipe open must not hang the check (issue #104).
            var (stdout, timedOut) = await ProbeNgrokVersionAsync();

            if (timedOut)
            {
                IsNgrokInstalled = false;
                StatusMessage = "Ngrok version check timed out — is ngrok responding?";
                return;
            }

            if (stdout is not null && stdout.Contains("ngrok version", StringComparison.OrdinalIgnoreCase))
            {
                IsNgrokInstalled = true;
                StatusMessage = $"✓ Ngrok is installed: {stdout.Trim()}";
                _logger.LogInformation("Ngrok installation verified");
            }
            else
            {
                IsNgrokInstalled = false;
                StatusMessage = "Ngrok is not installed or not in PATH";
            }
        }
        catch (Exception ex)
        {
            IsNgrokInstalled = false;
            StatusMessage = "Ngrok is not installed";
            _logger.LogDebug(ex, "Ngrok not found");
        }
    }

    /// <summary>
    /// Runs `ngrok version` through the tracked ProcessManager. Returns the
    /// captured stdout (null when ngrok could not be started) and whether
    /// the probe process itself hung past the 5s budget. Nothing is read
    /// from the Process after the wait — it is disposed on exit.
    /// </summary>
    private async Task<(string? Stdout, bool TimedOut)> ProbeNgrokVersionAsync()
    {
        Process process;
        try
        {
            process = await _processManager.StartProcessAsync(new ProcessStartInfo
            {
                FileName = "ngrok",
                Arguments = "version",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return (null, false);
        }

        var pid = process.Id;
        var stdoutBuffer = new StringBuilder();
        var bufferLock = new object();
        var outputPump = PumpProbeLinesAsync(process.StandardOutput, stdoutBuffer, bufferLock);
        var errorPump = PumpProbeLinesAsync(process.StandardError, null, null);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await KillProbeQuietlyAsync(pid).ConfigureAwait(false);
            await ObserveProbePumpsQuietlyAsync(outputPump, errorPump).ConfigureAwait(false);
            return (null, true);
        }

        try
        {
            await Task.WhenAll(outputPump, errorPump).WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await KillProbeQuietlyAsync(pid).ConfigureAwait(false);
            await ObserveProbePumpsQuietlyAsync(outputPump, errorPump).ConfigureAwait(false);
        }

        lock (bufferLock)
        {
            return (stdoutBuffer.ToString(), false);
        }
    }

    /// <summary>Drains one probe pipe line by line until EOF, optionally capturing stdout.</summary>
    private static async Task PumpProbeLinesAsync(StreamReader reader, StringBuilder? capture, object? captureLock)
    {
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                if (capture is not null)
                {
                    lock (captureLock!)
                    {
                        capture.AppendLine(line);
                    }
                }
            }
        }
        catch (Exception)
        {
            // Pipe torn down (process killed / disposed) — the pump is done.
        }
    }

    private async Task KillProbeQuietlyAsync(int pid)
    {
        try
        {
            await _processManager.KillProcessAsync(pid, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Already gone / untracked after exit — nothing to reap.
        }
    }

    private static async Task ObserveProbePumpsQuietlyAsync(params Task[] pumps)
    {
        try
        {
            await Task.WhenAll(pumps).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Timeout or teardown race — the pumps swallow their own exits.
        }
    }

    // Ngrok Step 3 Command - Single auth token save
    [RelayCommand]
    private void SaveAuthToken()
    {
        ModalTitle = "Save Auth Token";
        ModalDescription = "Copy your authentication token from the ngrok dashboard and paste it below.";
        ModalInput = "";
        _modalSaveAction = async (value) =>
        {
            await Task.CompletedTask;
            _savedNgrokAuth = value.Trim(); // Store in memory only
            TokenSaved = true;
            _logger.LogInformation("Ngrok auth token saved to memory");
        };
        ShowModal = true;
    }

    // Ngrok Step 3 Command - Open dashboard in WebView2
    [RelayCommand]
    private async Task OpenStep3BrowserAsync()
    {
        _logger.LogInformation("Opening ngrok dashboard in Step 3");
        
        try
        {
            OnWebView2InitializeRequested();
            _logger.LogInformation("WebView2 initialization requested for Step 3, waiting...");
            await Task.Delay(1000);
            
            if (WebView2?.CoreWebView2 != null)
            {
                ShowModal = false;
                ShowBrowser = true;
                WebView2.CoreWebView2.Navigate("https://dashboard.ngrok.com/get-started/your-authtoken");
                _logger.LogInformation("Navigated to ngrok auth token page");
            }
            else
            {
                _logger.LogWarning("WebView2 not initialized after event for Step 3");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to navigate WebView2 in Step 3");
        }
    }

    protected override string GetStep1Url()
    {
        // Step 1 doesn't use WebView2 anymore - it's installation check
        return "";
    }

    protected override string GetStep2Url()
    {
        return "https://dashboard.ngrok.com/login";
    }

    protected override async Task SaveCredentialsAsync(string clientId, string clientSecret)
    {
        // Ngrok does not use OAuth client credentials. The auth token is collected
        // separately (SaveAuthToken) and persisted via NgrokService - nothing to
        // write to environment variables (see KI-22 in the known issues ledger).
        await Task.CompletedTask;
    }

    protected override async Task LoadCredentialsAsync()
    {
        // No OAuth client credentials for ngrok — reload the saved auth token
        // (same per-profile store OnCompleteSetupAsync writes via NgrokService)
        // so the wizard reflects the persisted state.
        await RestoreSavedTokenAsync();
    }

    /// <summary>
    /// Reads the auth token back from the per-profile credentials file via
    /// NgrokService and mirrors it into <see cref="_savedNgrokAuth"/> (so
    /// TestConnection works on a reopened wizard) and <see cref="TokenSaved"/>
    /// (so the UI shows the saved state). The token value is never logged.
    /// </summary>
    private async Task RestoreSavedTokenAsync()
    {
        try
        {
            await _ngrokService.LoadAuthTokenAsync();
            var saved = _ngrokService.AuthToken;
            _savedNgrokAuth = string.IsNullOrWhiteSpace(saved) ? null : saved;
            TokenSaved = _savedNgrokAuth is not null;
            if (TokenSaved)
            {
                _logger.LogInformation("Ngrok auth token restored from profile credentials ({Length} chars)", _savedNgrokAuth!.Length);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to restore the saved ngrok auth token");
        }
    }

    protected override async Task OnCompleteSetupAsync()
    {
        _logger.LogInformation("Saving ngrok auth token to JSON file after successful test");

        if (!string.IsNullOrEmpty(_savedNgrokAuth))
        {
            try
            {
                // Save to JSON file via NgrokService. Deliberately NOT running
                // `ngrok config add-authtoken <token>`: the token would sit on a
                // machine-readable command line (Task Manager / WMI) and be
                // duplicated into a second config file. NgrokService is the
                // single source of truth and passes --authtoken at tunnel start.
                await _ngrokService.SaveAuthTokenAsync(_savedNgrokAuth);
                _logger.LogInformation("Ngrok auth token saved to the per-profile credentials file");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save ngrok credentials");
            }
        }
        else
        {
            _logger.LogWarning("No auth token to save");
        }
    }

    protected override string BuildAuthorizationUrl()
    {
        if (string.IsNullOrEmpty(_savedClientId))
            return "";
        
        return $"https://dashboard.ngrok.com/oauth/authorize?client_id={_savedClientId}&redirect_uri=http://localhost:3000&response_type=code&scope=openid%20email%20profile";
    }

    protected override async Task<(string AccessToken, string RefreshToken, string Username)?> HandleOAuthCallbackAsync(string url)
    {
        await Task.CompletedTask;
        // Ngrok implementation - return dummy values for now
        return ("ngrok_access_token", "ngrok_refresh_token", "NgrokUser");
    }

    protected override void OnFinishSetup()
    {
        // Reset ngrok-specific state
        _savedNgrokAuth = null;
        TokenSaved = false;
        TestPassed = false;
        IsTesting = false;
        IsNgrokInstalled = false;
        StatusMessage = "";
        PublicUrl = "";
        TestMessageStatus = "Click 'TEST CONNECTION' to verify the connection";
        
        _logger.LogInformation("Ngrok wizard state reset, disposing Settings");

        // Dispose SettingsViewModel so it reloads with the completed ngrok setup.
        // Deliberately do NOT navigate here: SetupCompleted (fired right after this)
        // already makes MainViewModel navigate, and a second navigation here would
        // race with it.
        var mainViewModel = _serviceProvider.GetService<MainViewModel>();
        if (mainViewModel != null)
        {
            mainViewModel.DisposeSettingsViewModel();
            _logger.LogInformation("SettingsViewModel disposed - navigation handled by the SetupCompleted handler");
        }
    }

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        IsTesting = true;
        TestPassed = false;
        await SendTestMessageAsync();
        TestPassed = TestMessageStatus.Contains("✓");
        IsTesting = false;
    }

    [RelayCommand]
    private void CopyPublicUrl()
    {
        if (string.IsNullOrWhiteSpace(PublicUrl))
            return;

        try
        {
            System.Windows.Clipboard.SetText(PublicUrl);
            _logger.LogInformation("Ngrok public URL copied to clipboard");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to copy ngrok public URL to clipboard");
        }
    }

    protected override async Task SendTestMessageAsync()
    {
        _logger.LogInformation("Testing ngrok connection");

        StatusMessage = "⏳ Validating auth token...";
        TestMessageStatus = StatusMessage;

        // Both services are singletons that may already be serving live
        // webhooks; remember what was running before the test so cleanup
        // (success AND error paths) only stops what THIS test started.
        var serverWasAlreadyRunning = _webServerService.IsRunning;
        var tunnelWasAlreadyRunning = _ngrokService.IsConnected;

        try
        {
            // Validate auth token from memory
            if (string.IsNullOrWhiteSpace(_savedNgrokAuth))
            {
                StatusMessage = "✗ No auth token configured";
                TestMessageStatus = StatusMessage;
                return;
            }

            // Check if token looks valid (ngrok tokens are typically 2-part strings)
            if (_savedNgrokAuth.Length < 20 || !_savedNgrokAuth.Contains("_"))
            {
                StatusMessage = "✗ Auth token appears invalid - ngrok tokens should be in format: 2abc...xyz_4def...";
                TestMessageStatus = StatusMessage;
                // Masked: never log any fragment of the token.
                _logger.LogWarning("Saved auth token appears invalid (length {Length})", _savedNgrokAuth.Length);
                return;
            }

            // Distinct error state for a missing binary (Step 1 not completed)
            if (!IsNgrokInstalled)
            {
                StatusMessage = "✗ ngrok is not installed - complete Step 1 (install + CHECK INSTALLATION) first";
                TestMessageStatus = StatusMessage;
                return;
            }

            StatusMessage = "⏳ Starting web server...";
            TestMessageStatus = StatusMessage;

            // Tunnel/web-server port comes from the persisted web-server settings (5000 fallback)
            var settings = await _dataService.GetWebServerSettingsAsync();
            var port = settings.Port > 0 ? settings.Port : 5000;

            // Start web server
            var webServerStarted = await _webServerService.StartAsync(port);
            if (!webServerStarted)
            {
                StatusMessage = $"✗ Failed to start web server - Port {port} may be in use";
                TestMessageStatus = StatusMessage;
                return;
            }

            StatusMessage = tunnelWasAlreadyRunning
                ? "⏳ Using the already-running ngrok tunnel..."
                : "⏳ Starting ngrok tunnel...";
            TestMessageStatus = StatusMessage;
            await Task.Delay(500);

            // Start ngrok tunnel using memory token
            var ngrokStarted = await _ngrokService.StartTunnelAsync(
                port,
                _savedNgrokAuth,
                settings.NgrokRegion);

            if (!ngrokStarted)
            {
                StatusMessage = "✗ Failed to start ngrok tunnel - Check authentication token is correct";
                TestMessageStatus = StatusMessage;
                if (!serverWasAlreadyRunning)
                {
                    await _webServerService.StopAsync();
                }
                return;
            }

            var publicUrl = _ngrokService.PublicUrl;
            PublicUrl = publicUrl ?? "";
            StatusMessage = $"⏳ Testing webhook endpoint: {publicUrl}";
            TestMessageStatus = StatusMessage;

            await Task.Delay(1000);

            using var httpClient = new System.Net.Http.HttpClient
            {
                Timeout = TimeSpan.FromSeconds(10)
            };

            // Reachability probe through the tunnel: /webhooks/health is a
            // loopback-only surface now (the tunnel host gate answers 403 for
            // it), so probe the signature branch instead — a POST carrying no
            // Kick signature headers is answered 401 by the signature
            // middleware, which proves the tunnel forwards to Kestrel without
            // publishing any event. A dead tunnel answers anything but 401.
            var response = await httpClient.PostAsync(
                $"{publicUrl}/webhooks/kick",
                new System.Net.Http.StringContent("{}", System.Text.Encoding.UTF8, "application/json"));

            if ((int)response.StatusCode == 401)
            {
                StatusMessage = $"✓ All tests passed! Tunnel: {publicUrl}";
                TestMessageStatus = StatusMessage;
                TestPassed = true;
                _logger.LogInformation("Ngrok setup test successful");
            }
            else
            {
                StatusMessage = $"✗ Health check failed - Status: {response.StatusCode}";
                TestMessageStatus = StatusMessage;
                TestPassed = false;
            }

            // Clean up — only what this test started; a tunnel/web server that
            // was already live before the test must keep serving webhooks.
            await Task.Delay(2000);
            if (!tunnelWasAlreadyRunning)
            {
                await _ngrokService.StopTunnelAsync();
            }
            if (!serverWasAlreadyRunning)
            {
                await _webServerService.StopAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error testing ngrok connection");
            StatusMessage = $"✗ Test failed: {ex.Message}";
            TestMessageStatus = StatusMessage;
            TestPassed = false;

            // Clean up on error (best effort, same pre-state rule)
            try
            {
                if (!tunnelWasAlreadyRunning)
                {
                    await _ngrokService.StopTunnelAsync();
                }
                if (!serverWasAlreadyRunning)
                {
                    await _webServerService.StopAsync();
                }
            }
            catch { }
        }
    }
}
