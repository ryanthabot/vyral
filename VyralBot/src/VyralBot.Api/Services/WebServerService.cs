using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Sockets;

namespace VyralBot.Api.Services;

public class WebServerService : IDisposable
{
    private readonly ILogger<WebServerService> _logger;
    private readonly IServiceProvider _parentServices; // Shared services from WPF app
    private readonly VyralBot.Core.Services.Performance.IMetricsRegistry? _metrics;
    private WebApplication? _app;
    private IHostApplicationLifetime? _appLifetime;
    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private int _currentPort;
    private bool _isRunning;
    // The broadcast delegate this instance installed into the static
    // AudioWebSocketBroadcaster slot, kept so StopAsync (and a failed-start
    // teardown) can uninstall exactly that delegate — and only that one —
    // instead of leaving a stale closure over this instance's audioClients
    // set installed after the app instance is gone (issue #257).
    private Func<string, Task>? _audioBroadcast;

    public bool IsRunning => _isRunning;
    public int Port => _currentPort;
    public string? LocalUrl => _isRunning ? $"http://localhost:{_currentPort}" : null;

    public WebServerService(ILogger<WebServerService> logger, IServiceProvider parentServices,
        VyralBot.Core.Services.Performance.IMetricsRegistry? metrics = null)
    {
        _logger = logger;
        _parentServices = parentServices;
        _metrics = metrics;
    }

    /// <summary>
    /// Starts the embedded server on <paramref name="port"/> (loopback only).
    /// Port 0 asks the listener for an ephemeral IPv4-loopback port;
    /// <see cref="Port"/> then reports the bound port once this returns true,
    /// so callers never need a
    /// probe-and-release port guess (issue #194). Returns only after the host
    /// has signalled ApplicationStarted (listening), never on a timed sleep.
    /// </summary>
    public async Task<bool> StartAsync(int port = 5000)
    {
        if (_isRunning)
        {
            _logger.LogWarning("Web server is already running on port {Port}", _currentPort);
            return true;
        }

        // Check if port is available. Port 0 needs no probe: the listener
        // assigns a free ephemeral port atomically at bind time.
        if (port != 0 && !IsPortAvailable(port))
        {
            _logger.LogError("Port {Port} is already in use. Cannot start web server.", port);
            return false;
        }

        try
        {
            _logger.LogInformation("Starting embedded web server on port {Port}...", port);

            var builder = WebApplication.CreateBuilder();

            // Configure Kestrel. ListenLocalhost rejects port 0 (its v4+v6
            // pair could be assigned two different ephemeral ports), so the
            // ephemeral case binds IPv4 loopback explicitly; a requested
            // port keeps the ListenLocalhost (v4+v6) behaviour unchanged.
            builder.WebHost.ConfigureKestrel(options =>
            {
                if (port == 0)
                {
                    options.Listen(IPAddress.Loopback, 0, listenOptions =>
                    {
                        listenOptions.Protocols = HttpProtocols.Http1AndHttp2;
                    });
                }
                else
                {
                    options.ListenLocalhost(port, listenOptions =>
                    {
                        listenOptions.Protocols = HttpProtocols.Http1AndHttp2;
                    });
                }
            });

            // Add services from parent DI container (includes EventBus, KickService, etc.)
            builder.Services.AddSingleton(_parentServices.GetRequiredService<VyralBot.Core.Services.EventBus.IEventBus>());
            builder.Services.AddSingleton(_parentServices.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());

            // Control API dependencies, forwarded from the WPF host container. Optional:
            // when a service is not registered (self-host scenario) we skip the child
            // registration instead of failing server start — the affected route then
            // degrades (503 api_disabled for auth, connected:false for status).
            void FromParent<TService>() where TService : class
            {
                var instance = _parentServices.GetService<TService>();
                if (instance != null)
                {
                    builder.Services.AddSingleton(instance);
                }
            }
            FromParent<VyralBot.Api.Services.ControlApiStatusService>();
            FromParent<VyralBot.Api.Services.NgrokService>(); // token source for ControlApiAuthMiddleware
            FromParent<VyralBot.Core.Services.Statistics.IStatisticsService>();
            FromParent<VyralBot.Integrations.Testing.TestEventPublisher>();
            // Song-request queue state for the /songs routes (songplayer.html)
            FromParent<VyralBot.Core.Services.Songs.ISongRequestService>();
            // Death-counter state for the /counters/death route (deathcounter.html)
            FromParent<VyralBot.Core.Services.Counters.IDeathCounterService>();
            // Currency leaderboard reads for the /leaderboard route (leaderboard.html)
            FromParent<VyralBot.Core.Services.Currency.ICurrencyService>();
            // Chat-message history reads for the /chatfeed route (chatfeed.html)
            FromParent<VyralBot.Core.Services.Chat.IChatMessageStore>();
            // Vyral goals + completion counts for the /goals/data route (goals.html)
            FromParent<VyralBot.Core.Services.Linking.ISocialGoalService>();
            // Live poll state for the /poll/data route (polloverlay.html)
            FromParent<VyralBot.Core.Services.PollService>();
            FromParent<VyralBot.Data.IDataService>();

            // Add ASP.NET Core services
            builder.Services.AddControllers()
                .AddApplicationPart(typeof(VyralBot.Api.Controllers.WebhooksController).Assembly);
            builder.Services.AddEndpointsApiExplorer();

            // Add middleware
            builder.Services.AddSingleton<VyralBot.Api.Middleware.KickWebhookValidationMiddleware>();

            builder.Logging.SetMinimumLevel(LogLevel.Information);

            // Add static files and WebSockets

            _app = builder.Build();

            // Store lifetime for clean shutdown
            _appLifetime = _app.Services.GetService<IHostApplicationLifetime>();

            // Configure middleware
            _app.Use(async (context, next) =>
            {
                _metrics?.Increment("WebServer", "requests");
                try
                {
                    await next();
                    if (context.Response.StatusCode >= 400)
                    {
                        _metrics?.Increment("WebServer", "errors");
                    }
                }
                catch (Exception)
                {
                    _metrics?.Increment("WebServer", "errors");
                    throw;
                }
            });
            // Host-header gate (issue #86): the socket binds loopback only, but an
            // ngrok tunnel forwards the whole port under its public hostname. A
            // tunnel-host request may therefore only reach the signature-checked
            // /webhooks/kick and the Bearer-gated /api branches; everything else
            // (static overlay pages, /sounds, /audio-ws, the loopback JSON
            // surfaces) is 403 before any of it can run. Loopback-Host requests
            // pass through untouched. Must run before UseStaticFiles and the
            // /audio-ws map below so no loopback-only surface is tunnel-reachable.
            _app.UseMiddleware<VyralBot.Api.Middleware.TunnelHostGateMiddleware>();
            _app.UseWebSockets();

            // Serve static files (audio.html, sounds) from the app's output wwwroot.
            // Rooting explicitly at BaseDirectory is required because the default
            // ContentRoot/web-root is the process CWD and the staticwebassets manifest
            // does not apply in Production runs of this in-process host.
            var wwwrootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot");
            Directory.CreateDirectory(wwwrootPath);

            // Sounds now default to the current profile's data folder (migrated from
            // wwwroot/sounds), so serve /sounds from there first; the wwwroot provider
            // below remains the fallback for files left in the legacy app-global path.
            var soundsPath = _parentServices
                .GetService<VyralBot.Core.Services.Audio.ISoundService>()
                ?.GetSoundsDirectory();
            if (!string.IsNullOrEmpty(soundsPath) && Directory.Exists(soundsPath))
            {
                _app.UseStaticFiles(new StaticFileOptions
                {
                    RequestPath = "/sounds",
                    FileProvider = new PhysicalFileProvider(soundsPath)
                });
            }

            _app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new PhysicalFileProvider(wwwrootPath)
            });
            _app.UseRouting();
            // Absolute gate for the control API: every /api request must present the
            // webhook auth token as a Bearer header. Runs before the Kick webhook
            // middleware and MapControllers, so no /api route can ever be unauthenticated.
            _app.UseMiddleware<VyralBot.Api.Middleware.ControlApiAuthMiddleware>();
            _app.UseMiddleware<VyralBot.Api.Middleware.KickWebhookValidationMiddleware>();
            _app.MapControllers();

            // Minimal API for /audio-ws WebSocket endpoint
            var audioClients = new System.Collections.Concurrent.ConcurrentDictionary<System.Net.WebSockets.WebSocket, bool>();
            const int MaxAudioWebSocketClients = 16; // OBS browser sources (a handful) — anything more is abuse
            _app.Map("/audio-ws", async context =>
            {
                if (context.WebSockets.IsWebSocketRequest)
                {
                    // Origin check: legitimate clients are browser sources served
                    // from this server (OBS loading http://localhost:<port>/audio.html),
                    // so their Origin is loopback. Browsers do not apply CORS to
                    // WebSockets, so without this check any web page open on the
                    // user's machine could connect. Non-browser clients send no
                    // Origin header and are allowed (the server binds loopback only).
                    var origin = context.Request.Headers["Origin"].ToString();
                    if (!string.IsNullOrEmpty(origin))
                    {
                        var isLoopbackOrigin = Uri.TryCreate(origin, UriKind.Absolute, out var originUri)
                            && (originUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                                || originUri.Host.Equals("127.0.0.1", StringComparison.Ordinal)
                                || originUri.Host.Equals("::1", StringComparison.Ordinal));
                        if (!isLoopbackOrigin)
                        {
                            _logger.LogWarning("Rejected audio WebSocket with non-loopback Origin: {Origin}", origin);
                            context.Response.StatusCode = 403; // Forbidden
                            return;
                        }
                    }

                    // Connection cap so a looping/reconnecting page cannot exhaust
                    // sockets and broadcast fan-out.
                    if (audioClients.Count >= MaxAudioWebSocketClients)
                    {
                        _logger.LogWarning("Audio WebSocket connection limit reached ({Limit}) - rejecting new client", MaxAudioWebSocketClients);
                        context.Response.StatusCode = 503; // Service Unavailable
                        return;
                    }

                    var ws = await context.WebSockets.AcceptWebSocketAsync();
                    audioClients[ws] = true;
                    VyralBot.Core.Services.Audio.AudioWebSocketBroadcaster.ClientConnected();
                    _logger.LogInformation("Audio WebSocket client connected. Total: {Count}", audioClients.Count);
                    var buffer = new byte[1024 * 4];
                    try
                    {
                        while (ws.State == System.Net.WebSockets.WebSocketState.Open)
                        {
                            var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), context.RequestAborted);
                            if (result.MessageType == System.Net.WebSockets.WebSocketMessageType.Close)
                                break;
                            // No incoming messages expected from client
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { _logger.LogWarning(ex, "Audio WebSocket error"); }
                    finally
                    {
                        audioClients.TryRemove(ws, out _);
                        VyralBot.Core.Services.Audio.AudioWebSocketBroadcaster.ClientDisconnected();
                        await ws.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "Closing", context.RequestAborted);
                        _logger.LogInformation("Audio WebSocket client disconnected. Total: {Count}", audioClients.Count);
                    }
                }
                else
                {
                    context.Response.StatusCode = 400;
                }
            });

            // Expose a static method to broadcast to all audio clients.
            // Kept in _audioBroadcast so StopAsync / a failed start can
            // uninstall this exact delegate (issue #257); a successful
            // restart overwrites it with a delegate over the new client set.
            _audioBroadcast = async (string message) =>
            {
                var tasks = audioClients.Keys
                    .Where(ws => ws.State == System.Net.WebSockets.WebSocketState.Open)
                    .Select(ws => ws.SendAsync(
                        new ArraySegment<byte>(System.Text.Encoding.UTF8.GetBytes(message)),
                        System.Net.WebSockets.WebSocketMessageType.Text,
                        true,
                        System.Threading.CancellationToken.None));
                await Task.WhenAll(tasks);
            };
            VyralBot.Core.Services.Audio.AudioWebSocketBroadcaster.BroadcastAsync = _audioBroadcast;

            _cts = new CancellationTokenSource();
            _currentPort = port;

            // Start the server in background, but do not call this "started"
            // on a guess: wait for the host's ApplicationStarted signal (the
            // listener is bound and accepting by then), a run-task exit, or a
            // bounded timeout — whichever comes first (issue #194).
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var lifetime = _appLifetime
                ?? throw new InvalidOperationException("Web host lifetime is unavailable; cannot signal server readiness.");
            using var startedRegistration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());

            // Captured synchronously before dispatch (issue #276): the run
            // task's finally must uninstall exactly the delegate this start
            // installed, never whatever _audioBroadcast may point at by the
            // time the finally runs (a racing restart's delegate).
            var installedBroadcast = _audioBroadcast;
            _runTask = Task.Run(async () =>
            {
                try
                {
                    await _app.RunAsync(_cts.Token);
                }
                catch (OperationCanceledException)
                {
                    _logger.LogInformation("Web server stopped gracefully");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Web server encountered an error");
                    started.TrySetException(ex);
                }
                finally
                {
                    // The host exited without StopAsync necessarily running
                    // (crash/fault, or its lifetime stopping underneath us):
                    // uninstall this instance's broadcast delegate here so
                    // no stale closure over the dead client set remains in
                    // the static slot (issue #276). ClearBroadcast is the
                    // identity-guarded atomic compare-exchange, so a newer
                    // instance's delegate is never cleared by this exit, and
                    // the client count is reset only when this exit owned
                    // the clear. Written before _isRunning so observers that
                    // see the flag flip also see the cleared slot.
                    if (VyralBot.Core.Services.Audio.AudioWebSocketBroadcaster.ClearBroadcast(installedBroadcast))
                    {
                        VyralBot.Core.Services.Audio.AudioWebSocketBroadcaster.ResetClientCount();
                    }

                    _isRunning = false;
                }
            }, _cts.Token);

            var startup = await Task.WhenAny(
                started.Task,
                _runTask,
                Task.Delay(TimeSpan.FromSeconds(15)));
            if (startup == _runTask && !started.Task.IsCompletedSuccessfully)
            {
                throw new InvalidOperationException(
                    "Web server exited before it started listening (see the logged bind/start failure).");
            }

            if (startup != started.Task && startup != _runTask)
            {
                throw new TimeoutException(
                    $"Web server did not start listening within 15s on port {port}.");
            }

            // Propagates a bind/start failure recorded by the run task.
            await started.Task;

            _currentPort = ResolveBoundPort(port);
            _isRunning = true;
            _logger.LogInformation("Web server started successfully on http://localhost:{Port}", _currentPort);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start web server on port {Port}", port);
            _isRunning = false;

            // Best-effort teardown so a failed/timeout start cannot leak a
            // listening host (or its socket) into a retry or the next start.
            try { _cts?.Cancel(); } catch { }
            if (_runTask != null)
            {
                try { await _runTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }

            if (_app != null)
            {
                try { await _app.DisposeAsync(); } catch { }
            }

            _cts?.Dispose();
            _cts = null;
            _runTask = null;
            _app = null;
            _appLifetime = null;

            // A start that got as far as installing the audio broadcast
            // delegate must not leave its stale closure (over the now-disposed
            // app instance's client set) in the static slot (issue #257).
            // The client count is reset only when this catch owned the
            // clear: a newer start may already have replaced the delegate
            // and counted its own clients, and a losing clearer must leave
            // that count untouched (issue #289).
            if (_audioBroadcast != null)
            {
                if (VyralBot.Core.Services.Audio.AudioWebSocketBroadcaster.ClearBroadcast(_audioBroadcast))
                {
                    VyralBot.Core.Services.Audio.AudioWebSocketBroadcaster.ResetClientCount();
                }
                _audioBroadcast = null;
            }

            return false;
        }
    }

    /// <summary>
    /// The port the listener actually bound. For a requested port this is the
    /// request itself; for port 0 (ephemeral) it is read back from the
    /// server's bound addresses, which Kestrel populates once listening.
    /// </summary>
    private int ResolveBoundPort(int requestedPort)
    {
        if (requestedPort != 0)
        {
            return requestedPort;
        }

        var server = _app?.Services.GetService<IServer>();
        var addresses = server?.Features.Get<IServerAddressesFeature>()?.Addresses;
        if (addresses != null)
        {
            foreach (var address in addresses)
            {
                if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Port > 0)
                {
                    return uri.Port;
                }
            }
        }

        throw new InvalidOperationException(
            "Server started on ephemeral port 0 but reported no bound address.");
    }

    public async Task StopAsync()
    {
        // Only bail out when there is genuinely nothing to tear down
        // (issue #276). A crashed host flips _isRunning to false in the run
        // task's finally while _cts/_app/_audioBroadcast are still
        // installed, and the old early return on !_isRunning then skipped
        // the teardown — including the broadcast-delegate clear in the
        // finally below — leaving the stale closure in the static slot.
        if (!_isRunning && _cts == null && _app == null && _audioBroadcast == null)
        {
            return;
        }

        try
        {
            _logger.LogInformation("Stopping web server...");
            _isRunning = false;

            // Cancel the token — RunAsync internally calls Host.StopAsync when its
            // token fires, so we must NOT call _app.StopAsync() ourselves or it
            // deadlocks (Host.StopAsync is not re-entrant).
            try { _cts?.Cancel(); } catch { }

            // Wait for RunAsync to finish its internal shutdown
            if (_runTask != null)
            {
                try { await _runTask.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (TimeoutException)
                {
                    _logger.LogWarning("Web server RunAsync did not complete within timeout");
                }
                catch { }
            }

            // Dispose releases Kestrel listeners. Safe to call after RunAsync completes.
            if (_app != null)
            {
                try { await _app.DisposeAsync(); }
                catch { }
            }

            _logger.LogInformation("Web server stopped");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error stopping web server");
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            _runTask = null;
            _app = null;
            _appLifetime = null;

            // The audio client set died with the app instance; uninstall the
            // broadcast delegate this instance installed (issue #257).
            // Leaving it in the static slot would keep dead socket
            // references alive in the captured audioClients set and make
            // SoundService await the stale closure (Task.WhenAll over
            // disposed-app sockets, faulting/logging per sound event)
            // instead of taking its clean null-delegate warning path.
            // ClearBroadcast only clears if the slot still holds this
            // instance's delegate, and the public counter is reset only
            // when this stop owned that clear — a newer start may already
            // have installed its delegate and counted its own clients, and
            // a losing clearer must leave that count untouched (issue
            // #289). The next successful Start installs a fresh delegate
            // bound to the new client set.
            if (VyralBot.Core.Services.Audio.AudioWebSocketBroadcaster.ClearBroadcast(_audioBroadcast))
            {
                VyralBot.Core.Services.Audio.AudioWebSocketBroadcaster.ResetClientCount();
            }
            _audioBroadcast = null;
        }
    }

    private static bool IsPortAvailable(int port)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        // A crashed instance already flipped _isRunning to false but still
        // holds its installed delegate in _audioBroadcast (the run-task
        // finally cleared the static slot; the field is dropped by
        // StopAsync's finally) — route it through StopAsync's teardown
        // instead of leaking the app/CTS (issue #276).
        if (_isRunning || _audioBroadcast != null)
        {
            StopAsync().GetAwaiter().GetResult();
        }
        GC.SuppressFinalize(this);
    }
}
