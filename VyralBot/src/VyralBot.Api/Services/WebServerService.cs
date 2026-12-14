using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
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
    // Lifecycle serialization (issue #311): StartAsync/StopAsync run under
    // this gate so overlapping calls cannot interleave on the shared
    // _app/_cts/_runTask/_audioBroadcast fields (the previous guard only
    // checked _isRunning, which flips true at the END of a successful
    // start, so a second start overlapping the readiness await overwrote
    // the first generation and the loser's teardown killed the winner).
    // _generation stamps the installed generation: teardown and finally
    // paths act only on locals they captured for their own generation and
    // clear the shared fields only while that generation is still
    // current. _stateLock guards _isRunning transitions against the
    // run-task finally, which runs outside the gate (a crashed host must
    // still be able to report not-running).
    // Issue #333: the generation stamp/capture themselves also happen
    // under _stateLock (StampNextGeneration/CaptureGeneration), so an
    // increment is atomic with respect to the under-lock teardown checks
    // that read it — no bare read-modify-write, no lost update or stale
    // capture under concurrent start/stop.
    // _disposed (issue #333) is the explicit post-Dispose guard: flipped
    // FIRST by Dispose (before its own teardown stop, which bypasses the
    // public guard via StopAsyncViaGate), it makes later public
    // StartAsync/StopAsync fail cleanly — Start honest false, Stop an
    // idempotent no-op, matching their existing contracts — instead of
    // resurrecting listener/delegate state. Accessed via Volatile. The
    // gate itself is deliberately never disposed (see Dispose):
    // SemaphoreSlim.Dispose does not fault async waiters already queued
    // on it, it strands them forever, so queued callers instead drain
    // through the gate, observe _disposed, and complete cleanly. Issue #347: ConfigureAwait(false) throughout (Dispose sync-blocks below).
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly object _stateLock = new();
    private int _generation;
    private bool _disposed;
    // Pending host disposals (issue #366, bugs-3; per-port since issue
    // #377; retry/reap added by issue #372): when a bounded
    // DisposeAsync times out, the abandoned disposal task is tracked
    // here (under _stateLock) keyed by the (bound) port it may still
    // hold, so its eventual fault is observed/logged and a same-port
    // restart is refused honestly until it settles — instead of the
    // previous fall-through to a clean 'stopped' with the fault
    // unobserved. Keyed per port (issue #377 def 1): a pending disposal
    // on port A neither evicts nor blocks a pending disposal (or a
    // start) on port B — the former single global slot lost A's
    // tracking the moment B timed out too. The next lifecycle call
    // under the gate (Stop/Start) also retries awaiting the tracked
    // tasks (Stop: reap-all within its shared teardown deadline;
    // Start: only the requested explicit port — issue #424) and reaps
    // them when they complete (issue #372, ReapPendingHostDisposalAsync).
    // Port-0 starts sweep completed entries only and never wait on a
    // still-hung disposal (issue #440): refusal never judges port 0 and
    // the newly bound ephemeral listener cannot collide with the port a
    // hung predecessor still holds, so the entries simply stay tracked
    // for their own port's later reap/refusal.
    private readonly Dictionary<int, Task> _pendingDisposals = new();
    // Shutdown signal (issue #396; per-start and also completed by a
    // public StopAsync since issue #409): Dispose completes this FIRST
    // (with the _disposed flip, before queueing its teardown behind the
    // gate), and StopAsync completes it before queueing likewise, so a
    // start parked in the readiness race before ApplicationStarted wakes
    // promptly instead of out-waiting the tokenless 15s delay while holding
    // the gate — symmetric deliberate stops: an explicit stop cancels a
    // parked start promptly instead of queueing behind the gate that
    // start holds. The signal is recreated fresh by every StartAsyncCore
    // generation before its readiness race, so completing it can never
    // poison a later restart on this instance (a stop is reusable, unlike
    // Dispose). Volatile: written by the gate-holding start, completed by
    // Stop/Dispose threads that do not hold the gate. Only the start
    // holding the gate recreates it, so a parked start's race always reads
    // its own generation's signal. RunContinuationsAsynchronously:
    // signalling never runs the parked start's continuation inline on the
    // signalling thread.
    private volatile TaskCompletionSource _shutdownSignal =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Single total teardown budget (issue #396): the run-task wait and the
    // host disposal at BOTH teardown sites (failed-start and stop) share
    // this one deadline instead of each spending its own 5s bound
    // sequentially under the lifecycle gate. Whatever remains unsettled at
    // the deadline is abandoned to the pending-disposal tracking above.
    // The deadline is a monotonic TickCount64 instant (issue #409), never
    // wall-clock, so a system-clock adjustment cannot extend the budget
    // or expire it instantly.
    private static readonly TimeSpan TeardownBudget = TimeSpan.FromSeconds(5);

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
        // Post-Dispose guard (issue #333): fail cleanly with honest false
        // (every other start failure returns false; callers check it)
        // instead of resurrecting listener/delegate state on a dead
        // instance.
        if (Volatile.Read(ref _disposed))
        {
            _logger.LogWarning("Web server StartAsync ignored: service has been disposed.");
            return false;
        }

        // Serialize the whole lifecycle (issue #311): an overlapping start
        // waits here, then either sees the winner's running server below
        // (coalesced, returns true) or starts cleanly if it stopped in
        // the meantime. It can never build/install a second generation
        // over the first's shared fields.
        // The gate is never disposed (see Dispose), so a queued start
        // always acquires it eventually, drains, and rechecks below.
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Recheck under the gate (issue #333): Dispose flips _disposed
            // first, then takes this same gate to tear down — a start that
            // was queued behind that teardown must not proceed to build a
            // generation. (An in-flight start that already passed this
            // check is settled by Dispose's queued stop, as before.)
            if (Volatile.Read(ref _disposed))
                return false;
            return await StartAsyncCore(port).ConfigureAwait(false);
        }
        finally
        {
            ReleaseLifecycleGate();
        }
    }

    private void ReleaseLifecycleGate()
    {
        // The gate is never disposed (see Dispose), so this release
        // cannot race disposal; every acquire above is paired with
        // exactly one release in its finally.
        _lifecycleGate.Release();
    }

    // Generation stamp/capture under _stateLock (issue #333): the
    // increment and the Stop-side capture are atomic with respect to
    // every under-lock check below, instead of a bare increment
    // read-modify-write racing a teardown's stamped generation read.
    private int StampNextGeneration()
    {
        lock (_stateLock)
        {
            return ++_generation;
        }
    }

    private int CaptureGeneration()
    {
        lock (_stateLock)
        {
            return _generation;
        }
    }

    // Generation-guarded _isRunning transitions (issue #311): check and
    // write happen atomically under _stateLock, so a stale generation's
    // exit can never clobber a newer generation's running flag (and vice
    // versa) no matter how the threads interleave.
    private void FlipNotRunningIfCurrent(int generation)
    {
        lock (_stateLock)
        {
            if (_generation == generation)
            {
                _isRunning = false;
            }
        }
    }

    private void FlipRunningIfCurrent(int generation)
    {
        lock (_stateLock)
        {
            if (_generation == generation)
            {
                _isRunning = true;
            }
        }
    }

    // Shared-field clearing is likewise generation-guarded: a teardown
    // may null the fields only while its own generation is still the
    // installed one. (Under the lifecycle gate a Stop/start cannot
    // interleave anyway; this keeps the invariant true even for the
    // gate-free run-task exit and for reflection-staged states in tests.)
    private void ClearFieldsIfCurrent(int generation)
    {
        lock (_stateLock)
        {
            if (_generation == generation)
            {
                _isRunning = false;
                _cts = null;
                _runTask = null;
                _app = null;
                _appLifetime = null;
                _audioBroadcast = null;
            }
        }
    }

    // Retry/reap of the tracked pending disposals at the top of the next
    // lifecycle call (issue #372, on the #366/#377 per-port pending
    // slots): awaits the SAME abandoned tasks (the underlying disposals
    // were never cancelled by their first bounds — only the waits were).
    // Issue #424: the bound is no longer a fresh 5s per call site.
    // StopAsyncCore passes the stop's shared monotonic teardown deadline
    // (so reap + run-wait + disposal share ONE budget under the gate,
    // mirroring issue #396), and StartAsyncCore passes onlyPort = the
    // requested explicit port so a hung disposal on an unrelated port
    // no longer delays a start that refusal would never judge on that
    // port. Issue #440 completes the port-0 half of that independence:
    // StartAsyncCore passes completedOnly for port 0, which sweeps only
    // entries that have ALREADY settled and never waits — refusal never
    // judges port 0 (#366/#377), and the ephemeral listener is assigned
    // atomically at bind time, so it cannot collide with the bound port
    // a hung predecessor disposal still holds. The pre-#440 reap-all
    // waited the full 5s on a hung other-port entry before every
    // ephemeral start for no honesty gain; still-hung entries simply
    // stay tracked (their track-time continuations reap/log them when
    // they eventually settle, and a later explicit-port start reaps or
    // refuses its own port exactly as before). Returns false only on a
    // timed-out wait, keeping the entries tracked for a later retry.
    private async Task<bool> ReapPendingHostDisposalAsync(
        int? onlyPort = null, long? teardownDeadline = null, bool completedOnly = false)
    {
        List<(int Port, Task Pending)> snapshot;
        lock (_stateLock)
        {
            snapshot = _pendingDisposals
                .Where(entry => onlyPort is null || entry.Key == onlyPort.Value)
                .Select(entry => (entry.Key, entry.Value)).ToList();
        }

        if (snapshot.Count == 0)
        {
            return true;
        }

        if (!completedOnly)
        {
            var bound = teardownDeadline is { } deadline
                ? RemainingTeardownBudget(deadline)
                : TimeSpan.FromSeconds(5);
            try
            {
                await Task.WhenAll(snapshot.Select(entry => entry.Pending))
                    .WaitAsync(bound).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Guarded (issue #433, same class as the bounded-disposal
                // warnings below and the #418 reap guards): a throwing
                // logger must not fault this reap/lifecycle call — the
                // still-pending entries stay tracked and the reap reports
                // pending regardless. This log sits on StartAsync's
                // refusal path (before its try), so an unguarded throw
                // faulted StartAsync instead of returning honest false.
                try
                {
                    _logger.LogWarning(
                        "Pending web server host disposal(s) still did not complete within timeout on retry — remain tracked for the next lifecycle call");
                }
                catch
                {
                    // A logging fault must not fault the lifecycle call;
                    // the entries remain tracked either way.
                }

                return false;
            }
            catch
            {
                // A fault observed by this await as well; the track-time
                // continuation owns the fault log line, so no duplicate here.
                // Entries that have not completed yet stay tracked below.
            }
        }

        var reapedAny = false;
        lock (_stateLock)
        {
            foreach (var (port, pending) in snapshot)
            {
                // Identity- and completion-guarded: only entries this
                // reap actually observed settled are removed — a newer
                // disposal tracked for the same port, or a still-running
                // sibling when a fault short-circuited WhenAll (or a
                // completedOnly sweep that never waited), keeps its
                // tracking.
                if (pending.IsCompleted
                    && _pendingDisposals.TryGetValue(port, out var tracked)
                    && ReferenceEquals(tracked, pending))
                {
                    _pendingDisposals.Remove(port);
                    reapedAny = true;
                }
            }
        }

        // A completedOnly sweep that settled nothing is not a reap and
        // must not log one; the waiting paths keep their log line.
        // Guarded (issue #433, same class as above): a throwing logger
        // must not fault this reap/lifecycle call — the settled
        // entries were already pruned above and the reap reports
        // cleared regardless of the logging outcome.
        if (!completedOnly || reapedAny)
        {
            try
            {
                _logger.LogInformation("Reaped pending web server host disposal(s)");
            }
            catch
            {
                // A logging fault must not fault the lifecycle call; the
                // settled pruning above already stands.
            }
        }

        return true;
    }

    private async Task<bool> StartAsyncCore(int port)
    {
        // This generation's own handles, captured locally and used for
        // every teardown step: the shared fields are published for
        // observers/tests, but a failed start must dispose exactly what
        // it installed — never whatever the fields may point at later.
        var generation = 0;
        WebApplication? app = null;
        CancellationTokenSource? cts = null;
        Task? runTask = null;
        Func<string, Task>? broadcast = null;

        // Port range (issue #366, bugs-2): reject out-of-range ports up
        // front with the same honest false every other start failure
        // returns. IsPortAvailable's IPEndPoint construction throws
        // ArgumentOutOfRangeException outside 0-65535 and the probe sat
        // before this method's try, so an invalid port used to escape
        // StartAsync as an exception. (0 stays valid: ephemeral.)
        if (port < 0 || port > 65535)
        {
            _logger.LogWarning("Web server start refused: port {Port} is outside the valid range 0-65535.", port);
            return false;
        }

        if (_isRunning)
        {
            // Port-aware coalesce (issue #366, bugs-1): the same explicit
            // port (or port 0, "any port", already satisfied by the
            // running listener) coalesces true as before; a different
            // explicit port honestly returns false instead of true over
            // the wrong port — nothing would listen on the requested
            // port (callers such as the Ngrok wizard tunnel the
            // persisted/configured port).
            if (port == 0 || port == _currentPort)
            {
                _logger.LogWarning("Web server is already running on port {Port}", _currentPort);
                return true;
            }

            _logger.LogWarning(
                "Web server is already running on port {CurrentPort}; refusing start on requested port {RequestedPort} over the wrong port (stop the server first, or request the running port).",
                _currentPort, port);
            return false;
        }

        // Retry/reap pending host disposals from earlier timed-out
        // teardowns before binding (issue #372, on the per-port slot):
        // if this port's disposal completes now, the refusal below no
        // longer applies and the port probe sees the released listener.
        // Reap first, refuse second — the retry makes a settled-by-now
        // disposal honestly startable instead of refused on a stale
        // pending entry. (Issue #424: reap only the requested explicit
        // port — refusal below judges only that port, so a still-hung
        // entry on another port must not cost this start its bound.
        // Issue #440 completes the port-0 half: port 0 sweeps
        // already-settled entries only and never waits (completedOnly)
        // — refusal never judges port 0, and the ephemeral port is
        // assigned atomically at bind, so it cannot collide with the
        // bound port a hung predecessor still holds; the entries stay
        // tracked per port for their own later reap/refusal.)
        await ReapPendingHostDisposalAsync(
            onlyPort: port == 0 ? null : port, completedOnly: port == 0).ConfigureAwait(false);

        // Pending-disposal refusal (issue #366, bugs-3; per-port, bound-port
        // keyed since issue #377): a previous generation's timed-out host
        // disposal may still hold THIS port's listener (tracked under its
        // bound port, so an ephemeral predecessor is keyed correctly),
        // even after the reap retry above. Report honest false rather than
        // a misleading success (or a bind race against the not-yet-released
        // socket). A pending disposal on any other port does not block
        // this start.
        if (port != 0 && IsDisposalPendingForPort(port))
        {
            // Guarded (issue #433, same class): this refusal is the
            // honest-false the pending tracking exists to produce, so
            // a throwing logger must not fault StartAsync instead of
            // returning it — the refusal stands either way.
            try
            {
                _logger.LogWarning(
                    "Web server start on port {Port} refused: a previous host disposal for that port is still pending and may still hold the listener.",
                    port);
            }
            catch
            {
                // A logging fault must not fault the start; the
                // refusal below already stands.
            }

            return false;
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
            // Stamp this generation before installing anything (the
            // early returns above must not bump it: an occupied-port
            // refusal is not a generation). Under _stateLock (issue
            // #333): StampNextGeneration keeps the increment atomic
            // with respect to the under-lock teardown checks.
            generation = StampNextGeneration();

            // Fresh per-generation shutdown signal (issue #409): a previous
            // generation's signal may already be completed (by an earlier
            // StopAsync/Dispose); this generation must race on its own
            // uncompleted instance. Assigned under the gate before any
            // await, so a StopAsync/Dispose that signals from here on
            // completes exactly this generation's signal — one that raced
            // in earlier completed the stale instance and simply queues
            // behind the gate, tearing this generation down once it
            // settles (correct either way, prompt when it lands here).
            _shutdownSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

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

            app = builder.Build();
            _app = app;

            // Store lifetime for clean shutdown
            _appLifetime = _app.Services.GetService<IHostApplicationLifetime>();

            // Configure middleware
            _app.Use(async (context, next) =>
            {
                _metrics?.Increment("WebServer", "requests");
                try
                {
                    await next().ConfigureAwait(false);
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
            // The root is resolved per request, not captured here (issue #528):
            // SoundService re-points its sounds directory on every profile switch
            // (#395 registry seam + ProfileSwitchedEvent), and a PhysicalFileProvider
            // rooted at the directory resolved at host-build time kept serving the
            // previous profile's library — 404ing the new profile's sounds — until
            // the host restarted. The delegating provider below re-reads
            // ISoundService.GetSoundsDirectory() on each lookup and answers NotFound
            // when there is no current directory (service absent, or its folder not
            // created yet), so misses still fall through to the legacy wwwroot
            // provider exactly as before.
            _app.UseStaticFiles(new StaticFileOptions
            {
                RequestPath = "/sounds",
                FileProvider = new CurrentSoundsDirectoryFileProvider(_parentServices)
            });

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
            // Per-client send gates (issue #393): broadcasts reach this
            // fan-out from independent concurrent paths (SoundService
            // awaits the delegate inline from sound playback, workflow
            // PlaySound nodes and alerts) with nothing serializing them,
            // and a WebSocket allows only one outstanding SendAsync — a
            // second racing send throws InvalidOperationException. Gates
            // keyed by socket serialize sends per client (one stalled
            // client still only delays its own queue; other clients'
            // sends proceed in parallel). Entries are dropped on
            // disconnect/eviction below so reconnects do not accumulate
            // gates; a broadcast already queued on a dropped gate holds
            // its own reference and rechecks membership before sending.
            var audioSendGates = new System.Collections.Concurrent.ConcurrentDictionary<System.Net.WebSockets.WebSocket, SemaphoreSlim>();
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

                    var ws = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
                    audioClients[ws] = true;
                    VyralBot.Core.Services.Audio.AudioWebSocketBroadcaster.ClientConnected();
                    _logger.LogInformation("Audio WebSocket client connected. Total: {Count}", audioClients.Count);
                    var buffer = new byte[1024 * 4];
                    try
                    {
                        while (ws.State == System.Net.WebSockets.WebSocketState.Open)
                        {
                            var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), context.RequestAborted).ConfigureAwait(false);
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
                        // Drop the send gate with the socket (issue #393):
                        // a broadcast queued on it rechecks membership
                        // after acquiring and drops its frame instead.
                        audioSendGates.TryRemove(ws, out _);
                        VyralBot.Core.Services.Audio.AudioWebSocketBroadcaster.ClientDisconnected();
                        try
                        {
                            await ws.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "Closing", context.RequestAborted).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) { }
                        catch (Exception ex)
                        {
                            // Best-effort close (issue #380): broadcast
                            // eviction may already have aborted/disposed
                            // this socket, and a stalled peer may never
                            // complete the close handshake — neither must
                            // fault the endpoint after removal above.
                            _logger.LogWarning(ex, "Audio WebSocket close failed on disconnect; continuing");
                        }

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
            broadcast = async (string message) =>
            {
                // Encode once per broadcast (issue #365): the previous
                // fan-out re-encoded the same payload inside the
                // per-client select, once per connected client.
                var payloadBytes = System.Text.Encoding.UTF8.GetBytes(message);
                var segment = new ArraySegment<byte>(payloadBytes);
                // Per-client send bound (issue #365): sound payloads are
                // tiny JSON frames over a loopback socket, so a send that
                // cannot finish inside this window is stalled (half-open
                // or never-reading browser source), not slow.
                var sendTimeout = TimeSpan.FromSeconds(2);
                var tasks = audioClients.Keys
                    .Where(ws => ws.State == System.Net.WebSockets.WebSocketState.Open)
                    .Select(async ws =>
                    {
                        // Serialize sends per client (issue #393): a
                        // WebSocket permits only one outstanding SendAsync,
                        // so overlapping broadcasts on one healthy socket
                        // faulted the loser with InvalidOperationException
                        // — which the generic catch below treated as a dead
                        // socket and permanently evicted the client. The
                        // gate is taken with no token (the holder's own 2s
                        // send bound guarantees it is released), and the
                        // membership/state recheck after acquiring drops
                        // the frame if the client was evicted or
                        // disconnected while this broadcast queued, instead
                        // of sending on a dead socket or paying a second
                        // stall for it.
                        var sendGate = audioSendGates.GetOrAdd(
                            ws, static _ => new SemaphoreSlim(1, 1));
                        await sendGate.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            if (!audioClients.ContainsKey(ws)
                                || ws.State != System.Net.WebSockets.WebSocketState.Open)
                            {
                                // Drop our gate entry too: it may have been
                                // (re)created by GetOrAdd above after the
                                // disconnect/eviction removal already ran.
                                // Anyone else queued holds its own reference
                                // and fails this same recheck.
                                audioSendGates.TryRemove(ws, out _);
                                return;
                            }

                            // Each send gets its own bounded timeout and its
                            // own fault handling: SoundService awaits this
                            // delegate inline, so one stuck socket must
                            // neither hang every sound play nor fault the
                            // sends to the remaining clients. The token is
                            // captured from a source created for this send
                            // only — never shared across clients.
                            using var sendCts = new System.Threading.CancellationTokenSource(sendTimeout);
                            try
                            {
                                await ws.SendAsync(
                                    segment,
                                    System.Net.WebSockets.WebSocketMessageType.Text,
                                    true,
                                    sendCts.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException ex)
                            {
                                _logger.LogWarning(ex,
                                    "Audio WebSocket broadcast send timed out after {TimeoutSeconds}s to a stalled client; evicting it and continuing with remaining clients",
                                    sendTimeout.TotalSeconds);
                                EvictFailedAudioClient(audioClients, audioSendGates, ws);
                            }
                            catch (InvalidOperationException ex) when (IsOutstandingSendFault(ex))
                            {
                                // Concurrency fault, not a dead socket
                                // (issue #393): another send was already
                                // outstanding on this healthy socket (the
                                // per-client gate above should serialize
                                // broadcasts, but a sender outside the gate
                                // can still race us). Drop this frame and
                                // keep the client — evicting it for losing
                                // a send race permanently kills a healthy
                                // OBS browser source until it reconnects.
                                _logger.LogWarning(ex,
                                    "Audio WebSocket broadcast send raced an already-outstanding send on a client; dropping this frame and keeping the client");
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex,
                                    "Audio WebSocket broadcast send to a client failed; evicting it and continuing with remaining clients");
                                EvictFailedAudioClient(audioClients, audioSendGates, ws);
                            }
                        }
                        finally
                        {
                            sendGate.Release();
                        }
                    });
                await Task.WhenAll(tasks).ConfigureAwait(false);
            };
            _audioBroadcast = broadcast;
            VyralBot.Core.Services.Audio.AudioWebSocketBroadcaster.BroadcastAsync = broadcast;

            cts = new CancellationTokenSource();
            _cts = cts;
            _currentPort = port;
            // Captured synchronously before dispatch (issue #276): the run
            // task must observe this generation's token even if a later
            // Stop disposes/replaces the CTS field.
            var runToken = cts.Token;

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
            var installedBroadcast = broadcast;
            runTask = Task.Run(async () =>
            {
                try
                {
                    // Captured locals only (issue #311): this generation's
                    // app/token, never the shared fields, which a later
                    // Stop/start may already have replaced or nulled by
                    // the time this delegate gets scheduled.
                    await app.RunAsync(runToken).ConfigureAwait(false);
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

                    // Generation-guarded (issue #311): a stale generation's
                    // exit must never flip a newer generation's flag.
                    FlipNotRunningIfCurrent(generation);
                }
            }, runToken);
            _runTask = runTask;

            // The shutdown signal races alongside (issue #396; also
            // completed by a public StopAsync since issue #409): Dispose
            // flips _disposed and completes _shutdownSignal BEFORE queueing
            // its teardown behind this gate, and StopAsync completes it
            // before queueing likewise — so a start parked here before
            // ApplicationStarted wakes promptly and falls into the same
            // teardown/false path below instead of holding the gate for the
            // full 15s delay (queued Stop/Dispose wait behind it).
            var startup = await Task.WhenAny(
                started.Task,
                runTask,
                _shutdownSignal.Task,
                Task.Delay(TimeSpan.FromSeconds(15))).ConfigureAwait(false);
            if (startup == _shutdownSignal.Task)
            {
                throw new InvalidOperationException(
                    "Web server start aborted because the service was disposed or a stop was requested while waiting for the host to start listening.");
            }
            if (startup == runTask && !started.Task.IsCompletedSuccessfully)
            {
                throw new InvalidOperationException(
                    "Web server exited before it started listening (see the logged bind/start failure).");
            }

            if (startup != started.Task && startup != runTask)
            {
                throw new TimeoutException(
                    $"Web server did not start listening within 15s on port {port}.");
            }

            // Propagates a bind/start failure recorded by the run task.
            await started.Task.ConfigureAwait(false);

            // Generation-aware recheck (issue #311): the host may have
            // exited between ApplicationStarted and this continuation
            // (crash-during-start). Never report a dead generation as
            // running (stuck-true); fall into the teardown below instead.
            if (runTask.IsCompleted)
            {
                throw new InvalidOperationException(
                    "Web server exited during startup before it could be reported running.");
            }

            // Disposed/cancelled recheck (issue #347): Dispose flips
            // _disposed FIRST and only then queues behind the gate this
            // start holds, so the entry/under-gate checks above cannot
            // see a disposal that began while this start was suspended
            // at readiness — and the run token can likewise have been
            // cancelled (ApplicationStarted callback, stop racing in
            // from another thread) while runTask has not yet completed
            // its shutdown. Reporting true here would install running
            // state on a condemning instance; fall into the same
            // teardown/false path as any other failed start instead.
            if (Volatile.Read(ref _disposed) || runToken.IsCancellationRequested)
            {
                throw new InvalidOperationException(
                    "Web server start aborted because the service was disposed or its run token was cancelled during startup.");
            }

            _currentPort = ResolveBoundPort(port, app);
            FlipRunningIfCurrent(generation);
            _logger.LogInformation("Web server started successfully on http://localhost:{Port}", _currentPort);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start web server on port {Port}", port);
            FlipNotRunningIfCurrent(generation);

            // Best-effort teardown so a failed/timeout start cannot leak a
            // listening host (or its socket) into a retry or the next start.
            // Operates ONLY on this generation's captured locals
            // (issue #311): cancelling/disposing whatever the shared
            // fields point at is what let a loser's teardown kill the
            // winning generation under overlapping starts.
            try { cts?.Cancel(); } catch { }
            // One total teardown budget (issue #396): the run-task wait and
            // the host disposal share this single deadline instead of
            // stacking two 5s bounds sequentially under the gate (the gate
            // was held up to ~25s worst case with the readiness park).
            var teardownDeadline = NewTeardownDeadline();
            if (runTask != null)
            {
                try { await runTask.WaitAsync(RemainingTeardownBudget(teardownDeadline)).ConfigureAwait(false); } catch { }
            }

            if (app != null)
            {
                // Bounded (issue #347) against the shared deadline and
                // pending-tracked (issues #366/#372): this teardown runs
                // under the lifecycle gate, so a hung host disposal must
                // not hold it forever; on timeout the abandoned disposal
                // is tracked instead of vanishing — its eventual fault is
                // observed/logged, a same-port restart is refused while
                // it may still hold the listener, and the next lifecycle
                // call retries/reaps it (ReapPendingHostDisposalAsync).
                await DisposeAppBoundedUntilAsync(app, port, "failed-start teardown", teardownDeadline).ConfigureAwait(false);
            }

            try { cts?.Dispose(); } catch { }
            ClearFieldsIfCurrent(generation);

            // A start that got as far as installing the audio broadcast
            // delegate must not leave its stale closure (over the now-disposed
            // app instance's client set) in the static slot (issue #257).
            // The client count is reset only when this catch owned the
            // clear: a newer start may already have replaced the delegate
            // and counted its own clients, and a losing clearer must leave
            // that count untouched (issue #289).
            if (broadcast != null)
            {
                if (VyralBot.Core.Services.Audio.AudioWebSocketBroadcaster.ClearBroadcast(broadcast))
                {
                    VyralBot.Core.Services.Audio.AudioWebSocketBroadcaster.ResetClientCount();
                }
            }

            return false;
        }
    }

    // Evicts a /audio-ws client whose broadcast send timed out or faulted
    // (issue #380, follow-up to #365): without this the dead socket stayed
    // in the broadcast set and every later broadcast paid the full 2s
    // per-client timeout for it again. Whoever wins the
    // ConcurrentDictionary removal owns the teardown, so concurrent
    // broadcasts racing to evict the same socket abort/dispose it exactly
    // once, never resurrect it, and leave healthy clients untouched.
    // Best-effort and synchronous: a graceful CloseAsync could itself
    // stall on the dead peer and reintroduce the hang, while Abort
    // unblocks the endpoint's receive loop — whose finally still owns
    // the ConnectedClientCount decrement, so eviction must not decrement
    // here (that would double-count against the endpoint for real
    // clients, and steal a healthy client's count for injected ones).
    // The client's send gate is dropped with it (issue #393): broadcasts
    // already queued on that gate object recheck membership after
    // acquiring it and drop their frame instead of sending.
    private static void EvictFailedAudioClient(
        System.Collections.Concurrent.ConcurrentDictionary<System.Net.WebSockets.WebSocket, bool> audioClients,
        System.Collections.Concurrent.ConcurrentDictionary<System.Net.WebSockets.WebSocket, SemaphoreSlim> audioSendGates,
        System.Net.WebSockets.WebSocket ws)
    {
        if (!audioClients.TryRemove(ws, out _))
            return;

        audioSendGates.TryRemove(ws, out _);

        try { ws.Abort(); } catch { }
        try { ws.Dispose(); } catch { }
    }

    // The outstanding-send concurrency fault (issue #393): when a second
    // SendAsync is attempted while one is already outstanding, a real
    // WebSocket faults it with InvalidOperationException ("There is
    // already one outstanding 'SendAsync' call for this WebSocket
    // instance.") — there is no typed exception for this shape, so the
    // runtime's message is the only signal. It proves a send race, not a
    // dead socket, so the broadcast drops the frame without evicting.
    // Other InvalidOperationExceptions (e.g. a send fault on a dead
    // socket) keep the #388 eviction path.
    private static bool IsOutstandingSendFault(InvalidOperationException ex)
    {
        return ex.Message.Contains("one outstanding", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The port the listener actually bound. For a requested port this is the
    /// request itself; for port 0 (ephemeral) it is read back from the
    /// server's bound addresses, which Kestrel populates once listening.
    /// </summary>
    private int ResolveBoundPort(int requestedPort, WebApplication? app)
    {
        if (TryResolveBoundPort(requestedPort, app, out var boundPort))
        {
            return boundPort;
        }

        throw new InvalidOperationException(
            "Server started on ephemeral port 0 but reported no bound address.");
    }

    // Best-effort bound-port read-back (issue #377 def 2): for an ephemeral
    // request the port the listener actually bound, read from the server's
    // bound addresses; for an explicit request the request itself. Never
    // throws — pending-disposal tracking (DisposeAppBoundedAsync) keys on
    // the bound port and must not itself fault a teardown.
    private static bool TryResolveBoundPort(int requestedPort, WebApplication? app, out int boundPort)
    {
        boundPort = requestedPort;
        if (requestedPort != 0)
        {
            return true;
        }

        try
        {
            var server = app?.Services.GetService<IServer>();
            var addresses = server?.Features.Get<IServerAddressesFeature>()?.Addresses;
            if (addresses != null)
            {
                foreach (var address in addresses)
                {
                    if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Port > 0)
                    {
                        boundPort = uri.Port;
                        return true;
                    }
                }
            }
        }
        catch
        {
            // Unreadable address feature: fall through to false.
        }

        return false;
    }

    // The key under which a disposal is pending-tracked: the bound port,
    // so an ephemeral (requested 0) disposal blocks a same-BOUND-port
    // restart, not a meaningless key 0 no explicit start ever matches
    // (issue #377 def 2). Falls back to the requested port when the
    // listener never bound (no address to read back) — such a disposal
    // holds no listener and its key is never queried.
    private static int ResolveBoundPortForTracking(int requestedPort, WebApplication app)
    {
        return TryResolveBoundPort(requestedPort, app, out var boundPort)
            ? boundPort
            : requestedPort;
    }

    public async Task StopAsync()
    {
        // Serialize against Start/stop (issue #311): a stop issued while a
        // start is in flight waits for that start to settle, and a start
        // issued while this stop runs waits until the teardown below has
        // fully released the old generation — so this finally can never
        // dispose/null a newer generation's fields. Callers that abandon
        // the returned task on a timeout (WebhookCoordinatorService) only
        // abandon their await; the gate is still released when this stop
        // finishes its own bounded teardown in the background.
        // Post-Dispose guard (issue #333): Dispose already tore
        // everything down, so a later stop is an idempotent no-op —
        // matching the existing nothing-running contract.
        if (Volatile.Read(ref _disposed))
            return;
        // Wake a start parked in the readiness race (issue #409,
        // symmetric with Dispose since issue #396): without this the stop
        // queues behind the very gate the parked start holds and cannot
        // settle it until ApplicationStarted, the run task, or the 15s
        // delay wins — the explicit stop must cancel the parked start
        // promptly. Completing the signal is safe on a running/idle
        // instance too (it completes that generation's already-settled
        // race signal, and the next start races on a fresh one).
        _shutdownSignal.TrySetResult();
        await StopAsyncViaGate().ConfigureAwait(false);
    }

    // Gate-serialized stop WITHOUT the public disposed guard: Dispose
    // flips _disposed first (so racing public starts fail cleanly) and
    // then runs its own teardown through here, waiting out any
    // in-flight start on the gate exactly as a public stop would.
    private async Task StopAsyncViaGate()
    {
        // The gate is never disposed (see Dispose), so this wait always
        // completes once the waiters queued ahead have drained.
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopAsyncCore().ConfigureAwait(false);
        }
        finally
        {
            ReleaseLifecycleGate();
        }
    }

    private async Task StopAsyncCore()
    {
        // One total teardown budget for the whole stop (issues #396/#424):
        // created BEFORE the reap so the reap, the run-task wait and the
        // host disposal below all share this single monotonic deadline
        // instead of the reap spending a fresh bound ahead of it
        // (5s reap + 5s teardown = ~10s under the gate before #424).
        var teardownDeadline = NewTeardownDeadline();

        // Retry/reap a pending disposal left by an earlier timed-out
        // teardown (issue #372) BEFORE the nothing-to-tear-down bail
        // below: that bail is exactly where a cleared-fields stop would
        // otherwise skip the reap forever. Runs under the gate like
        // every lifecycle step here; bounding it by the shared deadline
        // keeps a still-hung disposal from re-blocking the gate beyond
        // the stop's one budget.
        await ReapPendingHostDisposalAsync(teardownDeadline: teardownDeadline).ConfigureAwait(false);

        // Capture this generation's handles up front (issue #311) and act
        // only on them: every await below is a point where the shared
        // fields used to be re-read — and replaced under us. The
        // generation itself is captured under _stateLock (issue #333),
        // atomic with the stamps and teardown checks that use it.
        var generation = CaptureGeneration();
        var cts = _cts;
        var app = _app;
        var runTask = _runTask;
        var broadcast = _audioBroadcast;
        var currentPort = _currentPort;

        // Only bail out when there is genuinely nothing to tear down
        // (issue #276). A crashed host flips _isRunning to false in the run
        // task's finally while _cts/_app/_audioBroadcast are still
        // installed, and the old early return on !_isRunning then skipped
        // the teardown — including the broadcast-delegate clear in the
        // finally below — leaving the stale closure in the static slot.
        if (!_isRunning && cts == null && app == null && broadcast == null)
        {
            return;
        }

        try
        {
            _logger.LogInformation("Stopping web server...");
            FlipNotRunningIfCurrent(generation);

            // Cancel the token — RunAsync internally calls Host.StopAsync when its
            // token fires, so we must NOT call app.StopAsync() ourselves or it
            // deadlocks (Host.StopAsync is not re-entrant).
            try { cts?.Cancel(); } catch { }

            // The run-task wait and the host disposal below share the
            // stop's single teardown deadline created at the top of this
            // method (issues #396/#424 — reap included): one budget under
            // the gate instead of stacked per-phase bounds, even though a
            // timed-out disposal can be abandoned safely to the
            // pending-disposal machinery (issue #366).

            // Wait for RunAsync to finish its internal shutdown
            if (runTask != null)
            {
                try { await runTask.WaitAsync(RemainingTeardownBudget(teardownDeadline)).ConfigureAwait(false); }
                catch (TimeoutException)
                {
                    _logger.LogWarning("Web server RunAsync did not complete within timeout");
                }
                catch { }
            }

            // Dispose releases Kestrel listeners. Safe to call after RunAsync completes.
            // Bounded (issue #347) against the shared deadline and
            // pending-tracked (issues #366/#372): this stop runs under
            // the lifecycle gate, so a hung host disposal must not hold
            // it forever; on timeout the abandoned disposal is tracked
            // (fault observed, same-port restart refused, retried/reaped
            // on the next lifecycle call) and does NOT get the clean
            // unconditional 'Web server stopped' below — the listener
            // may still be held.
            var disposalSettled = true;
            if (app != null)
            {
                disposalSettled = await DisposeAppBoundedUntilAsync(app, currentPort, "stop", teardownDeadline).ConfigureAwait(false);
            }

            if (disposalSettled)
            {
                _logger.LogInformation("Web server stopped");
            }
            else
            {
                _logger.LogWarning(
                    "Web server stop requested; host disposal for port {Port} is still pending — tracked and retried on the next lifecycle call; the listener may not yet be released",
                    currentPort);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error stopping web server");
        }
        finally
        {
            try { cts?.Dispose(); } catch { }
            // Generation-guarded (issue #311): only the still-current
            // generation's slot in the shared fields is cleared.
            ClearFieldsIfCurrent(generation);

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
            if (VyralBot.Core.Services.Audio.AudioWebSocketBroadcaster.ClearBroadcast(broadcast))
            {
                VyralBot.Core.Services.Audio.AudioWebSocketBroadcaster.ResetClientCount();
            }
        }
    }

    // Bounded host disposal (issue #347) with pending tracking (issue
    // #366, bugs-3/fu-71304bd6-1/-2; per-port + bound-port keying since
    // issue #377; reap retry since issue #372): both disposal sites
    // (failed-start teardown and stop) run under the lifecycle gate, so
    // the 5s bound keeps a hung disposal from holding the gate forever.
    // On timeout the disposal task is abandoned but tracked per (bound)
    // port: an observation continuation logs its eventual fault
    // (instead of leaving it unobserved) and clears that port's pending
    // state, the next lifecycle call retries/reaps it with a fresh
    // bound (issue #372), and until it settles StartAsync refuses the
    // same explicit port honestly — other ports are unaffected. Returns
    // true when the disposal settled (completed or faulted — a fault is
    // logged), false when it is still pending.
    private async Task<bool> DisposeAppBoundedAsync(WebApplication app, int port, string context)
    {
        // Standalone bounded disposal (one full teardown budget); the two
        // under-gate teardown sites call the deadline variant so their
        // run-task wait and this disposal share ONE budget (issue #396).
        return await DisposeAppBoundedUntilAsync(
            app, port, context, NewTeardownDeadline()).ConfigureAwait(false);
    }

    // Monotonic teardown deadline (issue #409): a TickCount64 instant one
    // full budget ahead. TickCount64 never moves with the wall clock, so
    // an NTP adjustment / clock change cannot extend the shared budget
    // or expire it instantly — all budget arithmetic stays on this clock.
    private static long NewTeardownDeadline()
    {
        return Environment.TickCount64 + (long)TeardownBudget.TotalMilliseconds;
    }

    // Time left until a teardown deadline, clamped at zero: WaitAsync
    // throws for negative spans other than the infinite sentinel, and an
    // expired deadline must mean "time out immediately" (the disposal is
    // then abandoned to pending tracking), never an exception (issue
    // #396). Computed on the monotonic clock (issue #409).
    private static TimeSpan RemainingTeardownBudget(long teardownDeadline)
    {
        var remainingMs = teardownDeadline - Environment.TickCount64;
        return remainingMs <= 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(remainingMs);
    }

    private async Task<bool> DisposeAppBoundedUntilAsync(WebApplication app, int port, string context, long teardownDeadline)
    {
        // Key pending tracking (and the logs below) by the port actually
        // bound, not the requested one: an ephemeral start requested 0
        // but holds its bound listener port (issue #377 def 2).
        port = ResolveBoundPortForTracking(port, app);

        Task? disposalTask = null;
        try
        {
            // Creation inside the try (issue #433): a synchronous throw
            // from DisposeAsync is then caught below as a settled
            // faulted disposal instead of escaping the method — on the
            // failed-start path that escape faulted StartAsync instead
            // of returning its honest false.
            disposalTask = app.DisposeAsync().AsTask();
            await disposalTask.WaitAsync(RemainingTeardownBudget(teardownDeadline)).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            // Track BEFORE logging (issue #433): the pending entry must
            // be retained per timeout semantics even if the logger
            // throws (exceptions inside a catch are not re-caught by
            // the sibling catch), and the warning itself is guarded so
            // a logging fault can never fault the caller — the
            // failed-start teardown would otherwise throw instead of
            // returning false and leave the port untracked, so a later
            // start could bind over the still-held listener. Same class
            // as DeckServer disposal (#411/#414/#419) and the reap logs
            // (#398/#415/#418). A null task means creation itself threw
            // the timeout before any disposal existed to track.
            if (disposalTask != null)
            {
                TrackPendingDisposal(disposalTask, port);
            }

            try
            {
                _logger.LogWarning(
                    "Web server host disposal did not complete within timeout during {Context}; disposal is still pending and the listener on port {Port} may still be held (the abandoned disposal continues in the background and any eventual fault will be logged)",
                    context, port);
            }
            catch
            {
                // A logging fault must not fault the caller; the
                // pending tracking above already stands.
            }

            return false;
        }
        catch (Exception ex)
        {
            try
            {
                _logger.LogWarning(ex, "Web server host disposal failed during {Context} on port {Port}", context, port);
            }
            catch
            {
                // A logging fault must not fault the caller (issue #433).
            }

            return true;
        }
    }

    private void TrackPendingDisposal(Task disposalTask, int port)
    {
        lock (_stateLock)
        {
            // Per-port slot (issue #377 def 1): tracking a disposal for
            // this port replaces only this port's previous entry (an older
            // entry's continuation identity-checks before removing, so it
            // can never clear the newer entry) and never evicts another
            // port's pending disposal.
            _pendingDisposals[port] = disposalTask;
        }

        _ = disposalTask.ContinueWith(
            completed =>
            {
                // Finally-clear around the fault logging (issue #377
                // def 3): the clear runs even when the logger throws, so a
                // logging fault can never strand this port's tracked
                // pending state forever.
                try
                {
                    if (completed.IsFaulted)
                    {
                        try
                        {
                            // Reading Exception observes the fault so it cannot
                            // surface as an unobserved task exception (fu-71304bd6-2).
                            _logger.LogError(completed.Exception,
                                "Abandoned web server host disposal faulted (port {Port}); the listener release failed",
                                port);
                        }
                        catch
                        {
                            // A logging fault must not strand the pending
                            // tracking cleared in the finally below.
                        }
                    }
                }
                finally
                {
                    lock (_stateLock)
                    {
                        // Identity-guarded: only this disposal's own entry
                        // is removed — a newer disposal tracked for the
                        // same port in the meantime keeps its entry.
                        if (_pendingDisposals.TryGetValue(port, out var tracked)
                            && ReferenceEquals(tracked, completed))
                        {
                            _pendingDisposals.Remove(port);
                        }
                    }
                }
            },
            TaskScheduler.Default);
    }

    private bool IsDisposalPendingForPort(int port)
    {
        lock (_stateLock)
        {
            if (_pendingDisposals.TryGetValue(port, out var pending))
            {
                if (!pending.IsCompleted)
                {
                    return true;
                }

                // Self-heal a completed entry whose continuation clear has
                // not run yet; the continuation's identity check makes the
                // double-clear harmless. (Per-port: only this port's entry
                // is read or pruned — other ports' pendings neither block
                // nor are disturbed, issue #377 def 1.)
                _pendingDisposals.Remove(port);
            }

            return false;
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
        catch (ArgumentOutOfRangeException)
        {
            // Defence in depth (issue #366, bugs-2): StartAsyncCore
            // validates the range up front, but this probe must never
            // throw for an out-of-range port either.
            return false;
        }
    }

    // Per-request sounds-root provider (issue #528): delegates every lookup
    // to a PhysicalFileProvider rooted at the sounds directory that is
    // current AT LOOKUP TIME, so a profile switch (SoundService re-points
    // its directory on the #395 registry seam) is followed by the /sounds
    // surface without restarting the host. All static-file semantics
    // (content types, range/conditional requests, subpath containment,
    // NotFound fall-through to the legacy wwwroot provider) stay with
    // PhysicalFileProvider/UseStaticFiles — this type only picks WHICH
    // root. One provider is cached per resolved directory under a lock;
    // a provider replaced by a switch is deliberately not disposed (a
    // Dispose racing an in-flight request that already captured it could
    // fault that request's watcher, and profile switches are rare,
    // user-initiated events — the replaced watcher's FileSystemWatcher
    // is left to GC finalization, the same no-dispose treatment the
    // previously captured build-time provider always had).
    private sealed class CurrentSoundsDirectoryFileProvider : IFileProvider
    {
        private readonly IServiceProvider _parentServices;
        private readonly object _providerLock = new();
        private string? _providerRoot;
        private PhysicalFileProvider? _provider;

        public CurrentSoundsDirectoryFileProvider(IServiceProvider parentServices)
        {
            _parentServices = parentServices;
        }

        public IFileInfo GetFileInfo(string subpath)
        {
            var provider = ResolveCurrentProvider();
            return provider?.GetFileInfo(subpath) ?? new NotFoundFileInfo(subpath);
        }

        public IDirectoryContents GetDirectoryContents(string subpath)
        {
            var provider = ResolveCurrentProvider();
            return provider?.GetDirectoryContents(subpath) ?? new NotFoundDirectoryContents();
        }

        public IChangeToken Watch(string filter)
        {
            var provider = ResolveCurrentProvider();
            return provider?.Watch(filter) ?? NullChangeToken.Singleton;
        }

        private PhysicalFileProvider? ResolveCurrentProvider()
        {
            var soundsDirectory = _parentServices
                .GetService<VyralBot.Core.Services.Audio.ISoundService>()
                ?.GetSoundsDirectory();
            if (string.IsNullOrEmpty(soundsDirectory) || !Directory.Exists(soundsDirectory))
            {
                return null;
            }

            lock (_providerLock)
            {
                if (_provider == null
                    || !string.Equals(_providerRoot, soundsDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    _providerRoot = soundsDirectory;
                    _provider = new PhysicalFileProvider(soundsDirectory);
                }

                return _provider;
            }
        }
    }

    public void Dispose()
    {
        // Flip the disposed flag FIRST (issue #333): from here on, public
        // StartAsync fails cleanly with false and StopAsync is a no-op,
        // so nothing queued behind this teardown can resurrect a
        // generation. Route the teardown itself through
        // StopAsyncViaGate (which bypasses the public guard) instead of
        // leaking the app/CTS (issue #276): a crashed instance already
        // flipped _isRunning to false but still holds its installed
        // delegate in _audioBroadcast, and an in-flight start has
        // neither flag yet — the stop waits on the lifecycle gate for
        // any in-flight start to settle, then tears that generation
        // down (issue #311). A start queued on the gate at that point
        // drains through it and observes _disposed, failing cleanly.
        Volatile.Write(ref _disposed, true);
        // Wake a start parked in the readiness race (issue #396): without
        // this it cannot observe _disposed until ApplicationStarted, the
        // run task, or the 15s delay wins — while this teardown queues
        // behind the very gate that start holds.
        _shutdownSignal.TrySetResult();
        // Every Dispose call funnels through the gate-serialized stop
        // (a repeat/concurrent call no-ops in the core once drained).
        try { StopAsyncViaGate().GetAwaiter().GetResult(); }
        catch { }
        // The gate is deliberately NOT disposed. SemaphoreSlim.Dispose
        // does not fault async waiters already queued on it — they hang
        // forever (only a wait STARTED on an already-disposed semaphore
        // throws ObjectDisposedException) — and waiters can queue until
        // this method returns, so disposing here could strand a queued
        // caller, and a concurrent Dispose's own GetResult above,
        // indefinitely. Left undisposed, queued waiters drain through
        // the gate and complete cleanly, and the semaphore is reclaimed
        // by GC: the async WaitAsync path never materialises
        // AvailableWaitHandle, so no kernel handle leaks either
        // (issue #333 review).
        GC.SuppressFinalize(this);
    }
}
