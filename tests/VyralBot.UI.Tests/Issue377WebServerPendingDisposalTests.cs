using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.EventBus;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #377: follow-ups from the PR #374 review of the #366 pending-disposal
/// tracking in <see cref="WebServerService"/>.
/// 1. Per-port pending tracking: the pending disposal is tracked in a single
///    global slot, so a second timed-out disposal (port B) overwrites the
///    first (port A) — A's listener may still be held yet a same-port restart
///    proceeds, while tracking must be keyed per port (concurrent pendings on
///    two ports must block independently and clear independently, and must
///    not block an unrelated port).
/// 2. Ephemeral bound-port keying: a disposal for a server that bound port 0
///    (ephemeral) is tracked under the REQUESTED port (0) instead of the
///    actual bound port, so a same-bound-port restart is not refused while
///    the abandoned disposal may still hold that listener. Tracking must key
///    on the bound address; the #366 coalesce semantics on a bound ephemeral
///    port (same-bound-port and port-0 coalesce true, a different explicit
///    port false) must hold against the bound port.
/// 3. Finally-clear around fault logging: the pending-disposal observation
///    continuation logs the abandoned task's fault BEFORE clearing the
///    tracked state, with no finally — a throwing logger strands the tracked
///    pending state forever. The clear must happen in a finally so a logging
///    fault cannot strand tracking, and the next lifecycle call proceeds.
/// Runs in <see cref="SoundServiceBroadcasterCollectionDefinition"/>
/// (DisableParallelization): starting the real server owns the process-wide
/// static broadcaster slot, exactly like the #366/#347 tests.
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue377WebServerPendingDisposalTests
{
    // ------------------------------------------------------------------
    // Defect 1: concurrent pending disposals on two ports are tracked
    // per-port, block independently, and clear independently.
    // ------------------------------------------------------------------

    [Fact]
    public async Task ConcurrentPendingDisposalsOnTwoPorts_TrackedPerPortAndClearedIndependently()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateCapturingHarness();
        var portA = GetFreePort();
        var portB = GetFreePort();
        while (portB == portA) portB = GetFreePort();
        var portC = GetFreePort();
        while (portC == portA || portC == portB) portC = GetFreePort();
        var faultA = new InvalidOperationException("staged disposal fault A (issue #377)");
        var faultB = new InvalidOperationException("staged disposal fault B (issue #377)");

        var builderA = WebApplication.CreateBuilder();
        builderA.Services.AddSingleton<ControllableHangingDisposableService377>();
        var stagedAppA = builderA.Build();
        var hangingA = stagedAppA.Services.GetRequiredService<ControllableHangingDisposableService377>();

        var builderB = WebApplication.CreateBuilder();
        builderB.Services.AddSingleton<ControllableHangingDisposableService377>();
        var stagedAppB = builderB.Build();
        var hangingB = stagedAppB.Services.GetRequiredService<ControllableHangingDisposableService377>();

        try
        {
            // Both disposals hang past the 5s bound concurrently.
            var disposalA = InvokeDisposeAppBoundedAsync(harness.Server, stagedAppA, portA, "stop");
            var disposalB = InvokeDisposeAppBoundedAsync(harness.Server, stagedAppB, portB, "stop");

            await WaitUntilAsync(
                () => hangingA.DisposeStarted.IsSet && hangingB.DisposeStarted.IsSet,
                "both staged disposals to suspend inside the hung service disposals");

            var settled = await Task.WhenAll(disposalA, disposalB).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(settled[0], "disposal on port A must report pending (not settled)");
            Assert.False(settled[1], "disposal on port B must report pending (not settled)");

            // Both ports are tracked: an overlapped pending on B must not
            // evict A's tracking (the single global slot does exactly that,
            // so StartAsync(portA) wrongly proceeds and binds the free port).
            Assert.Contains(portA, GetPendingPorts(harness.Server));
            Assert.Contains(portB, GetPendingPorts(harness.Server));
            Assert.False(
                await harness.Server.StartAsync(portA).WaitAsync(TimeSpan.FromSeconds(20)),
                $"StartAsync({portA}) reported success while port A's host disposal is still pending");
            Assert.False(
                await harness.Server.StartAsync(portB).WaitAsync(TimeSpan.FromSeconds(20)),
                $"StartAsync({portB}) reported success while port B's host disposal is still pending");

            // An unrelated port must NOT be blocked by either pending disposal.
            Assert.True(
                await harness.Server.StartAsync(portC).WaitAsync(TimeSpan.FromSeconds(30)),
                $"StartAsync({portC}) was blocked by a pending disposal on a different port");
            await harness.Server.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));

            // Settling A clears only A; B remains refused.
            hangingA.ReleaseWithFault(faultA);
            await WaitUntilAsync(
                () => harness.Logger!.Entries.Any(
                    e => (e.Exception?.Message.Contains("staged disposal fault A") == true)
                         || e.Message.Contains("staged disposal fault A")),
                "port A's abandoned disposal fault to be observed/logged");
            await WaitUntilAsync(
                () => IsPendingClearedForPort(harness.Server, portA),
                "port A's pending tracking to clear once its disposal settled");

            Assert.True(
                await harness.Server.StartAsync(portA).WaitAsync(TimeSpan.FromSeconds(30)),
                "StartAsync on port A must succeed once A's pending disposal settled");
            await harness.Server.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));

            Assert.False(
                await harness.Server.StartAsync(portB).WaitAsync(TimeSpan.FromSeconds(20)),
                $"StartAsync({portB}) reported success while port B's disposal is still pending "
                + "(settling port A must not clear port B's tracking)");

            // Settling B (with a fault) clears B and logs its fault.
            hangingB.ReleaseWithFault(faultB);
            await WaitUntilAsync(
                () => harness.Logger!.Entries.Any(
                    e => (e.Exception?.Message.Contains("staged disposal fault B") == true)
                         || e.Message.Contains("staged disposal fault B")),
                "port B's abandoned disposal fault to be observed/logged");
            await WaitUntilAsync(
                () => IsPendingClearedForPort(harness.Server, portB),
                "port B's pending tracking to clear once its disposal settled");

            Assert.True(
                await harness.Server.StartAsync(portB).WaitAsync(TimeSpan.FromSeconds(30)),
                "StartAsync on port B must succeed once B's pending disposal settled");
        }
        finally
        {
            hangingA.ReleaseWithFault(faultA);
            hangingB.ReleaseWithFault(faultB);
            try { await harness.Server.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            try { await Task.Run(() => harness.Server.Dispose()).WaitAsync(TimeSpan.FromSeconds(10)); }
            catch { }
            try { await stagedAppA.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            try { await stagedAppB.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // Defect 2: an ephemeral (port 0) disposal is tracked under the actual
    // bound port, not the requested 0 — and the #366 coalesce semantics key
    // on the bound address of a fresh ephemeral start.
    // ------------------------------------------------------------------

    [Fact]
    public async Task EphemeralDisposalPending_TrackedUnderBoundPort_AndCoalesceKeysOnBoundPort()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateCapturingHarness();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0, listenOptions =>
            {
                listenOptions.Protocols = HttpProtocols.Http1AndHttp2;
            });
        });
        builder.Services.AddSingleton<ControllableHangingDisposableService377>();
        var stagedApp = builder.Build();
        var hanging = stagedApp.Services.GetRequiredService<ControllableHangingDisposableService377>();

        var stagedCts = new CancellationTokenSource();
        var lifetime = stagedApp.Services.GetRequiredService<IHostApplicationLifetime>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var startedRegistration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        var stagedRun = Task.Run(() => stagedApp.RunAsync(stagedCts.Token));

        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var boundPort = ReadBoundPort(stagedApp);
            Assert.True(boundPort > 0, $"test setup: staged ephemeral app must report a bound port, got {boundPort}");

            // Time out the staged app's disposal, requested as port 0.
            var disposal = InvokeDisposeAppBoundedAsync(harness.Server, stagedApp, 0, "stop");
            await WaitUntilAsync(
                () => hanging.DisposeStarted.IsSet,
                "the staged ephemeral disposal to suspend inside the hung service disposal");
            var settled = await disposal.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(settled, "ephemeral disposal must report pending (not settled) while hung");

            // Tracking must be keyed by the BOUND port: keying on the
            // requested 0 leaves the bound listener's port unrefused.
            Assert.Contains(boundPort, GetPendingPorts(harness.Server));
            Assert.False(
                await harness.Server.StartAsync(boundPort).WaitAsync(TimeSpan.FromSeconds(20)),
                $"StartAsync({boundPort}) reported success while the ephemeral-bound host disposal "
                + "for that bound port is still pending (tracking keyed on requested port 0 misses it)");

            // Settle the abandoned disposal successfully; tracking clears.
            hanging.ReleaseSuccess();
            await WaitUntilAsync(
                () => IsPendingClearedForPort(harness.Server, boundPort),
                "the ephemeral pending tracking to clear once its disposal settled");
            try { await stagedRun.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }

            // Coalesce against the bound address of a fresh ephemeral start:
            // same bound port and port 0 coalesce true; a different explicit
            // port honestly false (the #366 contract, keyed on bound).
            Assert.True(await harness.Server.StartAsync(0).WaitAsync(TimeSpan.FromSeconds(30)),
                "test setup: ephemeral start must succeed");
            var ephemeralBound = harness.Server.Port;
            Assert.True(ephemeralBound > 0,
                $"test setup: ephemeral start must report the bound port, got {ephemeralBound}");
            Assert.True(await harness.Server.StartAsync(ephemeralBound).WaitAsync(TimeSpan.FromSeconds(20)),
                "same-bound-port coalesced start must return true");
            Assert.True(await harness.Server.StartAsync(0).WaitAsync(TimeSpan.FromSeconds(20)),
                "port-0 (any port) coalesced start must return true while running");
            var otherPort = GetFreePort();
            while (otherPort == ephemeralBound) otherPort = GetFreePort();
            Assert.False(await harness.Server.StartAsync(otherPort).WaitAsync(TimeSpan.FromSeconds(20)),
                $"StartAsync({otherPort}) must not return true over the ephemeral bound port {ephemeralBound}");
        }
        finally
        {
            hanging.ReleaseSuccess();
            try { await harness.Server.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            try { await Task.Run(() => harness.Server.Dispose()).WaitAsync(TimeSpan.FromSeconds(10)); }
            catch { }
            try { stagedCts.Cancel(); } catch { }
            try { await stagedRun.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            try { stagedCts.Dispose(); } catch { }
            try { await stagedApp.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // Defect 3: a throwing logger on the fault-logging path must not strand
    // pending-disposal tracking — the clear happens in a finally, and the
    // next lifecycle call proceeds.
    // ------------------------------------------------------------------

    [Fact]
    public async Task FaultLoggingThrows_PendingStateClearedInFinally_NextStartProceeds()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateThrowingFaultLoggerHarness();
        var freePort = GetFreePort();
        var fault = new InvalidOperationException("staged disposal fault (issue #377 throwing logger)");

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<ControllableHangingDisposableService377>();
        var stagedApp = builder.Build();
        var hanging = stagedApp.Services.GetRequiredService<ControllableHangingDisposableService377>();

        try
        {
            var disposal = InvokeDisposeAppBoundedAsync(harness.Server, stagedApp, freePort, "stop");
            await WaitUntilAsync(
                () => hanging.DisposeStarted.IsSet,
                "the staged disposal to suspend inside the hung service disposal");
            var settled = await disposal.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(settled, "disposal must report pending (not settled) while hung");
            Assert.Contains(freePort, GetPendingPorts(harness.Server));

            // The abandoned disposal faults; the observation continuation
            // tries to log the fault and the logger throws.
            hanging.ReleaseWithFault(fault);
            await WaitUntilAsync(
                () => harness.ThrowingLogger!.FaultLogAttempted.IsSet,
                "the fault-logging attempt (which throws) to happen");

            // The pending tracking must be cleared in a finally around that
            // fault logging: pre-fix the throw skips the clear and strands
            // the completed task in the tracked slot forever.
            await WaitUntilAsync(
                () => IsPendingClearedForPort(harness.Server, freePort),
                "pending tracking state to be cleared in a finally despite the throwing logger");
            Assert.DoesNotContain(freePort, GetPendingPorts(harness.Server));

            // And the next lifecycle call proceeds honestly on that port.
            Assert.True(
                await harness.Server.StartAsync(freePort).WaitAsync(TimeSpan.FromSeconds(30)),
                "StartAsync on the port must succeed after the throwing-logger fault path "
                + "cleared the pending tracking state");
        }
        finally
        {
            hanging.ReleaseWithFault(fault);
            harness.ThrowingLogger?.FaultLogAttempted.Set();
            try { await harness.Server.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            try { await Task.Run(() => harness.Server.Dispose()).WaitAsync(TimeSpan.FromSeconds(10)); }
            catch { }
            try { await stagedApp.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // Source pin (deterministic companion to defect 3's behavioural test):
    // the observation continuation clears the tracked pending state from a
    // finally that wraps the fault logging, so no logger fault can skip it.
    // ------------------------------------------------------------------

    [Fact]
    public void PendingDisposalContinuation_ClearsTrackingInFinally_SourcePin()
    {
        var source = ReadWebServerServiceSource();
        // #423 item 3: balanced-brace method extraction (Issue413
        // precedent) instead of a fixed 4000-char slice, which spilled
        // ~1600 chars past TrackPendingDisposal into
        // IsDisposalPendingForPort — whose Remove(port) satisfied the
        // old Contains checks even with the finally clear deleted.
        var body = ExtractMethodBody(source, "private void TrackPendingDisposal");
        Assert.DoesNotContain("IsDisposalPendingForPort", body);

        var continueWith = body.IndexOf("ContinueWith", StringComparison.Ordinal);
        Assert.True(continueWith >= 0, "pending-disposal observation continuation not found");
        var continuation = body.Substring(continueWith);
        var finallyAt = continuation.IndexOf("finally", StringComparison.Ordinal);
        Assert.True(finallyAt >= 0,
            "the pending-disposal continuation must clear tracking state in a finally "
            + "around the fault logging (issue #377 def 3)");
        var afterFinally = continuation.Substring(finallyAt);
        Assert.Contains("_pendingDisposals", afterFinally);

        // Mutation-sensitive identity guard (#423 item 3): inside the
        // finally, the clear must remove ONLY this disposal's own
        // entry — TryGetValue + ReferenceEquals(tracked, completed)
        // strictly before the Remove(port) it guards.
        var identityGuard = afterFinally.IndexOf(
            "ReferenceEquals(tracked, completed)", StringComparison.Ordinal);
        Assert.True(identityGuard >= 0,
            "the finally clear must identity-guard on ReferenceEquals(tracked, completed) "
            + "so a newer disposal for the same port keeps its entry");
        var removeAt = afterFinally.IndexOf("_pendingDisposals.Remove(port)", identityGuard, StringComparison.Ordinal);
        Assert.True(removeAt > identityGuard,
            "the identity-guarded _pendingDisposals.Remove(port) must follow the ReferenceEquals guard");
    }

    // ------------------------------------------------------------------
    // Harness / helpers
    // ------------------------------------------------------------------

    /// <summary>
    /// A disposable whose disposal blocks until the test releases it — with
    /// success or with a fault — so the bounded-disposal timeout path and
    /// the abandoned task's settlement can both be staged deterministically.
    /// </summary>
    private sealed class ControllableHangingDisposableService377 : IAsyncDisposable
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Signalled synchronously when disposal reaches this service.</summary>
        public ManualResetEventSlim DisposeStarted { get; } = new(false);

        public void ReleaseSuccess() => _release.TrySetResult();
        public void ReleaseWithFault(Exception fault) => _release.TrySetException(fault);

        public ValueTask DisposeAsync()
        {
            DisposeStarted.Set();
            return new ValueTask(_release.Task);
        }
    }

    private sealed class CapturingLogger377<T> : ILogger<T>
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

    /// <summary>
    /// Logger whose fault-path calls (those carrying an exception) signal
    /// <see cref="FaultLogAttempted"/> and then throw — the staged logging
    /// fault of defect 3. Exception-free calls are recorded normally.
    /// </summary>
    private sealed class ThrowingOnFaultLogger377 : ILogger<WebServerService>
    {
        public ManualResetEventSlim FaultLogAttempted { get; } = new(false);

        private readonly object _gate = new();
        private readonly List<string> _messages = new();

        public IReadOnlyList<string> Messages
        {
            get { lock (_gate) return _messages.ToList(); }
        }

        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            lock (_gate) _messages.Add(message);
            if (exception != null)
            {
                FaultLogAttempted.Set();
                throw new InvalidOperationException("throwing logger fault (test #377)");
            }
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }

    private sealed record Harness377(
        WebServerService Server, EventBus Bus, ServiceProvider Provider,
        CapturingLogger377<WebServerService>? Logger,
        ThrowingOnFaultLogger377? ThrowingLogger);

    private static Harness377 CreateCapturingHarness()
    {
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();
        var logger = new CapturingLogger377<WebServerService>();
        var server = new WebServerService(logger, provider);
        return new Harness377(server, eventBus, provider, logger, null);
    }

    private static Harness377 CreateThrowingFaultLoggerHarness()
    {
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();
        var logger = new ThrowingOnFaultLogger377();
        var server = new WebServerService(logger, provider);
        return new Harness377(server, eventBus, provider, null, logger);
    }

    private static Task<bool> InvokeDisposeAppBoundedAsync(
        WebServerService server, WebApplication app, int port, string context)
    {
        var method = typeof(WebServerService).GetMethod(
                "DisposeAppBoundedAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException(
                "DisposeAppBoundedAsync moved — update the #377 tests");
        return (Task<bool>)method.Invoke(server, new object[] { app, port, context })!;
    }

    private static IDictionary PendingDisposals(WebServerService server)
    {
        var field = typeof(WebServerService).GetField("_pendingDisposals",
                BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException(
                "_pendingDisposals moved — update the #377 tests");
        return (IDictionary)field.GetValue(server)!;
    }

    /// <summary>The ports with a still-pending (not completed) tracked disposal.</summary>
    private static IReadOnlyCollection<int> GetPendingPorts(WebServerService server)
    {
        var ports = new List<int>();
        foreach (DictionaryEntry entry in PendingDisposals(server))
        {
            if (entry.Value is Task task && !task.IsCompleted)
                ports.Add((int)entry.Key);
        }
        return ports;
    }

    /// <summary>
    /// True when no tracked pending state remains for <paramref name="port"/>:
    /// no entry at all — neither a pending one nor a stranded entry holding a
    /// completed task (the defect-3 shape: a faulted disposal whose tracking
    /// clear was skipped by a throwing logger).
    /// </summary>
    private static bool IsPendingClearedForPort(WebServerService server, int port)
        => !PendingDisposals(server).Contains(port);

    private static int ReadBoundPort(WebApplication app)
    {
        var server = app.Services.GetService<IServer>();
        var addresses = server?.Features.Get<IServerAddressesFeature>()?.Addresses;
        if (addresses != null)
        {
            foreach (var address in addresses)
            {
                if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Port > 0)
                    return uri.Port;
            }
        }
        throw new InvalidOperationException("staged app reported no bound address");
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

    /// <summary>
    /// Balanced-brace method-body extraction (Issue413 precedent): the
    /// substring from the method's opening brace to its matching close,
    /// so assertions cannot be satisfied by neighbouring methods.
    /// </summary>
    private static string ExtractMethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"method '{signature}' not found");
        var openBrace = source.IndexOf('{', start);
        Assert.True(openBrace >= 0, $"method '{signature}' has no body opening brace");

        var depth = 0;
        for (var i = openBrace; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return source.Substring(openBrace, i - openBrace + 1);
            }
        }
        Assert.Fail($"method '{signature}' body never closes");
        return string.Empty;
    }

    private static string ReadWebServerServiceSource()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        return File.ReadAllText(Path.Combine(
            root, "VyralBot/src/VyralBot.Api/Services/WebServerService.cs"));
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "VyralBot/src/VyralBot.Api/Services/WebServerService.cs")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return null;
    }
}
