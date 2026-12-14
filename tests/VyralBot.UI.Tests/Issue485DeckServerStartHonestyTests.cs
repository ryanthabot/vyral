using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Integrations.StreamStatus;
using VyralBot.UI.Services.VyralDeck;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #485: <see cref="DeckServer.StartAsync"/> launched
/// <c>_app.RunAsync</c> on a background task, waited a fixed 300ms bind
/// grace, then UNCONDITIONALLY set <c>_isRunning = true</c>, fired
/// <c>IsRunningChanged(true)</c>, logged "Server running" and returned
/// true. If RunAsync faulted inside that window (e.g. the port was grabbed
/// in the gap between the <c>IsTcpPortFree</c> probe releasing it and
/// Kestrel binding inside RunAsync), the run task's catch/finally had
/// already logged the crash and set <c>_isRunning = false</c> — and
/// StartAsync then overwrote that with true and reported success for a
/// dead server. The DeckServer cousin of the WebServerService
/// start-honesty class (#366/#377/#396/#433).
///
/// Staging (the genuine bind-fault path from the issue): a dedicated
/// grabber thread spin-watches the private <c>_app</c> field (assigned
/// the moment the WebApplication is built — after the port probe has
/// passed and released the port, before the run task is dispatched and
/// Kestrel binds). The instant it appears, the grabber binds and HOLDS
/// the port, so Kestrel's bind inside RunAsync faults with
/// address-in-use well inside the 300ms grace delay. An attempt where
/// Kestrel wins the race instead (grabber bind fails, start legitimately
/// succeeds) is discarded and retried with a fresh server/port, exactly
/// like the #347 staging pattern; the assertions only run on an attempt
/// where the grab provably landed before the start completed and the
/// run task provably completed (its catch logged "Server error").
///
/// Post-fix expectation: StartAsync must return false, leave
/// <c>IsRunning</c> false, fire no <c>IsRunningChanged(true)</c>, and log
/// the failure instead of "Server running".
/// </summary>
public class Issue485DeckServerStartHonestyTests
{
    [Fact]
    public async Task StartAsync_WhenRunTaskFaultsInsideBindGrace_PortGrabbedAfterProbe_MustNotReportRunning()
    {
        var staged = false;
        string? lastOutcome = null;

        for (var attempt = 1; attempt <= 8 && !staged; attempt++)
        {
            var logger = new CapturingLogger485<DeckServer>();
            var harness = CreateServer(logger);
            var runningEvents = new ConcurrentQueue<bool>();
            harness.IsRunningChanged += (_, running) => runningEvents.Enqueue(running);
            var logLines = new ConcurrentQueue<string>();
            harness.LogLine += line => logLines.Enqueue(line);

            var port = PickFreePort();
            var grabbedSockets = new List<Socket>();
            var grabSucceeded = new ManualResetEventSlim(false);
            var grabAttempted = new ManualResetEventSlim(false);
            var stopGrabber = new ManualResetEventSlim(false);
            var grabberReady = new ManualResetEventSlim(false);
            var armed = 0;

            // Spin-watch _app (see class summary): assigned right after the
            // probe passed, before Kestrel binds in the run task. The thread
            // is PRE-STARTED and hot-spinning before StartAsync is called
            // (ready signal + arm flag), so thread-start latency cannot lose
            // the probe-to-bind race. The grab bind is EXCLUSIVE: a plain
            // TcpListener bind can succeed transparently after Kestrel has
            // already bound on Windows (both sockets carrying REUSEADDR),
            // which would stage nothing — ExclusiveAddressUse makes the
            // grab fail honestly when Kestrel won, and makes Kestrel's own
            // bind fault when the grab landed first.
            var appField = RequiredField(typeof(DeckServer), "_app");
            var grabber = new Thread(() =>
            {
                grabberReady.Set();
                while (Volatile.Read(ref armed) == 0 && !stopGrabber.IsSet)
                {
                    Thread.SpinWait(20);
                }

                while (!stopGrabber.IsSet)
                {
                    if (appField.GetValue(harness) != null)
                    {
                        break;
                    }

                    Thread.SpinWait(20);
                }

                if (stopGrabber.IsSet)
                {
                    return;
                }

                try
                {
                    // The contesting grab, probe-verified against a real
                    // ListenAnyIP Kestrel host: a raw IPv6 DUAL-MODE
                    // exclusive socket held before Kestrel binds makes its
                    // bind fault with "address already in use". Lesser grabs
                    // do NOT contest it on Windows — a plain TcpListener
                    // (V6ONLY) grab, IPv4 or IPv6, coexists with the running
                    // host (REUSEADDR wildcard semantics), which is why this
                    // is a raw Socket with DualMode + ExclusiveAddressUse.
                    var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
                    socket.DualMode = true;
                    socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
                    socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse, true);
                    socket.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
                    socket.Listen(10);
                    grabbedSockets.Add(socket);
                    grabSucceeded.Set();
                }
                catch (SocketException)
                {
                    // Kestrel bound first — this attempt is a legitimate
                    // successful start, not the staged fault; discard it.
                }
                finally
                {
                    grabAttempted.Set();
                }
            })
            { IsBackground = true, Name = "Issue485PortGrabber" };

            try
            {
                grabber.Start();
                Assert.True(grabberReady.Wait(TimeSpan.FromSeconds(10)),
                    "test setup: grabber thread never became ready");
                Volatile.Write(ref armed, 1);
                var result = await harness.StartAsync(port)
                    .WaitAsync(TimeSpan.FromSeconds(20));

                // Give the grabber a moment to report its attempt if the
                // start somehow finished before it was scheduled.
                grabAttempted.Wait(TimeSpan.FromSeconds(2));

                // Staging proof, bounded-waited so it is proven not assumed:
                // (a) our grab landed, (b) the run task's catch logged
                // "Server error" (the bind faulted inside RunAsync), and
                // (c) the run task completed — post-fix StartAsync's
                // failed-start teardown also CLEARS the _runTask field, so
                // a null field after a logged crash is the completed shape;
                // pre-fix the field still holds the completed task. An
                // attempt failing any leg is a legitimate start (Kestrel
                // won the race) and is discarded/retried.
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                Task? stagedRunTask = null;
                var errorLogged = false;
                while (DateTime.UtcNow < deadline)
                {
                    stagedRunTask = RequiredField(typeof(DeckServer), "_runTask").GetValue(harness) as Task;
                    errorLogged = logLines.Any(
                        l => l.Contains("Server error", StringComparison.OrdinalIgnoreCase));
                    if (grabSucceeded.IsSet && errorLogged
                        && (stagedRunTask == null || stagedRunTask.IsCompleted))
                    {
                        break;
                    }

                    await Task.Delay(20);
                }

                stagedRunTask = RequiredField(typeof(DeckServer), "_runTask").GetValue(harness) as Task;
                errorLogged = logLines.Any(
                    l => l.Contains("Server error", StringComparison.OrdinalIgnoreCase));
                var taskSettled = stagedRunTask == null || stagedRunTask.IsCompleted;
                if (!grabSucceeded.IsSet || !errorLogged || !taskSettled)
                {
                    lastOutcome =
                        $"attempt {attempt}: grabSucceeded={grabSucceeded.IsSet}, errorLogged={errorLogged}, " +
                        $"runTask={(stagedRunTask == null ? "null(cleared)" : stagedRunTask.Status.ToString())}, result={result}";
                    continue;
                }

                // Proven staging: our socket held the port, Kestrel's bind
                // inside RunAsync faulted (the run task's catch logged
                // "Server error"), and the task completed — all inside
                // StartAsync's grace window. Now the honesty assertions:
                // pre-fix StartAsync overwrote the dead server's
                // _isRunning=false with true and returned true.
                staged = true;
                Assert.False(result,
                    "StartAsync returned true although the host faulted inside the 300ms bind " +
                    "grace (port grabbed after the probe, Kestrel bind failed): it must only " +
                    "claim running when the run task has not completed");
                Assert.False(harness.IsRunning,
                    "DeckServer reports IsRunning=true for a host that already crashed inside " +
                    "the bind grace — the unconditional _isRunning=true after Task.Delay(300) " +
                    "overwrote the run task finally's _isRunning=false");
                Assert.False(runningEvents.Contains(true),
                    "IsRunningChanged(true) fired although the server never started");

                // Failed-start teardown (acceptance: StopAsync after a
                // failed start remains safe): the generation's fields are
                // cleared so no host/discovery/pump leaks past the failure,
                // and a StopAsync afterwards is a harmless no-op.
                Assert.Null(RequiredField(typeof(DeckServer), "_runTask").GetValue(harness));
                Assert.Null(RequiredField(typeof(DeckServer), "_app").GetValue(harness));
                await harness.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(harness.IsRunning);
            }
            finally
            {
                stopGrabber.Set();
                foreach (var socket in grabbedSockets)
                {
                    try { socket.Dispose(); } catch { }
                }
                try { await harness.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
                try { harness.Dispose(); } catch { }
            }
        }

        Assert.True(staged,
            $"could not stage a bind fault inside the grace window in 8 attempts ({lastOutcome})");
    }

    // ------------------------------------------------------------------
    // Normal start unchanged: binds, reports running, serves, stops, and
    // the same port can be started again after a clean stop.
    // ------------------------------------------------------------------

    [Fact]
    public async Task StartAsync_NormalStart_BindsReportsRunningServesAndRestartsAfterStop()
    {
        var logger = new CapturingLogger485<DeckServer>();
        var harness = CreateServer(logger);
        var runningEvents = new ConcurrentQueue<bool>();
        harness.IsRunningChanged += (_, running) => runningEvents.Enqueue(running);
        var port = PickFreePort();

        try
        {
            var started = await harness.StartAsync(port).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(started);
            Assert.True(harness.IsRunning);
            Assert.Contains(true, runningEvents);

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var info = await http.GetStringAsync($"http://127.0.0.1:{port}/vyraldeck/info");
            Assert.Contains("VyralDeck", info);

            await harness.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(harness.IsRunning);

            var restarted = await harness.StartAsync(port).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(restarted, "restart on the same port after a clean stop must succeed");
            Assert.True(harness.IsRunning);
        }
        finally
        {
            try { await harness.StopAsync().WaitAsync(TimeSpan.FromSeconds(15)); } catch { }
            try { harness.Dispose(); } catch { }
        }
    }

    // ------------------------------------------------------------------
    // Occupied-port probe path unchanged: a port already held before the
    // start is refused by IsTcpPortFree with false + honest log (the
    // common case the probe has always caught).
    // ------------------------------------------------------------------

    [Fact]
    public async Task StartAsync_PortAlreadyOccupied_ProbeStillRefusesHonestly()
    {
        var logger = new CapturingLogger485<DeckServer>();
        var harness = CreateServer(logger);
        var port = PickFreePort();
        var holder = new TcpListener(IPAddress.Any, port);
        holder.Start();

        try
        {
            var started = await harness.StartAsync(port).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(started);
            Assert.False(harness.IsRunning);
        }
        finally
        {
            holder.Stop();
            try { harness.Dispose(); } catch { }
        }
    }

    // ------------------------------------------------------------------
    // Source pin: the completed-check sits between the grace delay and
    // the _isRunning=true claim, and the catch tears the failed start
    // down (discovery/pump/host) — so the honesty shape cannot silently
    // regress behind timing (mirrors the #347 behaviour+source pairing).
    // ------------------------------------------------------------------

    [Fact]
    public void StartAsync_SourcePin_RunTaskCompletedCheckBeforeRunningClaim()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        var source = File.ReadAllText(Path.Combine(
            root, "VyralBot/src/VyralBot.UI/Services/VyralDeck/DeckServer.cs"));

        var body = SourcePin.ExtractMethodBody(source,
            "public async Task<bool> StartAsync(int port = DefaultPort)");

        var delay = body.IndexOf("await Task.Delay(300)", StringComparison.Ordinal);
        var check = body.IndexOf("IsCompleted: true", StringComparison.Ordinal);
        var claim = body.IndexOf("_isRunning = true;", StringComparison.Ordinal);
        Assert.True(delay >= 0, "grace delay not found in StartAsync");
        Assert.True(check > delay,
            "run-task completed check must sit after the grace delay");
        Assert.True(claim > check,
            "_isRunning = true must sit after the run-task completed check (issue #485)");
        Assert.Contains("VyralDeck server exited during startup", body);

        // Failed-start teardown in the catch: helpers stopped, host
        // disposed through the bounded path, generation fields cleared.
        Assert.Contains("StopStatePump()", body);
        Assert.Contains("StopDiscoveryResponder()", body);
        Assert.Contains("DisposeAppBoundedAsync(failedApp, port, teardownDeadline)", body);
        Assert.Contains("_runTask = null;", body);
        Assert.Contains("_app = null;", body);
    }

    // ------------------------------------------------------------------
    // Harness / helpers (mirrors the #402 CreateServer shape)
    // ------------------------------------------------------------------

    private static DeckServer CreateServer(ILogger<DeckServer> logger)
    {
        var data = new IntegrationWave8DataService();
        var pairing = new DeckPairingStore(data, NullLogger<DeckPairingStore>.Instance);
        var layout = new DeckLayoutStore(data, NullLogger<DeckLayoutStore>.Instance);
        var provider = new ServiceCollection().BuildServiceProvider();
        var obs = new ObsRemoteBridge(NullLogger<ObsRemoteBridge>.Instance);
        var executor = new DeckActionExecutor(provider, NullLogger<DeckActionExecutor>.Instance, obs);
        var live = new StreamLiveRegistry();
        return new DeckServer(logger, pairing, layout, executor, live, provider);
    }

    private static int PickFreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(
                    dir.FullName,
                    "VyralBot/src/VyralBot.UI/Services/VyralDeck/DeckServer.cs");
                if (File.Exists(candidate))
                    return dir.FullName;

                dir = dir.Parent;
            }
        }

        return null;
    }

    private static FieldInfo RequiredField(Type type, string name)
        => type.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
           ?? throw new InvalidOperationException($"{type.Name}.{name} moved — update the #485 tests");

    private sealed class CapturingLogger485<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public IReadOnlyCollection<(LogLevel Level, string Message, Exception? Exception)> Entries
            => _entries.ToArray();

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _entries.Enqueue((logLevel, formatter(state, exception), exception));

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }
}
