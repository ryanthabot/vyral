using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VyralBot.Core.Services.Counters;
using VyralBot.Core.Services.Songs;
using VyralBot.Core.Services.StreamStatus;
using VyralBot.Data;

namespace VyralBot.UI.Services.VyralDeck;

/// <summary>
/// LAN-only companion server for the VyralDeck mobile app. Own Kestrel host
/// (separate from the webhook web server) listening on all interfaces so a
/// phone on the same network can reach it — it is OFF by default, started from
/// the StreamDeck page, and every WebSocket connection must carry a paired
/// device token (PIN pairing, see <see cref="DeckPairingStore"/>).
///
/// Endpoints:
///   GET  /vyraldeck/info          identity JSON (no auth — lets the phone verify the host)
///   POST /vyraldeck/pair          {pin, deviceName} → {token} (rate-limited)
///   GET  /vyraldeck/ws?token=…    the authenticated session WebSocket
/// Plus a UDP discovery responder on port 5198 ("VYRALDECK_DISCOVER" broadcast).
/// </summary>
public sealed class DeckServer : IDisposable
{
    public const int DefaultPort = 5199;
    public const int DiscoveryPort = 5198;
    private const int ProtocolVersion = 1;

    private static readonly string[] TrackedPlatforms = ["Twitch", "Kick", "YouTube"];

    // Web defaults camel-case dictionary keys too, which would rename the
    // live-state keys "Twitch"/"Kick"/"YouTube" to "twitch"/"kick"/"youTube" —
    // the mobile app looks them up with their PascalCase names (PROTOCOL.md),
    // so dictionary keys must keep their .NET spelling. Class properties still
    // serialize camelCase per the protocol.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DictionaryKeyPolicy = null,
    };

    // Per-client socket bound (issue #392, mirroring the /audio-ws 2s
    // bound from #365): deck payloads are tiny JSON frames over a LAN
    // socket, so a send/close that cannot finish inside this window is
    // stalled (half-open or never-reading phone), not slow.
    private static readonly TimeSpan ClientSocketTimeout = TimeSpan.FromSeconds(2);

    // One total stop budget (issue #424, mirroring WebServerService's
    // #396 teardown budget): StopAsync's phases — client closes, the
    // run-task wait and the host disposal — SHARE this single monotonic
    // deadline instead of each spending its own bound sequentially
    // (2s + 5s + 5s &asymp; 12s before #424, sync-blocked by Dispose).
    // Whatever remains unsettled at the deadline is abandoned to the
    // per-port pending-disposal tracking (disposal) or aborted sockets
    // (closes), exactly as the per-phase bounds behaved — just capped
    // in total. TickCount64-based, immune to wall-clock adjustments.
    private static readonly TimeSpan StopTeardownBudget = TimeSpan.FromSeconds(5);

    private readonly ILogger<DeckServer> _logger;
    private readonly DeckPairingStore _pairing;
    private readonly DeckLayoutStore _layout;
    private readonly DeckActionExecutor _executor;
    private readonly IStreamLiveRegistry _liveRegistry;

    // Stream-context sources for the live-state payload. Resolved lazily and
    // optionally: when a service is not registered the matching state key is
    // simply omitted (older/newer clients both tolerate that).
    private readonly IServiceProvider _services;
    private ISongRequestService? _songRequests;
    private IDataService? _dataService;
    private IDeathCounterService? _deathCounter;

    private WebApplication? _app;
    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private Task? _discoveryTask;
    private UdpClient? _discoveryUdp;
    private CancellationTokenSource? _discoveryCts;
    private Timer? _statePump;
    private int _port;
    private volatile bool _isRunning;

    // Run-generation stamp (issue #532, mirroring WebServerService #311/#333):
    // stamped at every StartAsync dispatch under _stateLock, and advanced
    // again by StopAsync / the failed-start teardown BEFORE they cancel the
    // run token, so the run-task exit observer (AttachRunTaskExitObserver)
    // can tell an unexpected host exit from an intentional stop. The
    // running claim and the observer's flip are both made under
    // _stateLock against this stamp: a fault landing between StartAsync's
    // post-grace IsCompleted check and its _isRunning=true claim either
    // fails the locked recheck (host already completed) or is flipped and
    // reported by the observer immediately after the claim — it can no
    // longer be overwritten into a permanent false "running".
    private int _runGeneration;

    /// <summary>
    /// Test seam (issue #532): when set, StartAsync dispatches this factory
    /// instead of Task.Run(() =&gt; app.RunAsync(...)) so a test can fault the
    /// run task at a controlled instant (e.g. just after the 300ms grace
    /// check). Null in production. The UI project grants InternalsVisibleTo
    /// to the test project, so this stays internal.
    /// </summary>
    internal Func<CancellationToken, Task>? RunTaskFactoryForTests { get; set; }

    private readonly ConcurrentDictionary<DeckClientConnection, byte> _clients = new();

    // Abandoned host disposals still in flight after a bounded stop
    // timed out (issue #402, mirroring WebServerService #366/#377):
    // keyed by port, cleared by an identity-guarded continuation.
    private readonly Dictionary<int, Task> _pendingDisposals = new();
    private readonly object _pendingDisposalLock = new();

    private readonly object _stateLock = new();
    private string _lastStateJson = "";

    public DeckServer(
        ILogger<DeckServer> logger,
        DeckPairingStore pairing,
        DeckLayoutStore layout,
        DeckActionExecutor executor,
        IStreamLiveRegistry liveRegistry,
        IServiceProvider services)
    {
        _logger = logger;
        _pairing = pairing;
        _layout = layout;
        _executor = executor;
        _liveRegistry = liveRegistry;
        _services = services;

        // Layout edits (desktop or phone) rebroadcast to every connected client.
        _layout.LayoutChanged += OnLayoutChanged;
        _liveRegistry.StreamLiveChanged += OnLiveChanged;

        // Unpairing a device must also drop its live WebSocket session.
        _pairing.DeviceRemoved += OnDeviceRemoved;
    }

    public bool IsRunning => _isRunning;
    public int Port => _port;
    public int ClientCount => _clients.Count;

    /// <summary>e.g. "192.168.1.20" — the address phones should connect to.</summary>
    public string LanAddress => GetPrimaryLanAddress();

    public event EventHandler<bool>? IsRunningChanged;
    public event EventHandler<int>? ClientsChanged;
    public event Action<string>? LogLine;

    // ── lifecycle ────────────────────────────────────────────────────────

    public async Task<bool> StartAsync(int port = DefaultPort)
    {
        if (_isRunning)
        {
            return true;
        }

        // A previous host's disposal may still be pending after a bounded
        // stop timed out (issue #402) — its listener may not yet be
        // released, so refuse the same port honestly until it settles
        // instead of binding against a half-disposed host.
        if (IsDisposalPendingForPort(port))
        {
            Log($"Port {port} is still being released (previous server disposal pending) — try again in a moment.");
            return false;
        }

        if (!IsTcpPortFree(port))
        {
            Log($"Port {port} is already in use — pick another in the port box.");
            return false;
        }

        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.ListenAnyIP(port, listenOptions =>
                {
                    listenOptions.Protocols = HttpProtocols.Http1;
                });
            });
            builder.Logging.SetMinimumLevel(LogLevel.Warning);

            _app = builder.Build();
            _app.UseWebSockets();

            _app.Map("/vyraldeck/info", async (HttpContext context) =>
            {
                context.Response.ContentType = "application/json";
                var devices = await _pairing.GetDevicesAsync().ConfigureAwait(false);
                await context.Response.WriteAsync(JsonSerializer.Serialize(new
                {
                    app = "VyralDeck",
                    serverName = Environment.MachineName,
                    protocol = ProtocolVersion,
                    tcpPort = _port,
                    discoveryPort = DiscoveryPort,
                    pairedDevices = devices.Count,
                }, Json), context.RequestAborted).ConfigureAwait(false);
            });

            _app.MapPost("/vyraldeck/pair", async (HttpContext context) =>
            {
                PairRequest? request = null;
                try
                {
                    request = await context.Request.ReadFromJsonAsync<PairRequest>(Json, context.RequestAborted)
                        .ConfigureAwait(false);
                }
                catch (System.Text.Json.JsonException)
                {
                }

                if (request is null)
                {
                    context.Response.StatusCode = 400;
                    return;
                }

                var (device, error) = await _pairing.TryPairAsync(request.Pin, request.DeviceName).ConfigureAwait(false);
                context.Response.ContentType = "application/json";
                if (device is null)
                {
                    context.Response.StatusCode = 403;
                    await context.Response.WriteAsync(JsonSerializer.Serialize(new
                    {
                        ok = false,
                        error = error ?? "Pairing failed.",
                    }, Json), context.RequestAborted).ConfigureAwait(false);
                    return;
                }

                Log($"Paired new device '{device.Name}'.");
                await context.Response.WriteAsync(JsonSerializer.Serialize(new
                {
                    ok = true,
                    token = device.Token,
                    serverName = Environment.MachineName,
                    protocol = ProtocolVersion,
                }, Json), context.RequestAborted).ConfigureAwait(false);
            });

            _app.Map("/vyraldeck/ws", async (HttpContext context) =>
            {
                var token = context.Request.Query["token"].ToString();
                var device = await _pairing.ValidateTokenAsync(token).ConfigureAwait(false);
                if (device is null || !context.WebSockets.IsWebSocketRequest)
                {
                    context.Response.StatusCode = device is null ? 401 : 400;
                    return;
                }

                // The mobile client offers the "vyraldeck" sub-protocol; echo it
                // back when present (dart:io tolerates its absence, but strict
                // clients — e.g. browsers — refuse a handshake that ignores it).
                var offeredProtocols = context.Request.Headers.SecWebSocketProtocol.ToString();
                var subProtocol = offeredProtocols.Contains("vyraldeck", StringComparison.OrdinalIgnoreCase)
                    ? "vyraldeck"
                    : null;
                var ws = await context.WebSockets.AcceptWebSocketAsync(subProtocol).ConfigureAwait(false);
                await HandleClientAsync(ws, device, context.RequestAborted).ConfigureAwait(false);
            });

            _cts = new CancellationTokenSource();
            _port = port;

            // Captured synchronously before dispatch (issue #532): the run
            // task and its exit observer act on this generation's locals,
            // never on the shared fields a later Stop/start may replace.
            var runGeneration = StampNextRunGeneration();
            var runApp = _app;
            var runToken = _cts.Token;
            var runTask = RunTaskFactoryForTests is { } factory
                ? factory(runToken)
                : Task.Run(async () =>
                {
                    try
                    {
                        await runApp.RunAsync(runToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "VyralDeck server crashed");
                        Log($"Server error: {ex.Message}");
                    }
                    // No _isRunning flip here (issue #532): the exit
                    // observer below is the single owner of the flip +
                    // IsRunningChanged(false) + honest log, so the
                    // transition is observed exactly once, generation-
                    // guarded, instead of racing the claim below.
                }, runToken);
            _runTask = runTask;
            AttachRunTaskExitObserver(runTask, runGeneration);

            StartDiscoveryResponder();
            StartStatePump();

            // Give Kestrel a beat to bind before reporting success — but
            // only claim running if the host is still alive after the grace
            // (issue #485, mirroring the WebServerService start-honesty
            // pins): a bind fault inside the window (e.g. the port grabbed
            // after IsTcpPortFree released it) faults RunAsync, whose
            // catch already logged the crash — claiming success here would
            // overwrite that and report a dead server as running. Fall
            // into the catch below, which logs the failure, tears down,
            // and returns false.
            await Task.Delay(300).ConfigureAwait(false);
            if (_runTask is { IsCompleted: true })
            {
                throw new InvalidOperationException(
                    "VyralDeck server exited during startup before it could be reported running (see the logged bind/start failure).");
            }

            // Locked claim recheck (issue #532): the IsCompleted check
            // above and this claim are not atomic against a fault landing
            // between them — recheck liveness and generation under
            // _stateLock, the same lock the exit observer flips under, so
            // a host that completed in the gap fails here (catch teardown,
            // honest false) instead of being overwritten to running. A
            // fault landing after this lock is flipped + reported by the
            // observer promptly (see the post-claim recheck below).
            lock (_stateLock)
            {
                if (_runGeneration != runGeneration || runTask.IsCompleted)
                {
                    throw new InvalidOperationException(
                        "VyralDeck server exited during startup before it could be reported running (see the logged bind/start failure).");
                }

                _isRunning = true;
            }

            IsRunningChanged?.Invoke(this, true);

            // Post-claim recheck (issue #532): if the run task exited
            // between the locked claim and the true event above, the
            // observer may already have flipped _isRunning false and fired
            // false — re-fire false so the LAST status event is honest,
            // and skip the "Server running" line. If the observer has not
            // run yet (_isRunning still true here) it flips + fires +
            // logs promptly after this return; either way the final
            // status is the observer's honest one.
            if (runTask.IsCompleted && IsCurrentRunGeneration(runGeneration) && !_isRunning)
            {
                IsRunningChanged?.Invoke(this, false);
                return true;
            }

            Log($"Server running on {LanAddress}:{port} (LAN only).");
            return true;
        }
        catch (Exception ex)
        {
            // Guarded (issue #414): a throwing logger must not skip the
            // teardown below (Log() itself is already guarded the same way).
            try { _logger.LogError(ex, "Failed to start VyralDeck server on port {Port}", port); }
            catch { }

            Log($"Could not start server: {ex.Message}");
            _isRunning = false;

            // Invalidate this generation's exit observer FIRST (issue
            // #532): the teardown below cancels the run token, and that
            // completion must not look like an unexpected exit — this
            // catch already logs the honest failure and owns teardown.
            StampNextRunGeneration();

            // Best-effort failed-start teardown (issue #485): a start that
            // got as far as dispatching the run task may already have
            // started the discovery responder / state pump and owns a host
            // — none of that may leak past a failed start (StopAsync is a
            // no-op while _isRunning is false, so nothing else would ever
            // stop them). One shared stop-budget deadline bounds the run
            // wait + host disposal together, mirroring StopAsync (#424);
            // an abandoned disposal is pending-tracked per port by
            // DisposeAppBoundedAsync exactly as on the stop path.
            try
            {
                StopStatePump();
                try { _cts?.Cancel(); } catch { }
                var teardownDeadline = NewStopDeadline();
                if (_runTask is { } run)
                {
                    try { await run.WaitAsync(RemainingStopBudget(teardownDeadline)).ConfigureAwait(false); }
                    catch { }
                }

                StopDiscoveryResponder();
                if (_app is { } failedApp)
                {
                    await DisposeAppBoundedAsync(failedApp, port, teardownDeadline).ConfigureAwait(false);
                }
            }
            catch (Exception teardownEx)
            {
                try { _logger.LogWarning(teardownEx, "VyralDeck failed-start teardown errored on port {Port}", port); }
                catch { }
            }
            finally
            {
                try { _cts?.Dispose(); } catch { }
                _cts = null;
                _runTask = null;
                _app = null;
            }

            return false;
        }
    }

    public async Task StopAsync()
    {
        if (!_isRunning || _cts is null)
        {
            return;
        }

        // Invalidate the run-task exit observer FIRST (issue #532): the
        // completion this stop causes by cancelling below is intentional
        // and must not false-alarm as an unexpected exit — StopAsync owns
        // the honest stopped/pending reporting. Stamped under _stateLock
        // so the observer's generation check is atomic with the claim.
        StampNextRunGeneration();
        _isRunning = false;

        // One total monotonic budget for the whole stop (issue #424):
        // created first so every phase below draws from the same
        // deadline — closes keep their stricter per-client 2s cap as a
        // min() inside CloseAsync, the run wait and the host disposal
        // share whatever remains. Dispose sync-blocks on this path, so
        // the bounded total is also the worst-case Dispose block.
        var stopDeadline = NewStopDeadline();

        StopStatePump();

        // Close concurrently (issue #392): each close is internally
        // bounded, but awaiting them sequentially still let one stalled
        // phone serialize shutdown behind every other client's close.
        await Task.WhenAll(_clients.Keys.Select(client => client.CloseAsync(RemainingStopBudget(stopDeadline))))
            .ConfigureAwait(false);
        _clients.Clear();
        ClientsChanged?.Invoke(this, 0);

        _cts.Cancel();
        if (_runTask is { } run)
        {
            try
            {
                await run.WaitAsync(RemainingStopBudget(stopDeadline)).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        StopDiscoveryResponder();

        // Bounded host disposal (issue #402, mirroring WebServerService
        // #347/#366): a hung DisposeAsync must not hang shutdown forever.
        // On timeout the disposal is abandoned but tracked as pending for
        // this port (see DisposeAppBoundedAsync), StartAsync refuses the
        // same port until it settles, and this stop does not claim a clean
        // "Server stopped" while the listener may still be held.
        var port = _port;
        var disposalSettled = true;
        if (_app is not null)
        {
            // Within the stop's shared deadline (issue #424): an expired
            // budget means the disposal is abandoned to pending tracking
            // immediately rather than earning a fresh 5s.
            disposalSettled = await DisposeAppBoundedAsync(_app, port, stopDeadline).ConfigureAwait(false);
        }

        _cts.Dispose();
        _cts = null;
        _runTask = null;
        _app = null;
        IsRunningChanged?.Invoke(this, false);
        if (disposalSettled)
        {
            Log("Server stopped.");
        }
        else
        {
            Log($"Server stop requested; host disposal for port {port} is still pending — the listener may not yet be released.");
        }
    }

    // Generation stamp/capture under _stateLock (issue #532, mirroring
    // WebServerService #333): the increment and the observer/claim checks
    // are atomic with respect to each other — no bare read-modify-write
    // racing a teardown's stamped generation read.
    private int StampNextRunGeneration()
    {
        lock (_stateLock)
        {
            return ++_runGeneration;
        }
    }

    private bool IsCurrentRunGeneration(int generation)
    {
        lock (_stateLock)
        {
            return _runGeneration == generation;
        }
    }

    // ── run-task exit observation (issue #532) ───────────────────────────
    // Attached to the run task at dispatch, before the bind grace: when
    // the host exits on its own — including a bind fault surfacing JUST
    // AFTER StartAsync's post-grace completed-check (heavy load delaying
    // the fault) — this continuation self-reports promptly, without
    // waiting for the next lifecycle call: it flips _isRunning false
    // (generation-guarded, under _stateLock — the same lock as the
    // claim), fires IsRunningChanged(false), stops the state pump and
    // discovery responder this generation started (StopAsync is a no-op
    // once _isRunning is false, so nothing else would ever stop them),
    // and logs the honest fault state. Intentional stops cannot
    // false-alarm: StopAsync and the failed-start teardown advance the
    // generation BEFORE cancelling, so their completions are stale here.
    private void AttachRunTaskExitObserver(Task runTask, int generation)
    {
        _ = runTask.ContinueWith(
            completed => OnRunTaskExited(generation, completed),
            TaskScheduler.Default);
    }

    private void OnRunTaskExited(int generation, Task completed)
    {
        // Observe any fault first, whatever the generation (reading
        // Exception keeps it from surfacing as unobserved).
        Exception? fault = completed.IsFaulted ? completed.Exception : null;

        bool wasRunning;
        lock (_stateLock)
        {
            if (_runGeneration != generation)
            {
                // Intentional stop / failed-start teardown / superseded
                // generation: that owner already reported honestly.
                return;
            }

            wasRunning = _isRunning;
            _isRunning = false;
        }

        if (!wasRunning)
        {
            // Exited during the startup grace before the claim (or
            // concurrently with it): StartAsync's completed-checks and
            // failed-start teardown own the honest false + logs, and no
            // running event was ever fired for this generation.
            return;
        }

        // A restart racing this cleanup stamps a new generation before
        // claiming (300ms grace first), so this recheck keeps the old
        // generation's false/log from landing on a successor's claim.
        if (!IsCurrentRunGeneration(generation))
        {
            return;
        }

        StopStatePump();
        StopDiscoveryResponder();

        // Guarded (issue #414): a throwing logger must not skip the
        // honest status event below.
        try
        {
            _logger.LogError(fault, "VyralDeck server exited unexpectedly; marking not running");
        }
        catch
        {
        }

        // Event before the log line: the page's LogLine handler overwrites
        // the status text, so the honest fault line lands last.
        IsRunningChanged?.Invoke(this, false);
        Log("Server exited unexpectedly — no longer running.");
    }

    // Bounded host disposal (issue #402, mirroring WebServerService
    // #347/#366/#377): returns true when the disposal settled (completed
    // or faulted — a fault is logged here), false when it is still
    // pending after the bound. An abandoned disposal is tracked per
    // port: an observation continuation logs its eventual fault (instead
    // of leaving it unobserved) and clears the pending entry, and until
    // it settles StartAsync refuses the same port honestly. The timeout/
    // fault warnings here are try/catch-guarded (issue #414) so a throwing
    // logger can never fault shutdown or lose the pending tracking.
    // Monotonic stop deadline (issue #424): a TickCount64 instant one
    // full budget ahead; never wall-clock, so a clock adjustment cannot
    // extend or instantly expire the shared budget.
    private static long NewStopDeadline()
    {
        return Environment.TickCount64 + (long)StopTeardownBudget.TotalMilliseconds;
    }

    // Time left until a stop deadline, clamped at zero: WaitAsync throws
    // for negative spans other than the infinite sentinel, and an expired
    // deadline must mean "time out immediately" (the disposal is then
    // abandoned to pending tracking), never an exception.
    private static TimeSpan RemainingStopBudget(long stopDeadline)
    {
        var remainingMs = stopDeadline - Environment.TickCount64;
        return remainingMs <= 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(remainingMs);
    }

    private async Task<bool> DisposeAppBoundedAsync(WebApplication app, int port)
    {
        // Standalone bounded disposal (one full stop budget); the stop
        // path calls the deadline variant so closes, the run wait and
        // this disposal share ONE total budget (issue #424).
        return await DisposeAppBoundedAsync(app, port, NewStopDeadline()).ConfigureAwait(false);
    }

    private async Task<bool> DisposeAppBoundedAsync(WebApplication app, int port, long stopDeadline)
    {
        Task? disposalTask = null;
        try
        {
            // Creation inside the try (issue #461, mirroring WebServer
            // #433/#453): a synchronous throw from DisposeAsync is then
            // caught below as a settled faulted disposal instead of
            // escaping the method — escaping faulted StopAsync before
            // its cleanup (CTS/app clearing, the honest stopped/pending
            // line) and left the fault unlogged and untracked.
            disposalTask = app.DisposeAsync().AsTask();
            await disposalTask.WaitAsync(RemainingStopBudget(stopDeadline)).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            // Track BEFORE logging (issue #414): the pending entry must be
            // retained per timeout semantics even if the logger throws, and
            // the warning itself is guarded so a logging fault can never
            // fault StopAsync cleanup (same class as WebServer #377/#398).
            // A null task means creation itself threw the timeout before
            // any disposal existed to track (issue #461).
            if (disposalTask != null)
            {
                TrackPendingDisposal(disposalTask, port);
            }

            try
            {
                _logger.LogWarning(
                    "VyralDeck host disposal did not complete within the stop budget (5s total shared with closes/run-wait, issue #424); disposal is still pending and the listener on port {Port} may still be held (the abandoned disposal continues in the background and any eventual fault will be logged)",
                    port);
            }
            catch
            {
                // A logging fault must not fault shutdown; the pending
                // tracking above already stands.
            }

            return false;
        }
        catch (Exception ex)
        {
            try
            {
                _logger.LogWarning(ex, "VyralDeck host disposal failed on port {Port}", port);
            }
            catch
            {
                // A logging fault must not fault shutdown (issue #414).
            }

            return true;
        }
    }

    private void TrackPendingDisposal(Task disposalTask, int port)
    {
        lock (_pendingDisposalLock)
        {
            _pendingDisposals[port] = disposalTask;
        }

        _ = disposalTask.ContinueWith(
            completed =>
            {
                // Finally-clear around the fault logging: the clear runs
                // even when the logger throws, so a logging fault can
                // never strand this port's pending state forever.
                try
                {
                    if (completed.IsFaulted)
                    {
                        try
                        {
                            // Reading Exception observes the fault so it
                            // cannot surface as an unobserved task exception.
                            _logger.LogError(completed.Exception,
                                "Abandoned VyralDeck host disposal faulted (port {Port}); the listener release failed",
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
                    lock (_pendingDisposalLock)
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
        lock (_pendingDisposalLock)
        {
            if (_pendingDisposals.TryGetValue(port, out var pending))
            {
                if (!pending.IsCompleted)
                {
                    return true;
                }

                // Self-heal a completed entry whose continuation clear has
                // not run yet; the continuation's identity check makes the
                // double-clear harmless.
                _pendingDisposals.Remove(port);
            }

            return false;
        }
    }

    // ── client session ───────────────────────────────────────────────────

    private async Task HandleClientAsync(WebSocket socket, PairedDevice device, CancellationToken ct)
    {
        var connection = new DeckClientConnection(socket, device.Token, device.Name);
        _clients[connection] = 0;
        ClientsChanged?.Invoke(this, _clients.Count);
        Log($"'{device.Name}' connected ({_clients.Count} client(s)).");

        try
        {
            var layout = await _layout.LoadAsync().ConfigureAwait(false);
            var state = await LiveStateAsync().ConfigureAwait(false);
            await SendDirectAsync(connection, new
            {
                type = "welcome",
                serverName = Environment.MachineName,
                protocol = ProtocolVersion,
                layout,
                state,
                catalog = CatalogPayload(),
            }, ct).ConfigureAwait(false);

            // The welcome state becomes the dedupe baseline for the pump.
            lock (_stateLock)
            {
                _lastStateJson = JsonSerializer.Serialize(state, Json);
            }

            var buffer = new byte[256 * 1024];
            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var message = await ReceiveTextAsync(socket, buffer, ct).ConfigureAwait(false);
                if (message is null)
                {
                    break;
                }

                await HandleMessageAsync(connection, message, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or System.IO.IOException)
        {
            // normal disconnect paths
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "VyralDeck client session error");
        }
        finally
        {
            _clients.TryRemove(connection, out _);
            ClientsChanged?.Invoke(this, _clients.Count);
            Log($"'{device.Name}' disconnected ({_clients.Count} client(s)).");
        }
    }

    private async Task HandleMessageAsync(DeckClientConnection connection, string message, CancellationToken ct)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(message);
        }
        catch (JsonException)
        {
            await SendDirectAsync(connection, new { type = "error", message = "Malformed JSON." }, ct).ConfigureAwait(false);
            return;
        }

        using (document)
        {
            var type = document.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
            switch (type)
            {
                case "press":
                {
                    var buttonId = document.RootElement.TryGetProperty("buttonId", out var id) ? id.GetString() : null;
                    var button = buttonId is null ? null : _layout.Cached.FindButton(buttonId);
                    if (button is null)
                    {
                        await SendDirectAsync(connection, new
                        {
                            type = "press_result",
                            buttonId,
                            ok = false,
                            message = "Button not found (the deck may have changed — reconnect or refresh).",
                        }, ct).ConfigureAwait(false);
                        return;
                    }

                    var result = await _executor.ExecuteAsync(button).ConfigureAwait(false);
                    await SendDirectAsync(connection, new
                    {
                        type = "press_result",
                        buttonId,
                        ok = result.Ok,
                        message = result.Message,
                    }, ct).ConfigureAwait(false);
                    return;
                }

                case "action":
                {
                    // Ad-hoc tool execution from the mobile Tools tab (no saved button).
                    var actionName = document.RootElement.TryGetProperty("actionType", out var at) ? at.GetString() : null;
                    var param1 = document.RootElement.TryGetProperty("param1", out var p1) ? p1.GetString() ?? "" : "";
                    var param2 = document.RootElement.TryGetProperty("param2", out var p2) ? p2.GetString() ?? "" : "";

                    if (!Enum.TryParse<DeckActionType>(actionName, ignoreCase: true, out var actionType))
                    {
                        await SendDirectAsync(connection, new { type = "press_result", ok = false, message = $"Unknown action '{actionName}'." }, ct)
                            .ConfigureAwait(false);
                        return;
                    }

                    var temp = new DeckButton { Label = actionName, ActionType = actionType, Param1 = param1, Param2 = param2 };
                    var result = await _executor.ExecuteAsync(temp).ConfigureAwait(false);
                    await SendDirectAsync(connection, new
                    {
                        type = "press_result",
                        ok = result.Ok,
                        message = result.Message,
                    }, ct).ConfigureAwait(false);
                    return;
                }

                case "config_set":
                {
                    try
                    {
                        var element = document.RootElement.GetProperty("layout");
                        var layout = element.Deserialize<DeckLayout>(Json);
                        if (layout is null)
                        {
                            throw new JsonException("layout was null");
                        }

                        // Persisting fires LayoutChanged → rebroadcast to every client.
                        await _layout.SaveAsync(layout).ConfigureAwait(false);
                        await SendDirectAsync(connection, new { type = "config_saved", ok = true }, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is JsonException or KeyNotFoundException)
                    {
                        await SendDirectAsync(connection, new { type = "error", message = "Could not apply the layout: " + ex.Message }, ct)
                            .ConfigureAwait(false);
                    }

                    return;
                }

                case "ping":
                    await SendDirectAsync(connection, new { type = "pong" }, ct).ConfigureAwait(false);
                    return;

                default:
                    await SendDirectAsync(connection, new { type = "error", message = $"Unknown message type '{type}'." }, ct)
                        .ConfigureAwait(false);
                    return;
            }
        }
    }

    // ── push / broadcast ─────────────────────────────────────────────────

    private void OnDeviceRemoved(string token) => _ = DisconnectDeviceAsync(token);

    /// <summary>Closes every live session belonging to a just-unpaired device.</summary>
    private async Task DisconnectDeviceAsync(string token)
    {
        var targets = _clients.Keys.Where(c => c.Token == token).ToList();
        if (targets.Count == 0)
        {
            return;
        }

        // Concurrent best-effort closes (issue #402): each CloseAsync is
        // internally bounded (#392), but awaiting them sequentially let
        // one stalled phone serialize unpair behind every other close —
        // N stalled phones paid N × the per-close bound. Fan out instead,
        // then remove and notify once with the settled count.
        await Task.WhenAll(targets.Select(client => client.CloseAsync())).ConfigureAwait(false);

        var removedAny = false;
        foreach (var client in targets)
        {
            if (_clients.TryRemove(client, out _))
            {
                removedAny = true;
            }

            Log($"Closed the session of unpaired device '{client.DeviceName}'.");
        }

        if (removedAny)
        {
            ClientsChanged?.Invoke(this, _clients.Count);
        }
    }

    /// <summary>True while a paired device has a live WebSocket session.</summary>
    public bool IsDeviceConnected(string token) =>
        _clients.Keys.Any(c => string.Equals(c.Token, token, StringComparison.Ordinal));

    private void OnLayoutChanged(DeckLayout layout)
    {
        if (_clients.IsEmpty)
        {
            return;
        }

        _ = BroadcastAsync(new { type = "config", layout });
    }

    private void OnLiveChanged(object? sender, string platform) => _ = PushStateAsync();

    /// <summary>
    /// The live-state payload: the per-platform live flags (PascalCase keys per
    /// PROTOCOL.md) plus optional stream-context strings — `nowPlaying` (song
    /// queue), `uptimeText` (same "Stream.StartedAtUtc" source the !uptime
    /// command reads), `deathCount` (the shared !death counter; unknown keys
    /// are ignorable by older clients). Every context key is omitted when its
    /// backing service/data is unavailable, so clients only ever render what
    /// exists.
    /// </summary>
    private async Task<Dictionary<string, object?>> LiveStateAsync()
    {
        var state = new Dictionary<string, object?>();
        foreach (var platform in TrackedPlatforms)
        {
            state[platform] = _liveRegistry.IsLive(platform);
        }

        var nowPlaying = await TryGetNowPlayingAsync().ConfigureAwait(false);
        if (nowPlaying is not null)
        {
            state["nowPlaying"] = nowPlaying;
        }

        var uptimeText = await TryGetUptimeTextAsync().ConfigureAwait(false);
        if (uptimeText is not null)
        {
            state["uptimeText"] = uptimeText;
        }

        var deathCount = await TryGetDeathCountAsync().ConfigureAwait(false);
        if (deathCount is not null)
        {
            state["deathCount"] = deathCount.Value.ToString(CultureInfo.InvariantCulture);
        }

        return state;
    }

    private async Task<int?> TryGetDeathCountAsync()
    {
        if (DeathCounter is not { } counters)
        {
            return null;
        }

        try
        {
            return await counters.GetCountAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "VyralDeck: could not read the death counter");
            return null;
        }
    }

    private async Task<string?> TryGetNowPlayingAsync()
    {
        if (SongRequests is not { } songs)
        {
            return null;
        }

        try
        {
            var current = await songs.GetCurrentSongRequestAsync().ConfigureAwait(false);
            var title = current?.Title?.Trim();
            return string.IsNullOrEmpty(title) ? null : title;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "VyralDeck: could not read the current song request");
            return null;
        }
    }

    /// <summary>Compact "2h 14m" uptime — same source !uptime reads.</summary>
    private async Task<string?> TryGetUptimeTextAsync()
    {
        if (DataService is not { } data)
        {
            return null;
        }

        try
        {
            var startedAtRaw = await data.GetConfigValueAsync("Stream.StartedAtUtc").ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(startedAtRaw))
            {
                return null;
            }

            if (!DateTimeOffset.TryParse(startedAtRaw, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var startedAt)
                || startedAt >= DateTimeOffset.UtcNow)
            {
                return null;
            }

            var uptime = DateTimeOffset.UtcNow - startedAt;
            return $"{(int)uptime.TotalHours}h {uptime.Minutes}m";
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "VyralDeck: could not compute stream uptime");
            return null;
        }
    }

    /// <summary>Recomputes the live state and rebroadcasts it when it changed.</summary>
    private async Task PushStateAsync()
    {
        if (_clients.IsEmpty)
        {
            return;
        }

        var state = await LiveStateAsync().ConfigureAwait(false);
        var json = JsonSerializer.Serialize(state, Json);
        lock (_stateLock)
        {
            if (json == _lastStateJson)
            {
                return;
            }

            _lastStateJson = json;
        }

        await BroadcastAsync(new { type = "state", state }).ConfigureAwait(false);
    }

    // ── state pump ───────────────────────────────────────────────────────

    /// <summary>
    /// Live flags push on StreamLiveChanged, but the context keys change on
    /// their own (next song, minute rollover) — refresh periodically while
    /// the server runs. The dedupe guard keeps idle ticks off the wire.
    /// </summary>
    private void StartStatePump()
    {
        _statePump = new Timer(
            _ => _ = PushStateAsync(),
            null,
            TimeSpan.FromSeconds(20),
            TimeSpan.FromSeconds(20));
    }

    private void StopStatePump()
    {
        _statePump?.Dispose();
        _statePump = null;
        lock (_stateLock)
        {
            _lastStateJson = "";
        }
    }

    private ISongRequestService? SongRequests =>
        _songRequests ??= _services.GetService<ISongRequestService>();

    private IDataService? DataService =>
        _dataService ??= _services.GetService<IDataService>();

    /// <summary>
    /// The death counter resolves lazily and optionally; the first successful
    /// resolution also hooks <c>CountChanged</c> so the mobile chip ticks the
    /// moment a death is counted (the 20s pump is only the fallback).
    /// </summary>
    private IDeathCounterService? DeathCounter
    {
        get
        {
            if (_deathCounter is { } cached)
            {
                return cached;
            }

            var service = _services.GetService<IDeathCounterService>();
            if (service is null)
            {
                return null;
            }

            if (Interlocked.CompareExchange(ref _deathCounter, service, null) is { } winner)
            {
                return winner;
            }

            service.CountChanged += OnDeathCountChanged;
            return service;
        }
    }

    private void OnDeathCountChanged(object? sender, int count) => _ = PushStateAsync();

    private static List<object> CatalogPayload() =>
        DeckActionCatalog.Actions
            .Select(a => (object)new
            {
                type = a.Type.ToString(),
                name = a.DisplayName,
                category = a.Category,
                param1Label = a.Param1Label,
                param2Label = a.Param2Label,
                param1Placeholder = a.Param1Placeholder,
                param2Placeholder = a.Param2Placeholder,
            })
            .ToList();

    /// <summary>
    /// Direct per-connection send (welcome / press_result / pong / error /
    /// config_saved replies — everything outside the broadcast fan-out),
    /// issue #402: the socket-layer send is bounded by
    /// <c>ClientSocketTimeout</c> regardless of the caller's token (see
    /// <c>DeckClientConnection.SendRawAsync</c>); an actual-send timeout
    /// or fault here logs per client and evicts the client (mirroring
    /// <see cref="BroadcastAsync"/> #392) instead of stalling the session's
    /// receive loop forever behind a phone that stopped reading. A
    /// caller-cancelled actual send (session token / shutdown) still
    /// propagates so the session loop takes its normal disconnect path,
    /// while a send-lock-wait timeout only drops the frame (#436) — the
    /// holder's own bounded send is what judges the client.
    /// </summary>
    private async Task SendDirectAsync(DeckClientConnection client, object payload, CancellationToken ct)
    {
        try
        {
            await client.SendAsync(payload, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            // Guarded log (issue #414): a throwing logger must not skip
            // the eviction below or fault the caller.
            try
            {
                _logger.LogWarning(ex,
                    "VyralDeck direct send timed out after {TimeoutSeconds}s to stalled client '{DeviceName}'; evicting it",
                    ClientSocketTimeout.TotalSeconds, client.DeviceName);
            }
            catch
            {
            }

            EvictFailedClient(client);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try
            {
                _logger.LogWarning(ex,
                    "VyralDeck direct send to client '{DeviceName}' failed; evicting it",
                    client.DeviceName);
            }
            catch
            {
            }

            EvictFailedClient(client);
        }
    }

    private async Task BroadcastAsync(object payload)
    {
        // Encode once per broadcast (issue #392): the previous fan-out
        // re-encoded the same payload inside the per-client send, once
        // per connected phone.
        var payloadBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, Json));
        var segment = new ArraySegment<byte>(payloadBytes);

        // Bounded per-client fan-out (issue #392, mirroring the
        // /audio-ws fix shape from #365/#380): each client's send gets
        // its own timeout and fault handling, so one stalled phone
        // neither blocks later clients in this broadcast nor hangs
        // PushStateAsync (which awaits this) indefinitely.
        //
        // The timeout budget is measured inside SendRawAsync from the
        // moment the send lock is ACQUIRED, not from this broadcast's
        // start (issue #436, mirroring the /audio-ws #401 gate fix):
        // concurrent broadcasts queue on the client's send lock, and
        // the previous shape — one CTS per client created here, covering
        // lock wait + send — let a queued broadcast's budget expire
        // mid-send and evicted a healthy client whose every send was
        // inside the bound. The broadcast therefore passes
        // CancellationToken.None; SendRawAsync bounds the lock wait
        // separately (timeout there drops only this frame) and bounds
        // the actual socket send with a fresh ClientSocketTimeout, so
        // an OperationCanceledException reaching this catch is always
        // an ACTUAL send timeout and eviction stays correct.
        var tasks = _clients.Keys.Select(async client =>
        {
            try
            {
                await client.SendRawAsync(segment, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                // Guarded log (issue #414): a throwing logger must not skip
                // the eviction below or fault the whole broadcast.
                try
                {
                    _logger.LogWarning(ex,
                        "VyralDeck broadcast send timed out after {TimeoutSeconds}s to stalled client '{DeviceName}'; evicting it and continuing with remaining clients",
                        ClientSocketTimeout.TotalSeconds, client.DeviceName);
                }
                catch
                {
                }

                EvictFailedClient(client);
            }
            catch (Exception ex)
            {
                try
                {
                    _logger.LogWarning(ex,
                        "VyralDeck broadcast send to client '{DeviceName}' failed; evicting it and continuing with remaining clients",
                        client.DeviceName);
                }
                catch
                {
                }

                EvictFailedClient(client);
            }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    // Evicts a client whose ACTUAL socket send timed out or faulted
    // (issue #392, following the /audio-ws eviction from #380; a
    // send-lock-wait timeout is not an eviction reason — it only drops
    // that broadcast's frame, issue #436): without this the dead socket stayed
    // in the client set and every later broadcast paid the full timeout
    // for it again. Whoever wins the ConcurrentDictionary removal owns
    // the teardown, so concurrent broadcasts racing to evict the same
    // client abort/dispose it exactly once. Synchronous best-effort
    // Abort/Dispose (never a graceful close, which could itself stall
    // on the dead peer) unblocks the session's receive loop, whose
    // finally still re-invokes ClientsChanged — there is no separate
    // client counter to double-count because ClientCount derives from
    // the set itself.
    private void EvictFailedClient(DeckClientConnection client)
    {
        if (!_clients.TryRemove(client, out _))
        {
            return;
        }

        client.AbortSocket();
        ClientsChanged?.Invoke(this, _clients.Count);
    }

    // ── UDP discovery ────────────────────────────────────────────────────

    private void StartDiscoveryResponder()
    {
        try
        {
            var udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
            _discoveryUdp = udp;
            _discoveryCts = new CancellationTokenSource();
            var token = _discoveryCts.Token;

            _discoveryTask = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        var result = await udp.ReceiveAsync(token).ConfigureAwait(false);
                        var text = Encoding.UTF8.GetString(result.Buffer);
                        if (!text.StartsWith("VYRALDECK_DISCOVER", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        var reply = JsonSerializer.Serialize(new
                        {
                            app = "VyralDeck",
                            serverName = Environment.MachineName,
                            tcpPort = _port,
                        }, Json);
                        var bytes = Encoding.UTF8.GetBytes(reply);
                        await udp.SendAsync(bytes, bytes.Length, result.RemoteEndPoint).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (SocketException)
                    {
                        // transient ICMP/again errors — keep serving
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "VyralDeck discovery responder error");
                    }
                }
            }, token);

            Log($"Discovery responder listening on UDP {DiscoveryPort}.");
        }
        catch (Exception ex)
        {
            // Discovery is a convenience — manual IP entry still works.
            _logger.LogWarning(ex, "Could not start UDP discovery responder on port {Port}", DiscoveryPort);
            Log($"Discovery unavailable (port {DiscoveryPort} busy) — manual IP entry still works.");
        }
    }

    private void StopDiscoveryResponder()
    {
        try
        {
            _discoveryCts?.Cancel();
            _discoveryUdp?.Dispose();
        }
        catch (Exception)
        {
        }

        _discoveryCts = null;
        _discoveryUdp = null;
        _discoveryTask = null;
    }

    // ── helpers ──────────────────────────────────────────────────────────

    private static async Task<string?> ReceiveTextAsync(WebSocket socket, byte[] buffer, CancellationToken ct)
    {
        var sb = new StringBuilder();
        bool endOfMessage;
        do
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
            endOfMessage = result.EndOfMessage;
        }
        while (!endOfMessage);

        return sb.ToString();
    }

    private static bool IsTcpPortFree(int port)
    {
        try
        {
            var probe = new TcpListener(IPAddress.Any, port);
            probe.Start();
            probe.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static string GetPrimaryLanAddress()
    {
        try
        {
            var candidates = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                            && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                            && n.GetIPProperties().GatewayAddresses.Count > 0)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.ToString());

            var address = candidates.FirstOrDefault(IsPrivateIpv4) ?? candidates.FirstOrDefault();
            return address ?? "127.0.0.1";
        }
        catch (Exception)
        {
            return "127.0.0.1";
        }
    }

    private static bool IsPrivateIpv4(string address)
    {
        if (IPAddress.TryParse(address, out var ip))
        {
            var bytes = ip.GetAddressBytes();
            return bytes.Length == 4
                && (bytes[0] == 10
                    || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                    || (bytes[0] == 192 && bytes[1] == 168));
        }

        return false;
    }

    private void Log(string message)
    {
        // Guarded (issue #414): StopAsync ends with a Log() line, so a
        // throwing logger must not fault shutdown here either. The UI
        // LogLine notification still fires — it is not logger output.
        try
        {
            _logger.LogInformation("VyralDeck: {Message}", message);
        }
        catch
        {
        }

        LogLine?.Invoke(message);
    }

    public void Dispose()
    {
        _layout.LayoutChanged -= OnLayoutChanged;
        _liveRegistry.StreamLiveChanged -= OnLiveChanged;
        _pairing.DeviceRemoved -= OnDeviceRemoved;
        if (_deathCounter is { } deaths)
        {
            deaths.CountChanged -= OnDeathCountChanged;
        }

        if (_isRunning)
        {
            StopAsync().GetAwaiter().GetResult();
        }
    }

    private sealed record PairRequest(string? Pin, string? DeviceName);

    /// <summary>One connected phone; serializes concurrent sends onto its socket.</summary>
    private sealed class DeckClientConnection
    {
        private readonly WebSocket _socket;
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        // Set (under _sendLock, before releasing it) when an ACTUAL
        // socket send times out or faults (issue #436): senders queued
        // on the lock then recheck after acquiring and drop their frame
        // instead of sending to the condemned socket — regardless of
        // whether the holder's caller has run its eviction yet.
        private volatile bool _sendFailed;

        public DeckClientConnection(WebSocket socket, string token, string deviceName)
        {
            _socket = socket;
            Token = token;
            DeviceName = deviceName;
        }

        public string Token { get; }

        public string DeviceName { get; }

        public async Task SendAsync(object payload, CancellationToken ct) =>
            await SendRawAsync(JsonSerializer.Serialize(payload, Json), ct).ConfigureAwait(false);

        public async Task SendRawAsync(string json, CancellationToken ct) =>
            await SendRawAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(json)), ct).ConfigureAwait(false);

        /// <summary>
        /// Sends already-encoded bytes (the broadcast path encodes once
        /// per fan-out, issue #392) in two separately bounded phases
        /// (issue #436, mirroring the /audio-ws #401 per-client gate):
        ///
        /// 1. Send-lock wait — bounded by the caller's token linked with
        ///    <c>ClientSocketTimeout</c> (issue #402), but a timeout or
        ///    cancellation HERE only drops this frame and returns: the
        ///    client is healthy-or-not based on the lock HOLDER's send,
        ///    never on another broadcast's queue time, so this method
        ///    neither throws nor condemns the connection for waiting.
        /// 2. Actual socket send — linked with a FRESH
        ///    <c>ClientSocketTimeout</c> created only after the lock is
        ///    acquired, so queue time never consumes the send budget.
        ///    A timeout or fault here condemns the connection
        ///    (<c>_sendFailed</c>, set before the lock is released) and
        ///    propagates, so the caller evicts (#392/#402) — and senders
        ///    queued behind this one recheck and drop their frame
        ///    instead of paying a second stall on the dead socket.
        ///
        /// Every send path — broadcast, direct replies, welcome — goes
        /// through these bounds even when the caller passes an unbounded
        /// token (e.g. a session RequestAborted that never fires for a
        /// phone that stopped reading).
        /// </summary>
        public async Task SendRawAsync(ArraySegment<byte> payload, CancellationToken ct)
        {
            // Phase 1: bounded lock wait. A timeout/cancellation while
            // queued drops only this frame (no throw, no condemnation):
            // concurrent broadcasts routinely queue here behind a
            // healthy slow send, and evicting on queue time permanently
            // killed healthy clients (issue #436).
            using (var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                waitCts.CancelAfter(ClientSocketTimeout);
                try
                {
                    await _sendLock.WaitAsync(waitCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            try
            {
                // Post-acquire recheck (mirrors the /audio-ws #401
                // membership/state recheck): if the holder's actual
                // send condemned this connection, or the socket died
                // while we queued, drop the frame instead of sending.
                if (_sendFailed || _socket.State != WebSocketState.Open)
                {
                    return;
                }

                // Phase 2: the actual send, with a fresh budget measured
                // from lock acquisition — never from the caller's start,
                // so lock-wait time cannot make a healthy send time out.
                using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                sendCts.CancelAfter(ClientSocketTimeout);
                try
                {
                    await _socket.SendAsync(
                        payload,
                        WebSocketMessageType.Text,
                        true,
                        sendCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Condemn BEFORE the finally releases the lock, so
                    // the next queued sender drops its frame at the
                    // recheck above instead of sending to this socket
                    // (and stalling again) before the holder's caller
                    // gets to evict it.
                    _sendFailed = true;
                    throw;
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }

        /// <summary>Best-effort synchronous teardown of a dead/stalled socket (issue #392).</summary>
        public void AbortSocket()
        {
            try { _socket.Abort(); } catch { }
            try { _socket.Dispose(); } catch { }
        }

        public async Task CloseAsync() => await CloseAsync(ClientSocketTimeout).ConfigureAwait(false);

        /// <summary>
        /// Bounded close capped at both the per-client
        /// <see cref="ClientSocketTimeout"/> and the caller's remaining
        /// budget (issue #424: StopAsync passes its shared stop deadline's
        /// remainder, so a stalled close can never eat past the total
        /// stop budget; the unpair path keeps the plain per-client cap).
        /// The cap is enforced non-cooperatively (issue #440): the close
        /// task itself is awaited under the cap, so a socket whose
        /// CloseAsync ignores its token cannot hang StopAsync past the
        /// budget — on expiry the socket is aborted/disposed (the same
        /// synchronous fallback as a cooperative timeout) and the
        /// abandoned close is observed by a continuation that also owns
        /// disposing the close CTS (mirroring the abandon-and-track
        /// shape of DisposeAppBoundedAsync).
        /// </summary>
        public async Task CloseAsync(TimeSpan maxDuration)
        {
            try
            {
                if (_socket.State != WebSocketState.Open)
                {
                    return;
                }

                // Bounded close (issue #392): an unbounded token
                // here let one stalled phone hang StopAsync (and
                // Dispose, which awaits it) indefinitely.
                var cap = maxDuration < ClientSocketTimeout ? maxDuration : ClientSocketTimeout;
                if (cap < TimeSpan.Zero)
                {
                    cap = TimeSpan.Zero;
                }

                var closeCts = new CancellationTokenSource();
                closeCts.CancelAfter(cap);

                Task closeTask;
                try
                {
                    closeTask = _socket.CloseAsync(
                        WebSocketCloseStatus.NormalClosure,
                        "Server stopping",
                        closeCts.Token);
                }
                catch (OperationCanceledException)
                {
                    AbortSocket();
                    closeCts.Dispose();
                    return;
                }
                catch (Exception)
                {
                    closeCts.Dispose();
                    return;
                }

                try
                {
                    await closeTask.WaitAsync(cap).ConfigureAwait(false);
                    closeCts.Dispose();
                }
                catch (TimeoutException)
                {
                    // Non-cooperative close (issue #440): the socket
                    // ignored its cancellation token, so the graceful
                    // handshake will never be observed inside the cap.
                    // Tear the socket down synchronously instead of
                    // leaving shutdown (or an unpair) waiting on it,
                    // and abandon the close task to an observation
                    // continuation that disposes the CTS when (if) the
                    // abandoned close eventually settles.
                    AbortSocket();
                    ObserveAbandonedClose(closeTask, closeCts);
                }
                catch (OperationCanceledException)
                {
                    // Graceful close timed out on a stalled cooperative
                    // peer — tear the socket down synchronously instead
                    // of leaving shutdown (or an unpair) waiting on a
                    // handshake that never comes. The close task has
                    // settled (its cancellation is what we observed),
                    // so disposing the CTS here cannot race it.
                    AbortSocket();
                    closeCts.Dispose();
                }
                catch (Exception)
                {
                    if (closeTask.IsCompleted)
                    {
                        closeCts.Dispose();
                    }
                    else
                    {
                        ObserveAbandonedClose(closeTask, closeCts);
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        // Observation for a close abandoned after the cap expired
        // (issue #440, mirroring DisposeAppBoundedAsync's tracking):
        // reading Exception observes any eventual fault so it cannot
        // surface as unobserved, and the continuation owns disposing
        // the close CTS — disposing it while the abandoned close may
        // still register on its token would race that close.
        private static void ObserveAbandonedClose(Task closeTask, CancellationTokenSource closeCts)
        {
            _ = closeTask.ContinueWith(
                completed =>
                {
                    try
                    {
                        if (completed.IsFaulted)
                        {
                            _ = completed.Exception;
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        try { closeCts.Dispose(); } catch { }
                    }
                },
                TaskScheduler.Default);
        }
    }
}
