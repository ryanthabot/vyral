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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.EventBus;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #433 (bugs-reviewer finding, bugs-4): in
/// <see cref="WebServerService"/>'s DisposeAppBoundedUntilAsync the timeout
/// warning is logged BEFORE TrackPendingDisposal, the fault warning is
/// unguarded, and <c>app.DisposeAsync().AsTask()</c> sits outside the try.
/// A throwing logger on either warning (exceptions inside a catch are not
/// re-caught by the sibling catch) skips tracking entirely — the exact
/// failed-start path this method exists to make honest: StartAsync can
/// fault instead of returning false, and the port is never tracked as
/// pending so a later start can bind over a still-held listener. Same
/// defect class already fixed for DeckServer disposal (#411/#414/#419)
/// and the reap logs (#398/#415/#418): track/state first, log second,
/// guard the logs, and keep DisposeAsync creation inside the guarded
/// region so a synchronous throw is treated as a settled faulted
/// disposal (logged, returns true) instead of escaping the method.
/// Companion finding on this base: the reap logs cited as already fixed
/// (#398/#415/#418) sit on an unmerged stacked branch, so on main the
/// reap timeout warning and clean-reaped line were still unguarded —
/// and the reap timeout log sits on StartAsync's refusal path
/// (StartAsyncCore calls the reap before its try), so a throwing logger
/// there faults StartAsync instead of returning honest false. Those two
/// reap logs (and, on the same refusal path, the pending-disposal
/// refusal warning) are guarded here with the same pattern (test 1's
/// restart-refusal leg and test 4).
///
/// Runs in <see cref="SoundServiceBroadcasterCollectionDefinition"/>
/// (DisableParallelization): these tests exercise the WebServerService
/// lifecycle, which owns the process-wide static broadcaster slot when a
/// real server starts (the restart-refusal assertion below starts one),
/// exactly like the #377/#347 tests.
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue433WebServerDisposeAppBoundedThrowingLoggerTests
{
    // ------------------------------------------------------------------
    // 1. Timeout path: hung host disposal + logger throwing on Warning.
    //    DisposeAppBoundedAsync must return false (still pending) WITHOUT
    //    faulting, and the abandoned disposal must still be tracked for
    //    the port. Pre-fix the warning throws inside catch(TimeoutException)
    //    before TrackPendingDisposal, so the task faults with the logger
    //    exception and nothing is tracked.
    // ------------------------------------------------------------------

    [Fact]
    public async Task TimeoutPath_ThrowingLoggerOnWarning_ReturnsFalseAndStillTracksPending()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var logger = new ThrowingOnWarningLogger433();
        var harness = CreateHarness(logger);
        var port = GetFreePort();

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<ControllableHangingDisposableService433>();
        var stagedApp = builder.Build();
        var hanging = stagedApp.Services.GetRequiredService<ControllableHangingDisposableService433>();

        try
        {
            var disposal = InvokeDisposeAppBoundedAsync(harness.Server, stagedApp, port, "failed-start teardown");
            await WaitUntilAsync(
                () => hanging.DisposeStarted.IsSet,
                "the staged disposal to suspend inside the hung service disposal");

            // Must complete (not fault) with false even though the timeout
            // warning's logger throws.
            var settled = await disposal.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(settled, "a timed-out disposal must report pending (not settled)");

            Assert.Contains(logger.Entries,
                e => e.Level == LogLevel.Warning
                     && e.Message.Contains("did not complete within timeout", StringComparison.OrdinalIgnoreCase));

            Assert.Contains(port, GetPendingPorts(harness.Server));

            // The tracked pending disposal must still refuse a same-port
            // restart honestly (StartAsync returns false, never binds over
            // the still-held listener).
            Assert.False(
                await harness.Server.StartAsync(port).WaitAsync(TimeSpan.FromSeconds(20)),
                $"StartAsync({port}) was not refused while its abandoned host disposal is " +
                "still pending — the throwing timeout warning skipped TrackPendingDisposal");
        }
        finally
        {
            hanging.ReleaseSuccess();
            try { await harness.Server.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            try { await Task.Run(() => harness.Server.Dispose()).WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            try { await stagedApp.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // 2. Fault path: host disposal faults quickly + logger throwing on
    //    Warning. DisposeAppBoundedAsync must return true (settled)
    //    WITHOUT faulting, and no pending entry may be retained.
    //    Pre-fix the fault warning throws inside catch(Exception), so
    //    the task faults with the logger exception instead of returning.
    // ------------------------------------------------------------------

    [Fact]
    public async Task FaultPath_ThrowingLoggerOnWarning_ReturnsTrueAndDoesNotFault()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var logger = new ThrowingOnWarningLogger433();
        var harness = CreateHarness(logger);
        var port = GetFreePort();

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<FaultingDisposableService433>();
        var stagedApp = builder.Build();
        _ = stagedApp.Services.GetRequiredService<FaultingDisposableService433>();

        try
        {
            var disposal = InvokeDisposeAppBoundedAsync(harness.Server, stagedApp, port, "failed-start teardown");

            // Must complete (not fault) with true even though the fault
            // warning's logger throws.
            var settled = await disposal.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(settled, "a faulted disposal is settled and must report true");

            Assert.Contains(logger.Entries,
                e => e.Level == LogLevel.Warning
                     && e.Message.Contains("disposal failed", StringComparison.OrdinalIgnoreCase));

            Assert.DoesNotContain(port, GetPendingPorts(harness.Server));
            Assert.False(PendingDisposals(harness.Server).Contains(port),
                "a settled (faulted) disposal must not be retained as pending");
        }
        finally
        {
            try { await harness.Server.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            try { await Task.Run(() => harness.Server.Dispose()).WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            try { await stagedApp.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // 3. Source pin (deterministic companion): in
    //    DisposeAppBoundedUntilAsync, (a) app.DisposeAsync() task
    //    creation sits INSIDE the try, (b) TrackPendingDisposal runs
    //    BEFORE the timeout warning log. Behavioural outcomes for a
    //    synchronous DisposeAsync throw are host-implementation
    //    dependent, hence the structural pin for (a); (b) is the
    //    track-first/log-second ordering the #414 fix established.
    // ------------------------------------------------------------------

    [Fact]
    public void DisposeAppBoundedUntil_TracksBeforeLoggingAndCreatesDisposalInsideTry_SourcePin()
    {
        var source = ReadWebServerServiceSource();
        var methodStart = source.IndexOf(
            "private async Task<bool> DisposeAppBoundedUntilAsync", StringComparison.Ordinal);
        Assert.True(methodStart >= 0, "DisposeAppBoundedUntilAsync not found — update the #433 tests");
        var methodEnd = source.IndexOf(
            "private void TrackPendingDisposal", methodStart, StringComparison.Ordinal);
        Assert.True(methodEnd > methodStart, "TrackPendingDisposal not found after DisposeAppBoundedUntilAsync");
        var body = source.Substring(methodStart, methodEnd - methodStart);

        var tryAt = body.IndexOf("try", StringComparison.Ordinal);
        var createAt = body.IndexOf("app.DisposeAsync().AsTask()", StringComparison.Ordinal);
        Assert.True(createAt >= 0, "app.DisposeAsync().AsTask() creation not found in DisposeAppBoundedUntilAsync");
        Assert.True(tryAt >= 0 && createAt > tryAt,
            "app.DisposeAsync() task creation must sit INSIDE the try in DisposeAppBoundedUntilAsync " +
            "(issue #433): a synchronous throw from DisposeAsync must be caught as a settled " +
            "faulted disposal, not escape the method (failed-start teardown then faults StartAsync " +
            "instead of returning honest false)");

        var trackAt = body.IndexOf("TrackPendingDisposal(disposalTask, port)", StringComparison.Ordinal);
        var timeoutLogAt = body.IndexOf("LogWarning", StringComparison.Ordinal);
        Assert.True(trackAt >= 0, "TrackPendingDisposal(disposalTask, port) not found in DisposeAppBoundedUntilAsync");
        Assert.True(timeoutLogAt >= 0, "timeout LogWarning not found in DisposeAppBoundedUntilAsync");
        Assert.True(trackAt < timeoutLogAt,
            "TrackPendingDisposal must run BEFORE the timeout warning log in DisposeAppBoundedUntilAsync " +
            "(issue #433): a throwing logger must never skip pending tracking");
    }

    // ------------------------------------------------------------------
    // 4. Companion (same class, found while verifying test 1's
    //    restart-refusal leg): the clean-reap LogInformation in
    //    ReapPendingHostDisposalAsync is unguarded on this base, so a
    //    logger throwing on Information faults the reap/lifecycle call
    //    after the settled entries were pruned. The reap must return
    //    true (cleared) without faulting and keep the pruning.
    //    (The reap TIMEOUT warning guard is exercised behaviourally by
    //    test 1's StartAsync refusal leg, which routes through the
    //    reap on the throwing-Warning logger.)
    // ------------------------------------------------------------------

    [Fact]
    public async Task CleanReap_ThrowingLoggerOnInformation_ReturnsTrueAndClearsEntries()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var logger = new ThrowingOnInformationLogger433();
        var harness = CreateHarness(logger);
        var port = GetFreePort();

        try
        {
            // Stage an already-settled pending disposal for the reap.
            PendingDisposals(harness.Server)[port] = Task.CompletedTask;

            var reap = InvokeReapPendingHostDisposalAsync(harness.Server);
            var cleared = await reap.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(cleared, "a settled reap must report cleared (true) even when its log throws");

            Assert.Contains(logger.Entries,
                e => e.Level == LogLevel.Information
                     && e.Message.Contains("Reaped pending", StringComparison.OrdinalIgnoreCase));
            Assert.False(PendingDisposals(harness.Server).Contains(port),
                "settled entries must stay pruned despite the throwing clean-reap log");
        }
        finally
        {
            try { await harness.Server.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            try { await Task.Run(() => harness.Server.Dispose()).WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // Harness / helpers (mirroring the #377 harness shape).
    // ------------------------------------------------------------------

    private sealed class ControllableHangingDisposableService433 : IAsyncDisposable
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Signalled synchronously when disposal reaches this service.</summary>
        public ManualResetEventSlim DisposeStarted { get; } = new(false);

        public void ReleaseSuccess() => _release.TrySetResult();

        public ValueTask DisposeAsync()
        {
            DisposeStarted.Set();
            return new ValueTask(_release.Task);
        }
    }

    private sealed class FaultingDisposableService433 : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
            => new(Task.FromException(new InvalidOperationException(
                "staged host disposal fault (test #433)")));
    }

    /// <summary>
    /// Records every entry, then throws on Warning — the staged logging
    /// fault for the timeout/fault warnings under test. Non-warning calls
    /// succeed normally, isolating the defect to those warning sites.
    /// </summary>
    private sealed class ThrowingOnWarningLogger433 : ILogger<WebServerService>
    {
        private readonly object _gate = new();
        private readonly List<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public IReadOnlyList<(LogLevel Level, string Message, Exception? Exception)> Entries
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
            lock (_gate) _entries.Add((logLevel, message, exception));
            if (logLevel == LogLevel.Warning)
            {
                throw new InvalidOperationException("throwing logger fault (test #433)");
            }
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }

    /// <summary>Records every entry, then throws on Information — the staged fault for the clean-reap line (test 4).</summary>
    private sealed class ThrowingOnInformationLogger433 : ILogger<WebServerService>
    {
        private readonly object _gate = new();
        private readonly List<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public IReadOnlyList<(LogLevel Level, string Message, Exception? Exception)> Entries
        {
            get { lock (_gate) return _entries.ToList(); }
        }

        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => NullScope433.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            lock (_gate) _entries.Add((logLevel, message, exception));
            if (logLevel == LogLevel.Information)
            {
                throw new InvalidOperationException("throwing logger fault (test #433)");
            }
        }

        private sealed class NullScope433 : IDisposable
        {
            public static readonly NullScope433 Instance = new();
            public void Dispose() { }
        }
    }

    private sealed record Harness433(
        WebServerService Server, EventBus Bus, ServiceProvider Provider);

    private static Harness433 CreateHarness(ILogger<WebServerService> logger)
    {
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();
        var server = new WebServerService(logger, provider);
        return new Harness433(server, eventBus, provider);
    }

    private static Task<bool> InvokeDisposeAppBoundedAsync(
        WebServerService server, WebApplication app, int port, string context)
    {
        var method = typeof(WebServerService).GetMethod(
                "DisposeAppBoundedAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException(
                "DisposeAppBoundedAsync moved — update the #433 tests");
        return (Task<bool>)method.Invoke(server, new object[] { app, port, context })!;
    }

    private static Task<bool> InvokeReapPendingHostDisposalAsync(WebServerService server)
    {
        var method = typeof(WebServerService).GetMethod(
                "ReapPendingHostDisposalAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException(
                "ReapPendingHostDisposalAsync moved — update the #433 tests");
        // Post-#424 signature: ReapPendingHostDisposalAsync(int? onlyPort = null, long? teardownDeadline = null) — reap-all, fresh bound.
        // Issue #440 appended completedOnly (port-0 sweep) as a third
        // parameter; reflection does not supply defaults, so pass it
        // explicitly (false = the waiting reap-all this helper exercises).
        return (Task<bool>)method.Invoke(server, new object?[] { null, null, false })!;
    }

    private static IDictionary PendingDisposals(WebServerService server)
    {
        var field = typeof(WebServerService).GetField("_pendingDisposals",
                BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException(
                "_pendingDisposals moved — update the #433 tests");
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
            await Task.Delay(20);
        }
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
            for (var i = 0; i < 10 && dir != null; i++)
            {
                if (File.Exists(Path.Combine(dir.FullName, "VyralBot/src/VyralBot.Api/Services/WebServerService.cs")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return null;
    }
}
