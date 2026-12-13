using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.EventBus;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #366: three Start/Stop honesty defects in <see cref="WebServerService"/>
/// left by the #357 hardening (scout-verified at f2790ee).
/// 1. Port-blind coalesce: StartAsyncCore's already-running fast path returns
///    true regardless of the requested port, so StartAsync(0) on an ephemeral
///    port followed by StartAsync(fixedPort) reports success with nothing
///    listening on fixedPort (the Ngrok setup wizard tunnels the persisted
///    port). Same-port (and port-0/any-port) coalescing must stay true;
///    a different explicit port must honestly return false.
/// 2. Invalid port throws: IsPortAvailable builds an IPEndPoint, which throws
///    ArgumentOutOfRangeException for port &lt; 0 or &gt; 65535; only
///    SocketException is caught and the call sits before the try, so the
///    exception escapes StartAsync instead of the contracted false.
/// 3. False clean stop: both app.DisposeAsync() awaits are bounded (WaitAsync
///    5s, #347); on timeout the code logs a warning then falls through to an
///    unconditional 'Web server stopped' and clears the generation while the
///    abandoned disposal may still hold the Kestrel listener — and that
///    abandoned task's eventual fault is fully unobserved. A timed-out
///    disposal must be tracked as pending (distinct log/status, same-port
///    restart refused) and its eventual fault observed/logged.
/// Runs in <see cref="SoundServiceBroadcasterCollectionDefinition"/>
/// (DisableParallelization): starting the real server owns the process-wide
/// static broadcaster slot, exactly like the #257/#276/#289/#311/#333/#347
/// tests.
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue366WebServerStartHonestyTests
{
    // ------------------------------------------------------------------
    // Defect 1 (bugs-1): port-blind already-running coalesce.
    // ------------------------------------------------------------------

    [Fact]
    public async Task StartOnEphemeral_ThenDifferentExplicitPort_MustNotReturnTrueOverWrongPort()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness();
        try
        {
            Assert.True(await harness.Server.StartAsync(0).WaitAsync(TimeSpan.FromSeconds(30)),
                "test setup: ephemeral start must succeed");
            var boundPort = harness.Server.Port;
            Assert.True(boundPort > 0,
                $"test setup: ephemeral start must report the bound port, got {boundPort}");
            Assert.True(harness.Server.IsRunning);

            var freeFixedPort = GetFreePort();

            // The defect: this returns true today with nothing on freeFixedPort.
            var differentPortResult = await harness.Server.StartAsync(freeFixedPort)
                .WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(differentPortResult,
                $"StartAsync({freeFixedPort}) returned true while the server is listening on " +
                $"ephemeral port {boundPort}: the already-running coalesce is port-blind, so " +
                "callers (e.g. the Ngrok wizard tunnelling the configured port) are told a " +
                "wrong-port server is serving their port");
            Assert.Equal(boundPort, harness.Server.Port);
            Assert.True(harness.Server.IsRunning);

            // Existing coalesce behaviour must be preserved: same explicit
            // port, and port 0 ("any port"), still coalesce true.
            Assert.True(await harness.Server.StartAsync(boundPort).WaitAsync(TimeSpan.FromSeconds(30)),
                "same-port coalesced start must still return true without rebinding");
            Assert.True(await harness.Server.StartAsync(0).WaitAsync(TimeSpan.FromSeconds(30)),
                "port-0 (any port) coalesced start must still return true while running");
            Assert.Equal(boundPort, harness.Server.Port);
        }
        finally
        {
            try { await harness.Server.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            try { await Task.Run(() => harness.Server.Dispose()).WaitAsync(TimeSpan.FromSeconds(10)); }
            catch { }
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // Defect 2 (bugs-2): invalid port throws out of StartAsync.
    // ------------------------------------------------------------------

    [Fact]
    public async Task StartAsync_InvalidPort_ReturnsFalseInsteadOfThrowing()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateCapturingHarness();
        try
        {
            // Both throw ArgumentOutOfRangeException today (uncaught, from
            // IsPortAvailable's IPEndPoint construction, before the try).
            Assert.False(await harness.Server.StartAsync(70000).WaitAsync(TimeSpan.FromSeconds(10)),
                "StartAsync(70000) must return false like every other start failure, not throw");
            Assert.False(await harness.Server.StartAsync(-1).WaitAsync(TimeSpan.FromSeconds(10)),
                "StartAsync(-1) must return false like every other start failure, not throw");
            Assert.False(harness.Server.IsRunning);
        }
        finally
        {
            try { await Task.Run(() => harness.Server.Dispose()).WaitAsync(TimeSpan.FromSeconds(10)); }
            catch { }
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // Defect 3 (bugs-3 + fu-71304bd6-1/-2), stop site: a host disposal that
    // hangs past the 5s bound and then faults. Post-fix the stop must (a)
    // log the disposal as still pending instead of the unconditional clean
    // 'Web server stopped', (b) refuse a same-port restart while the
    // disposal is pending, and (c) observe/log the abandoned task's fault.
    // Pre-fix the stop logs 'Web server stopped', a same-port restart
    // succeeds (or rebinds) while the old listener may still be held, and
    // the fault is swallowed unobserved.
    // ------------------------------------------------------------------

    [Fact]
    public async Task StopWithHungFaultingDisposal_NoCleanStoppedClaim_SamePortRestartRefused_FaultObserved()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateCapturingHarness();
        var freePort = GetFreePort();
        var fault = new InvalidOperationException("staged host disposal fault (issue #366)");

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<ControllableHangingDisposableService>();
        var stagedApp = builder.Build();
        var hanging = stagedApp.Services.GetRequiredService<ControllableHangingDisposableService>();

        var stagedCts = new CancellationTokenSource();
        RequiredField(typeof(WebServerService), "_generation").SetValue(harness.Server, 1);
        RequiredField(typeof(WebServerService), "_cts").SetValue(harness.Server, stagedCts);
        RequiredField(typeof(WebServerService), "_runTask").SetValue(harness.Server, Task.CompletedTask);
        RequiredField(typeof(WebServerService), "_app").SetValue(harness.Server, stagedApp);
        RequiredField(typeof(WebServerService), "_currentPort").SetValue(harness.Server, freePort);
        RequiredField(typeof(WebServerService), "_isRunning").SetValue(harness.Server, true);

        try
        {
            var stopTask = Task.Run(() => harness.Server.StopAsync());
            await WaitUntilAsync(
                () => hanging.DisposeStarted.IsSet,
                "the staged stop to suspend inside the hung host disposal");

            // The #347 bound: the stop completes (~5s) instead of hanging.
            await stopTask.WaitAsync(TimeSpan.FromSeconds(20));

            // (a) No unconditional clean 'stopped' claim for a port whose
            // disposal may still hold the listener; the timeout must be
            // logged as pending, distinctly.
            Assert.DoesNotContain(harness.Logger!.Entries,
                e => e.Message == "Web server stopped");
            Assert.Contains(harness.Logger.Entries,
                e => e.Level == LogLevel.Warning
                     && e.Message.Contains("disposal", StringComparison.OrdinalIgnoreCase)
                     && e.Message.Contains("pending", StringComparison.OrdinalIgnoreCase));

            // (b) While the abandoned disposal is still pending, a same-port
            // restart must not report (misleading) success over the port the
            // old listener may still hold.
            Assert.False(
                await harness.Server.StartAsync(freePort).WaitAsync(TimeSpan.FromSeconds(20)),
                $"StartAsync({freePort}) reported success while the previous generation's " +
                "host disposal for that port is still pending (the old Kestrel listener " +
                "may still hold it, so this start cannot honestly claim the port)");

            // (c) The abandoned disposal now faults; the fault must be
            // observed and logged, not left unobserved (fu-71304bd6-2).
            hanging.ReleaseWithFault(fault);
            await WaitUntilAsync(
                () => harness.Logger.Entries.Any(
                    e => (e.Exception?.Message.Contains("staged host disposal fault") == true)
                         || e.Message.Contains("staged host disposal fault")),
                "the abandoned disposal's fault to be observed/logged");

            // Once the pending disposal has settled (faulted), the port is
            // honestly startable again: the staged app never bound it, so a
            // real start on the free port succeeds.
            Assert.True(
                await harness.Server.StartAsync(freePort).WaitAsync(TimeSpan.FromSeconds(30)),
                "StartAsync on the port must succeed again once the pending disposal settled");
        }
        finally
        {
            // Release first so no staged disposal can outlive the test.
            hanging.ReleaseWithFault(fault);
            try { await harness.Server.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            try { await Task.Run(() => harness.Server.Dispose()).WaitAsync(TimeSpan.FromSeconds(10)); }
            catch { }
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // Defect 3, failed-start site (fu-71304bd6-1): the failed-start
    // teardown disposal bound was previously only source-pinned. The
    // teardown (StartAsyncCore catch) disposes its own locally-built app
    // through the shared DisposeAppBoundedAsync routine — staging a hung
    // disposal inside the real start pipeline is not deterministic (the
    // catch operates on locals and the pipeline is fixed), so this test
    // exercises that routine directly: hung-then-faulting disposal must
    // time out bounded with a pending warning, refuse a same-port
    // restart while pending, and have its fault observed/logged. The
    // routing of both sites through the routine is source-pinned in
    // Issue347WebServerTerminationTests.
    // ------------------------------------------------------------------

    [Fact]
    public async Task FailedStartTeardownDisposal_HungThenFaulting_BoundedPendingAndFaultObserved()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateCapturingHarness();
        var freePort = GetFreePort();
        var fault = new InvalidOperationException("staged failed-start disposal fault (issue #366)");

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<ControllableHangingDisposableService>();
        var stagedApp = builder.Build();
        var hanging = stagedApp.Services.GetRequiredService<ControllableHangingDisposableService>();

        try
        {
            var method = typeof(WebServerService).GetMethod(
                    "DisposeAppBoundedAsync", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException(
                    "DisposeAppBoundedAsync moved — update the #366 tests");
            var disposal = (Task<bool>)method.Invoke(
                harness.Server, new object[] { stagedApp, freePort, "failed-start teardown" })!;

            await WaitUntilAsync(
                () => hanging.DisposeStarted.IsSet,
                "the staged failed-start disposal to suspend inside the hung service disposal");

            // Bounded: settles (as pending) near the 5s bound, not a hang.
            var settled = await disposal.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(settled,
                "failed-start teardown disposal must report pending (not settled) when the " +
                "host disposal hangs past the bound");

            Assert.Contains(harness.Logger!.Entries,
                e => e.Level == LogLevel.Warning
                     && e.Message.Contains("disposal", StringComparison.OrdinalIgnoreCase)
                     && e.Message.Contains("pending", StringComparison.OrdinalIgnoreCase)
                     && e.Message.Contains("failed-start teardown"));

            // Same-port restart refused while that disposal is pending.
            Assert.False(
                await harness.Server.StartAsync(freePort).WaitAsync(TimeSpan.FromSeconds(20)),
                $"StartAsync({freePort}) reported success while a failed-start host disposal " +
                "for that port is still pending");

            // The abandoned disposal faults; the fault must be observed/logged.
            hanging.ReleaseWithFault(fault);
            await WaitUntilAsync(
                () => harness.Logger.Entries.Any(
                    e => (e.Exception?.Message.Contains("staged failed-start disposal fault") == true)
                         || e.Message.Contains("staged failed-start disposal fault")),
                "the abandoned failed-start disposal's fault to be observed/logged");

            // Pending settled: the port is honestly startable again.
            Assert.True(
                await harness.Server.StartAsync(freePort).WaitAsync(TimeSpan.FromSeconds(30)),
                "StartAsync on the port must succeed again once the pending disposal settled");
        }
        finally
        {
            hanging.ReleaseWithFault(fault);
            try { await harness.Server.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            try { await Task.Run(() => harness.Server.Dispose()).WaitAsync(TimeSpan.FromSeconds(10)); }
            catch { }
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // Harness / helpers
    // ------------------------------------------------------------------

    /// <summary>
    /// A disposable whose disposal blocks until the test releases it —
    /// with success or with a fault — so the #347-bound timeout path and
    /// the abandoned task's eventual fault can both be staged
    /// deterministically.
    /// </summary>
    private sealed class ControllableHangingDisposableService : IAsyncDisposable
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Signalled synchronously when disposal reaches this service.</summary>
        public ManualResetEventSlim DisposeStarted { get; } = new(false);

        public void ReleaseWithFault(Exception fault) => _release.TrySetException(fault);

        public ValueTask DisposeAsync()
        {
            DisposeStarted.Set();
            return new ValueTask(_release.Task);
        }
    }

    private sealed class CapturingLogger366<T> : ILogger<T>
    {
        public sealed record Entry(LogLevel Level, string Message, Exception? Exception);

        private readonly object _gate = new();
        private readonly List<Entry> _entries = new();

        public IReadOnlyList<Entry> Entries
        {
            get { lock (_gate) return _entries.ToList(); }
        }

        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            lock (_gate) _entries.Add(new Entry(logLevel, message, exception));
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }

    private sealed record Harness366(
        WebServerService Server, EventBus Bus, ServiceProvider Provider,
        CapturingLogger366<WebServerService>? Logger);

    private static Harness366 CreateHarness()
    {
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();
        var server = new WebServerService(NullLogger<WebServerService>.Instance, provider);
        return new Harness366(server, eventBus, provider, null);
    }

    private static Harness366 CreateCapturingHarness()
    {
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();
        var logger = new CapturingLogger366<WebServerService>();
        var server = new WebServerService(logger, provider);
        return new Harness366(server, eventBus, provider, logger);
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out waiting for {what}.");
            await Task.Delay(25);
        }
    }

    private static FieldInfo RequiredField(Type type, string name)
        => type.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
           ?? throw new InvalidOperationException($"{type.Name}.{name} moved — update the #366 tests");
}
