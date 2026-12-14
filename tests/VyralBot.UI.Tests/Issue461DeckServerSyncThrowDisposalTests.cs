using System.Collections;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Integrations.StreamStatus;
using VyralBot.UI.Services.VyralDeck;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #461 (held follow-up from the PR #453 review, same class as #433):
/// <see cref="DeckServer"/>'s deadline disposal helper creates its disposal
/// task OUTSIDE the try (<c>app.DisposeAsync().AsTask()</c> at DeckServer.cs:407
/// pre-fix), so a synchronous throw from <c>DisposeAsync()</c> creation escapes
/// the bounded-disposal handling entirely — pending not tracked, fault not
/// observed/logged as a settled disposal, and <c>StopAsync</c> cleanup after
/// the disposal call (CTS/app/run-task clearing, the honest stopped/pending
/// line) skipped, exactly like pre-#433 WebServerService.
///
/// Acceptance: creation inside the try (a synchronous throw is then a settled
/// faulted disposal, mirroring WebServerService #453); pending tracked BEFORE
/// any logging on the timeout path (already the #414 shape — pinned here so
/// the nullable-task refactor cannot regress it); timeout/fault warnings
/// guarded against a throwing logger; StopAsync still completes honestly.
/// The shared monotonic stop budget (#402/#411/#437) is unchanged.
///
/// Behavioural outcomes for a synchronous throw through a real
/// <see cref="WebApplication"/> are host-implementation dependent (the host
/// may surface it as a faulted task rather than a call-site throw), hence the
/// deterministic source-order pin for creation-inside-try, paired with the
/// behavioural invariants (bounded, non-faulting, settled, cleanup ran) —
/// the same pairing as #433.
/// </summary>
public class Issue461DeckServerSyncThrowDisposalTests
{
    private static readonly TimeSpan CompletionBound = TimeSpan.FromSeconds(12);

    // ------------------------------------------------------------------
    // 1. StopAsync with a synchronously-throwing host disposal: must
    //    complete bounded WITHOUT faulting, run its cleanup (fields
    //    cleared, not running), log the disposal failure as a settled
    //    fault warning, and retain no pending entry for the port
    //    (a faulted/settled disposal is not pending). Pre-fix a call-site
    //    synchronous throw escapes DisposeAppBoundedAsync and faults
    //    StopAsync before the cleanup lines below it.
    // ------------------------------------------------------------------

    [Fact]
    public async Task StopAsync_SyncThrowingDisposal_CompletesBoundedCleansUpAndLogsSettledFault()
    {
        var logger = new CapturingLogger461<DeckServer>();
        var harness = CreateServer(logger);
        WebApplication? stagedApp = null;
        SyncThrowingDisposableService461? syncThrowing = null;
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddSingleton<SyncThrowingDisposableService461>();
            stagedApp = builder.Build();
            // Force creation so host disposal actually reaches the fake
            // (same staging shape as the #402/#414 tests).
            syncThrowing = stagedApp.Services.GetRequiredService<SyncThrowingDisposableService461>();

            SetPrivateField(harness, "_isRunning", true);
            SetPrivateField(harness, "_cts", new CancellationTokenSource());
            SetPrivateField(harness, "_runTask", Task.CompletedTask);
            SetPrivateField(harness, "_app", stagedApp);
            SetPrivateField(harness, "_port", DeckServer.DefaultPort);

            var stopTask = harness.StopAsync();
            var winner = await Task.WhenAny(stopTask, Task.Delay(CompletionBound));
            Assert.True(winner == stopTask,
                $"StopAsync did not complete within {CompletionBound.TotalSeconds}s (status={stopTask.Status})");
            await stopTask; // must not fault: a synchronous disposal throw is a settled fault

            Assert.True(syncThrowing.DisposeStarted.IsSet,
                "the staged synchronous-throwing disposal was never invoked — the test would pass vacuously");
            Assert.False(harness.IsRunning);
            Assert.Null(GetPrivateField(harness, "_app"));
            Assert.Null(GetPrivateField(harness, "_cts"));
            Assert.Null(GetPrivateField(harness, "_runTask"));
            Assert.Contains(logger.Entries,
                e => e.Level == LogLevel.Warning
                     && e.Message.Contains("disposal failed", StringComparison.OrdinalIgnoreCase));
            Assert.False(IsDisposalPendingForPort(harness, DeckServer.DefaultPort),
                "a synchronously-throwing (settled faulted) disposal must not be retained as pending");
        }
        finally
        {
            try { await harness.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            try { harness.Dispose(); } catch { }
            try { await stagedApp!.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            _ = syncThrowing;
        }
    }

    // ------------------------------------------------------------------
    // 2. Direct bounded disposal with a synchronously-throwing fake AND
    //    a logger throwing on Warning: DisposeAppBoundedAsync(deadline)
    //    must return true (settled) bounded, without faulting — the
    //    fault warning at this site is guarded, so the logging fault
    //    cannot fault shutdown, and nothing is tracked as pending.
    // ------------------------------------------------------------------

    [Fact]
    public async Task DisposeAppBounded_SyncThrowingDisposalThrowingLogger_ReturnsTrueBoundedWithoutFaulting()
    {
        var logger = new ThrowingOnWarningLogger461();
        var harness = CreateServer(logger);
        WebApplication? stagedApp = null;
        SyncThrowingDisposableService461? syncThrowing = null;
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddSingleton<SyncThrowingDisposableService461>();
            stagedApp = builder.Build();
            syncThrowing = stagedApp.Services.GetRequiredService<SyncThrowingDisposableService461>();

            var disposal = InvokeDisposeAppBoundedAsync(harness, stagedApp, DeckServer.DefaultPort);
            var settled = await disposal.WaitAsync(CompletionBound); // must not fault

            Assert.True(settled, "a synchronously-throwing disposal is settled and must report true");
            Assert.True(syncThrowing.DisposeStarted.IsSet,
                "the staged synchronous-throwing disposal was never invoked — the test would pass vacuously");
            Assert.Contains(logger.Entries,
                e => e.Level == LogLevel.Warning
                     && e.Message.Contains("disposal failed", StringComparison.OrdinalIgnoreCase));
            Assert.False(IsDisposalPendingForPort(harness, DeckServer.DefaultPort),
                "a settled (faulted) disposal must not be retained as pending");
        }
        finally
        {
            try { await harness.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            try { harness.Dispose(); } catch { }
            try { await stagedApp!.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            _ = syncThrowing;
        }
    }

    // ------------------------------------------------------------------
    // 3. Timeout leg (acceptance: pending tracked): a hung disposal
    //    under the shared stop budget must still be tracked as pending
    //    BEFORE the timeout warning is logged — even when that warning's
    //    logger throws — so StopAsync completes honestly (pending line,
    //    not "Server stopped") and a same-port restart is refused.
    //    Guards the nullable-task refactor of the timeout catch.
    // ------------------------------------------------------------------

    [Fact]
    public async Task StopAsync_HungDisposal_ThrowingLoggerOnWarning_StillTracksPendingBeforeLogging()
    {
        var logger = new ThrowingOnWarningLogger461();
        var harness = CreateServer(logger);
        WebApplication? stagedApp = null;
        HangingDisposableService461? hanging = null;
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddSingleton<HangingDisposableService461>();
            stagedApp = builder.Build();
            hanging = stagedApp.Services.GetRequiredService<HangingDisposableService461>();

            SetPrivateField(harness, "_isRunning", true);
            SetPrivateField(harness, "_cts", new CancellationTokenSource());
            SetPrivateField(harness, "_runTask", Task.CompletedTask);
            SetPrivateField(harness, "_app", stagedApp);
            SetPrivateField(harness, "_port", DeckServer.DefaultPort);

            var stopTask = harness.StopAsync();
            await WaitUntilAsync(() => hanging.DisposeStarted.IsSet,
                "the staged stop to suspend inside the hung host disposal");

            var winner = await Task.WhenAny(stopTask, Task.Delay(CompletionBound));
            Assert.True(winner == stopTask,
                $"StopAsync did not complete within {CompletionBound.TotalSeconds}s (status={stopTask.Status})");
            await stopTask; // must not fault even though the timeout warning threw

            Assert.False(harness.IsRunning);
            Assert.True(IsDisposalPendingForPort(harness, DeckServer.DefaultPort),
                "pending disposal was not tracked for the port — the timeout catch must track " +
                "the (non-null) disposal task before logging (issues #414/#461)");

            var restarted = await harness.StartAsync(DeckServer.DefaultPort)
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(restarted,
                "restart on the same port was attempted while the previous host disposal is " +
                "still pending — the abandoned disposal is not tracked");
        }
        finally
        {
            // Never await the staged app here: its disposal is hung by design.
            try { harness.Dispose(); } catch { }
            _ = hanging;
            _ = stagedApp;
        }
    }

    // ------------------------------------------------------------------
    // 4. Deterministic source pin (companion to the behavioural tests):
    //    in the deadline DisposeAppBoundedAsync, (a) app.DisposeAsync()
    //    task creation sits INSIDE the try, (b) the timeout catch tracks
    //    pending (null-guarded, since a creation throw may leave no task
    //    to track) BEFORE the first timeout LogWarning. Pre-fix (a) fails:
    //    creation precedes the try (DeckServer.cs:407).
    // ------------------------------------------------------------------

    [Fact]
    public void DisposeAppBounded_CreatesDisposalInsideTryAndTracksBeforeLogging_SourcePin()
    {
        var source = ReadDeckServerSource();
        var methodStart = source.IndexOf(
            "private async Task<bool> DisposeAppBoundedAsync(WebApplication app, int port, long stopDeadline)",
            StringComparison.Ordinal);
        Assert.True(methodStart >= 0, "deadline DisposeAppBoundedAsync not found — update the #461 tests");
        var methodEnd = source.IndexOf(
            "private void TrackPendingDisposal", methodStart, StringComparison.Ordinal);
        Assert.True(methodEnd > methodStart, "TrackPendingDisposal not found after DisposeAppBoundedAsync");
        var body = source.Substring(methodStart, methodEnd - methodStart);

        var tryAt = body.IndexOf("try", StringComparison.Ordinal);
        var createAt = body.IndexOf("app.DisposeAsync().AsTask()", StringComparison.Ordinal);
        Assert.True(createAt >= 0, "app.DisposeAsync().AsTask() creation not found in DisposeAppBoundedAsync");
        Assert.True(tryAt >= 0 && createAt > tryAt,
            "app.DisposeAsync() task creation must sit INSIDE the try in DisposeAppBoundedAsync " +
            "(issue #461): a synchronous throw from DisposeAsync must be caught as a settled " +
            "faulted disposal, not escape the method and fault StopAsync cleanup");

        var trackAt = body.IndexOf("TrackPendingDisposal(disposalTask, port)", StringComparison.Ordinal);
        var timeoutLogAt = body.IndexOf("LogWarning", StringComparison.Ordinal);
        Assert.True(trackAt >= 0, "TrackPendingDisposal(disposalTask, port) not found in DisposeAppBoundedAsync");
        Assert.True(timeoutLogAt >= 0, "timeout LogWarning not found in DisposeAppBoundedAsync");
        Assert.True(trackAt < timeoutLogAt,
            "TrackPendingDisposal must run BEFORE the timeout warning log in DisposeAppBoundedAsync " +
            "(issues #414/#461): a throwing logger must never skip pending tracking");

        Assert.True(
            body.Contains("disposalTask != null", StringComparison.Ordinal)
            || body.Contains("disposalTask is not null", StringComparison.Ordinal),
            "the timeout catch must null-guard the disposal task before tracking (issue #461): " +
            "when creation itself throws there is no task to track, and tracking null would " +
            "fault the catch (exceptions in a catch are not re-caught by the sibling catch)");
    }

    // ------------------------------------------------------------------
    // Harness / reflection helpers (mirroring the #402/#414 shapes).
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

    private static Task<bool> InvokeDisposeAppBoundedAsync(DeckServer server, WebApplication app, int port)
    {
        var method = typeof(DeckServer).GetMethod(
                "DisposeAppBoundedAsync", BindingFlags.NonPublic | BindingFlags.Instance,
                binder: null, types: [typeof(WebApplication), typeof(int), typeof(long)], modifiers: null)
            ?? throw new InvalidOperationException(
                "deadline DisposeAppBoundedAsync(WebApplication,int,long) not found — update the #461 tests");
        // One full stop budget ahead on the monotonic clock, matching the
        // production NewStopDeadline() shape (#424 total-budget semantics).
        var deadline = Environment.TickCount64 + 5000;
        return (Task<bool>)method.Invoke(server, [app, port, deadline])!;
    }

    private static void SetPrivateField(DeckServer server, string name, object? value)
    {
        var field = typeof(DeckServer).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"DeckServer field '{name}' not found — update the #461 tests");
        field.SetValue(server, value);
    }

    private static object? GetPrivateField(DeckServer server, string name)
    {
        var field = typeof(DeckServer).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"DeckServer field '{name}' not found — update the #461 tests");
        return field.GetValue(server);
    }

    private static bool IsDisposalPendingForPort(DeckServer server, int port)
    {
        var field = typeof(DeckServer).GetField("_pendingDisposals", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_pendingDisposals field not found — update the #461 tests");
        var pending = (IDictionary)(field.GetValue(server)
            ?? throw new InvalidOperationException("_pendingDisposals was null"));
        return pending[port] is Task task && !task.IsCompleted;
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

    private static string ReadDeckServerSource()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        return File.ReadAllText(Path.Combine(
            root, "VyralBot/src/VyralBot.UI/Services/VyralDeck/DeckServer.cs"));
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

    /// <summary>
    /// Disposal throws SYNCHRONOUSLY at the call site (a non-async
    /// <see cref="IAsyncDisposable.DisposeAsync"/> that throws instead of
    /// returning a faulted task) — the shape the pre-fix creation-outside-try
    /// let escape DeckServer's bounded disposal.
    /// </summary>
    private sealed class SyncThrowingDisposableService461 : IAsyncDisposable
    {
        /// <summary>Signalled synchronously when disposal reaches this service.</summary>
        public ManualResetEventSlim DisposeStarted { get; } = new(false);

        public ValueTask DisposeAsync()
        {
            DisposeStarted.Set();
            throw new InvalidOperationException("synchronous host disposal throw (test #461)");
        }
    }

    private sealed class HangingDisposableService461 : IAsyncDisposable
    {
        private readonly TaskCompletionSource _never =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Signalled synchronously when disposal reaches this service.</summary>
        public ManualResetEventSlim DisposeStarted { get; } = new(false);

        public ValueTask DisposeAsync()
        {
            DisposeStarted.Set();
            return new ValueTask(_never.Task);
        }
    }

    private sealed class CapturingLogger461<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public IReadOnlyCollection<(LogLevel Level, string Message, Exception? Exception)> Entries
            => _entries.ToArray();

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _entries.Enqueue((logLevel, formatter(state, exception), exception));

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }

    /// <summary>Records every entry, then throws on Warning (isolates the fault-path guard).</summary>
    private sealed class ThrowingOnWarningLogger461 : ILogger<DeckServer>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public IReadOnlyCollection<(LogLevel Level, string Message, Exception? Exception)> Entries
            => _entries.ToArray();

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            _entries.Enqueue((logLevel, formatter(state, exception), exception));
            if (logLevel == LogLevel.Warning)
            {
                throw new InvalidOperationException("throwing logger fault (test #461)");
            }
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }
}
