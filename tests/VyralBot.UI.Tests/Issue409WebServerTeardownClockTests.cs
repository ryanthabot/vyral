using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.EventBus;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #409 (follow-ups from PR #407 review):
/// 1. Monotonic teardown clock: the shared teardown-budget deadline math
///    (#396 helper, used by the failed-start teardown, StopAsyncCore and
///    the standalone bounded-disposal wrapper) must run on a monotonic
///    clock (Environment.TickCount64), not wall-clock DateTime — an NTP
///    adjustment / clock change must not extend or instantly-expire the
///    budget. Pinned at the source (no DateTime budget math anywhere in
///    WebServerService) plus the unchanged WaitAsync(Remaining...) call
///    shape the #347 pin relies on; behaviour is otherwise unchanged.
/// 2. StopAsync-vs-Dispose readiness wake: an explicit public StopAsync
///    must also wake a start parked in the readiness race (symmetric with
///    Dispose since #396) — signalling BEFORE queueing on the lifecycle
///    gate — instead of queueing behind the very gate the parked start
///    holds and out-waiting the full 15s readiness delay. The signal is
///    per-start (recreated for each generation), so completing it on stop
///    must not poison a later restart on the same instance.
/// The parked start is staged deterministically with the #396 slow-hosted-
/// service gate. Runs in <see cref="SoundServiceBroadcasterCollectionDefinition"/>
/// (DisableParallelization): owns the process-wide broadcaster slot and a
/// process-wide env var, exactly like the #257/#347/#396 tests.
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue409WebServerTeardownClockTests
{
    // ------------------------------------------------------------------
    // 1. Behavioural: a start parked before ApplicationStarted must
    //    settle promptly (honest false) once StopAsync is issued, and
    //    the instance must remain reusable afterwards (a stop is not a
    //    dispose: the one-shot wake must not poison the next start).
    // ------------------------------------------------------------------

    [Fact]
    public async Task StopAsyncDuringParkedStart_WakesReadinessPromptly_AndInstanceStaysReusable()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var previousHostingStartup = Environment.GetEnvironmentVariable(
            "ASPNETCORE_HOSTINGSTARTUPASSEMBLIES");
        var harness = CreateHarness();
        Task<bool>? startTask = null;
        Task? stopTask = null;
        try
        {
            SlowStartGate396.Entered.Reset();
            SlowStartGate396.Release.Reset();
            SlowStartGate396.Armed = true;
            Environment.SetEnvironmentVariable(
                "ASPNETCORE_HOSTINGSTARTUPASSEMBLIES",
                typeof(Issue409WebServerTeardownClockTests).Assembly.GetName().Name);

            startTask = Task.Run(() => harness.Server.StartAsync(0));

            // Precondition: provably parked in the readiness race (the armed
            // hosted service is inside its StartAsync, before
            // ApplicationStarted).
            var entered = await Task.Run(() => SlowStartGate396.Entered.Wait(TimeSpan.FromSeconds(15)));
            Assert.True(entered,
                "test setup: the staged slow hosted service was never entered — the hosting-startup " +
                "seam did not inject it, so the start is not provably parked before ApplicationStarted");
            Assert.False(startTask.IsCompleted,
                "test setup: start completed while the host start was blocked");

            var watch = Stopwatch.StartNew();
            stopTask = Task.Run(() => harness.Server.StopAsync());

            bool result;
            try
            {
                result = await startTask.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                Assert.Fail(
                    $"StartAsync parked in the readiness race did not settle within 10s of StopAsync: " +
                    $"only Dispose completes the shutdown signal, so a public stop queues behind the gate " +
                    $"the parked start holds and out-waits the 15s readiness delay; elapsed={watch.Elapsed}");
                throw;
            }
            watch.Stop();

            Assert.False(result,
                "a start aborted by StopAsync during readiness must report honest false, not running");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8),
                $"parked start settled only after {watch.Elapsed}: StopAsync must wake the readiness wait " +
                "promptly (symmetric with Dispose), not queue behind the lifecycle gate");
            Assert.False(harness.Server.IsRunning);

            // The stop itself must also complete promptly now the parked
            // start has been woken and torn down under the shared budget.
            await stopTask.WaitAsync(TimeSpan.FromSeconds(15));
            stopTask = null;

            // A stop is not a dispose: the instance stays reusable. The
            // per-start wake signal must be recreated for the next
            // generation, so this restart is not instantly aborted by the
            // signal the stop completed.
            SlowStartGate396.Release.Set();
            SlowStartGate396.Armed = false;
            Assert.True(
                await harness.Server.StartAsync(0).WaitAsync(TimeSpan.FromSeconds(15)),
                "restart after a stop-aborted start reported false: the completed wake signal " +
                "poisoned the next generation instead of being recreated per start");
            Assert.True(harness.Server.IsRunning);
            await harness.Server.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(harness.Server.IsRunning);
        }
        finally
        {
            // Unblock the staged hosted service first so cleanup can never
            // strand a host behind the test.
            SlowStartGate396.Release.Set();
            if (stopTask != null)
            {
                try { await stopTask.WaitAsync(TimeSpan.FromSeconds(15)); } catch { }
            }
            if (startTask != null)
            {
                try { await startTask.WaitAsync(TimeSpan.FromSeconds(15)); } catch { }
            }
            SlowStartGate396.Armed = false;
            Environment.SetEnvironmentVariable(
                "ASPNETCORE_HOSTINGSTARTUPASSEMBLIES", previousHostingStartup);
            try { await Task.Run(() => harness.Server.Dispose()).WaitAsync(TimeSpan.FromSeconds(10)); }
            catch { }
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // 2. Source pin: teardown-budget math runs on a monotonic clock.
    //    No wall-clock reads and no DateTime-typed deadline anywhere in
    //    the file; the shared-budget helper keeps the call shape the
    //    #347 pin relies on.
    // ------------------------------------------------------------------

    [Fact]
    public void TeardownBudget_UsesMonotonicClock_SourcePin()
    {
        var source = ReadWebServerServiceSource();

        Assert.DoesNotContain("DateTime.UtcNow", source);
        Assert.DoesNotContain("DateTime.Now", source);
        Assert.DoesNotContain("DateTime teardownDeadline", source);
        Assert.Contains("Environment.TickCount64", source);
        Assert.Contains("WaitAsync(RemainingTeardownBudget(teardownDeadline))", source);
    }

    // ------------------------------------------------------------------
    // 3. Source pin: public StopAsync completes the shutdown signal
    //    BEFORE queueing its teardown on the lifecycle gate (the same
    //    order Dispose uses) so a parked start can observe it.
    // ------------------------------------------------------------------

    [Fact]
    public void StopAsync_SignalsShutdownBeforeGate_SourcePin()
    {
        var source = ReadWebServerServiceSource();

        var stop = source.IndexOf("public async Task StopAsync()", StringComparison.Ordinal);
        Assert.True(stop >= 0, "public StopAsync() not found");
        var end = source.IndexOf("private async Task StopAsyncViaGate()", stop, StringComparison.Ordinal);
        Assert.True(end > stop, "StopAsyncViaGate() not found after public StopAsync()");
        var body = source.Substring(stop, end - stop);

        var signal = body.IndexOf("_shutdownSignal.TrySetResult()", StringComparison.Ordinal);
        var gate = body.IndexOf("StopAsyncViaGate()", StringComparison.Ordinal);
        Assert.True(signal >= 0,
            "public StopAsync does not complete _shutdownSignal: only Dispose wakes a parked start");
        Assert.True(gate > signal,
            "StopAsync must signal shutdown BEFORE queueing behind the lifecycle gate, " +
            "so a start parked in readiness (holding the gate) can observe it");
    }

    // ------------------------------------------------------------------
    // Harness / helpers
    // ------------------------------------------------------------------

    private sealed record Harness409(WebServerService Server, EventBus Bus, ServiceProvider Provider);

    private static Harness409 CreateHarness()
    {
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();
        var server = new WebServerService(NullLogger<WebServerService>.Instance, provider);
        return new Harness409(server, eventBus, provider);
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
                var candidate = Path.Combine(
                    dir.FullName, "VyralBot/src/VyralBot.Api/Services/WebServerService.cs");
                if (File.Exists(candidate))
                    return dir.FullName;

                dir = dir.Parent;
            }
        }
        return null;
    }
}
