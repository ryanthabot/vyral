using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.EventBus;
using Xunit;

[assembly: HostingStartup(typeof(VyralBot.UI.Tests.SlowHostingStartup396))]

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #396: WebServerService lifecycle gate held ~25s worst case.
/// 1. Readiness park is unwakeable by Dispose: StartAsync holds the gate
///    through Task.Delay(15s, no token) in the readiness race, while Dispose
///    only flips _disposed and then queues behind the gate — a start parked
///    before ApplicationStarted cannot observe the disposal until
///    started/runTask/the 15s delay wins.
/// 2. Teardown bounds stack sequentially: failed-start teardown waits
///    run-task 5s + host-dispose 5s; StopAsyncCore likewise (~10s), even
///    though a timed-out disposal can be abandoned to the #366/#377
///    pending-disposal machinery. Teardown must run against ONE total
///    budget, abandoning whatever remains to pending tracking.
/// Staged deterministically:
/// (1) a hosting-startup hosted service blocks the real host startup before
///     ApplicationStarted (armed only for this test), so the start is
///     provably parked in the readiness race when Dispose runs;
/// (2) a staged generation whose run task never completes and whose host
///     disposal hangs (#347/#366 seams).
/// Each behavioural test is paired with a source pin.
/// Runs in <see cref="SoundServiceBroadcasterCollectionDefinition"/>
/// (DisableParallelization): owns the process-wide broadcaster slot and a
/// process-wide env var, exactly like the #257/#347/#366 tests.
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue396WebServerGateBudgetTests
{
    // ------------------------------------------------------------------
    // 1. Behavioural readiness wake: a start parked before
    //    ApplicationStarted must settle promptly once Dispose flips
    //    _disposed (pre-fix it stays parked until the 15s delay wins, so
    //    the gate — and Dispose's sync-blocked teardown behind it — is
    //    held for the full readiness window).
    // ------------------------------------------------------------------

    [Fact]
    public async Task DisposeDuringParkedStart_WakesReadinessPromptly()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var previousHostingStartup = Environment.GetEnvironmentVariable(
            "ASPNETCORE_HOSTINGSTARTUPASSEMBLIES");
        var harness = CreateHarness();
        Task<bool>? startTask = null;
        Task? disposeTask = null;
        try
        {
            SlowStartGate396.Entered.Reset();
            SlowStartGate396.Release.Reset();
            SlowStartGate396.Armed = true;
            Environment.SetEnvironmentVariable(
                "ASPNETCORE_HOSTINGSTARTUPASSEMBLIES",
                typeof(Issue396WebServerGateBudgetTests).Assembly.GetName().Name);

            startTask = Task.Run(() => harness.Server.StartAsync(0));

            // Precondition: the host is provably blocked before
            // ApplicationStarted (the armed hosted service is inside
            // StartAsync), so the start is parked in the readiness race.
            var entered = await Task.Run(() => SlowStartGate396.Entered.Wait(TimeSpan.FromSeconds(15)));
            Assert.True(entered,
                "test setup: the staged slow hosted service was never entered — the hosting-startup " +
                "seam did not inject it, so the start is not provably parked before ApplicationStarted");
            Assert.False(startTask.IsCompleted,
                "test setup: start completed while the host start was blocked");

            var watch = Stopwatch.StartNew();
            disposeTask = Task.Run(() => harness.Server.Dispose());

            bool result;
            try
            {
                result = await startTask.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                Assert.Fail(
                    $"StartAsync parked in the readiness race did not settle within 10s of Dispose: " +
                    $"the 15s Task.Delay carries no disposed/shutdown signal, so Dispose (which flips " +
                    $"_disposed then queues behind the gate) cannot wake it; elapsed={watch.Elapsed}");
                throw;
            }
            watch.Stop();

            Assert.False(result,
                "a start aborted by Dispose during readiness must report honest false, not running");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8),
                $"parked start settled only after {watch.Elapsed}: Dispose must wake the readiness wait " +
                "promptly (gate held ~25s worst case pre-fix: 15s park + 5s run-task + 5s disposal)");
            Assert.False(harness.Server.IsRunning);

            // Dispose itself must also complete promptly once the parked
            // start has been woken and torn down under the shared budget.
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(15));
            disposeTask = null;
        }
        finally
        {
            // Unblock the staged hosted service first so cleanup can never
            // strand a host behind the test.
            SlowStartGate396.Release.Set();
            if (disposeTask != null)
            {
                try { await disposeTask.WaitAsync(TimeSpan.FromSeconds(15)); } catch { }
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
    // 2. Behavioural stop budget: run-task never completes AND host
    //    disposal hangs. Pre-fix StopAsyncCore stacks 5s + 5s under the
    //    gate (~10s). Post-fix one total budget (~5s) bounds the whole
    //    teardown, the gate is released, and the still-pending disposal
    //    refuses a same-port restart (#366 honesty preserved).
    // ------------------------------------------------------------------

    [Fact]
    public async Task StopWithBothWaitsHung_CompletesWithinSingleTotalBudget()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness();
        var freePort = GetFreePort();

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<ControllableHangingDisposableService396>();
        var stagedApp = builder.Build();
        var hanging = stagedApp.Services.GetRequiredService<ControllableHangingDisposableService396>();

        var neverRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stagedCts = new CancellationTokenSource();
        RequiredField(typeof(WebServerService), "_generation").SetValue(harness.Server, 1);
        RequiredField(typeof(WebServerService), "_cts").SetValue(harness.Server, stagedCts);
        RequiredField(typeof(WebServerService), "_runTask").SetValue(harness.Server, neverRun.Task);
        RequiredField(typeof(WebServerService), "_app").SetValue(harness.Server, stagedApp);
        RequiredField(typeof(WebServerService), "_currentPort").SetValue(harness.Server, freePort);
        RequiredField(typeof(WebServerService), "_isRunning").SetValue(harness.Server, true);

        try
        {
            var watch = Stopwatch.StartNew();
            await harness.Server.StopAsync().WaitAsync(TimeSpan.FromSeconds(25));
            watch.Stop();

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(7.5),
                $"StopAsync with both waits hung took {watch.Elapsed}: the run-task wait and the host " +
                "disposal must share ONE total teardown budget (~5s), not stack 5s+5s under the gate");

            // Honesty preserved: the abandoned disposal is pending, so a
            // same-port restart is refused (and that refusal acquiring the
            // gate proves the gate was released).
            Assert.False(
                await harness.Server.StartAsync(freePort).WaitAsync(TimeSpan.FromSeconds(15)),
                $"StartAsync({freePort}) reported success while the abandoned host disposal for that " +
                "port is still pending");
        }
        finally
        {
            hanging.Release();
            neverRun.TrySetResult();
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
    // 3. Source pins: (a) Dispose signals shutdown BEFORE queueing on the
    //    gate and the readiness race includes that signal; (b) both
    //    teardown sites compute ONE deadline before the run-task wait and
    //    pass it to the bounded disposal (no sequential 5s + 5s).
    // ------------------------------------------------------------------

    [Fact]
    public void ReadinessRace_IncludesShutdownSignal_SignalledByDisposeBeforeGate_SourcePin()
    {
        var source = ReadWebServerServiceSource();

        var readiness = source.IndexOf("Task.WhenAny(", source.IndexOf("var started =", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.True(readiness >= 0, "readiness Task.WhenAny not found");
        var raceEnd = source.IndexOf("ConfigureAwait(false);", readiness, StringComparison.Ordinal);
        Assert.True(raceEnd > readiness, "readiness race terminator not found");
        var race = source.Substring(readiness, raceEnd - readiness);
        Assert.Contains("_shutdownSignal.Task", race);

        // #423 item 5: balanced-brace extraction instead of a 2500-char
        // slice (Dispose() is ~2200 chars, so the slice spilled into
        // the following method).
        var disposeBody = ExtractMethodBody(source, "public void Dispose()");
        var signal = disposeBody.IndexOf("_shutdownSignal.TrySetResult()", StringComparison.Ordinal);
        var gateStop = disposeBody.IndexOf("StopAsyncViaGate().GetAwaiter()", StringComparison.Ordinal);
        Assert.True(signal >= 0, "Dispose does not signal _shutdownSignal");
        Assert.True(gateStop > signal,
            "Dispose must signal shutdown BEFORE queueing its teardown behind the lifecycle gate, " +
            "so a start parked in readiness can observe it");
    }

    [Fact]
    public void TeardownSites_ShareSingleDeadline_SourcePin()
    {
        var source = ReadWebServerServiceSource();

        var failedStart = CatchSegment(source);
        AssertSingleDeadlineSegment(failedStart, "failed-start teardown");

        // #423 item 5: balanced-brace extraction of StopAsyncCore
        // instead of the marker-to-next-method substring.
        var stop = ExtractMethodBody(source, "private async Task StopAsyncCore()");
        AssertSingleDeadlineSegment(stop, "StopAsyncCore");
    }

    private static void AssertSingleDeadlineSegment(string segment, string site)
    {
        var deadline = segment.IndexOf("teardownDeadline", StringComparison.Ordinal);
        Assert.True(deadline >= 0, $"{site}: no single teardownDeadline computed");
        var runWait = segment.IndexOf("runTask.WaitAsync", StringComparison.Ordinal);
        Assert.True(runWait > deadline,
            $"{site}: teardownDeadline must be computed before the run-task wait");
        var disposal = segment.IndexOf("DisposeAppBoundedUntilAsync(app,", StringComparison.Ordinal);
        Assert.True(disposal > runWait,
            $"{site}: host disposal must run against the same deadline (DisposeAppBoundedUntilAsync)");
        Assert.DoesNotContain("WaitAsync(TimeSpan.FromSeconds(5))", segment);
        Assert.DoesNotContain("WaitAsync(TimeSpan.FromSeconds(15))", segment);
    }

    private static string CatchSegment(string source)
    {
        // #423 item 5: balanced-brace extraction of the enclosing catch
        // block instead of a 3000-char slice from the marker (which
        // spilled past the catch close into the next method).
        return ExtractCatchBlock(source, "Failed to start web server");
    }

    /// <summary>
    /// Balanced-brace extraction (Issue413 precedent, #423 item 5): the
    /// substring from a method's opening brace to its matching close.
    /// </summary>
    private static string ExtractMethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"method '{signature}' not found");
        var openBrace = source.IndexOf('{', start);
        Assert.True(openBrace >= 0, $"method '{signature}' has no body opening brace");
        return ExtractBalancedBlock(source, openBrace, $"method '{signature}'");
    }

    /// <summary>
    /// Balanced-brace extraction of the <c>catch</c> block enclosing
    /// <paramref name="marker"/>: nearest preceding catch keyword, then
    /// brace-matching from its opening brace.
    /// </summary>
    private static string ExtractCatchBlock(string source, string marker)
    {
        var markerAt = source.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(markerAt >= 0, $"catch marker '{marker}' not found");
        var catchAt = source.LastIndexOf("catch", markerAt, StringComparison.Ordinal);
        Assert.True(catchAt >= 0, $"enclosing catch for '{marker}' not found");
        var openBrace = source.IndexOf('{', catchAt);
        Assert.True(openBrace >= 0 && openBrace < markerAt, $"catch block for '{marker}' has no opening brace before the marker");
        return ExtractBalancedBlock(source, openBrace, $"catch block containing '{marker}'");
    }

    private static string ExtractBalancedBlock(string source, int openBrace, string what)
    {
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
        Assert.Fail($"{what} body never closes");
        return string.Empty;
    }

    // ------------------------------------------------------------------
    // Harness / staging helpers
    // ------------------------------------------------------------------

    private sealed class ControllableHangingDisposableService396 : IAsyncDisposable
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.TrySetResult();

        public ValueTask DisposeAsync() => new(_release.Task);
    }

    private sealed record Harness396(WebServerService Server, EventBus Bus, ServiceProvider Provider);

    private static Harness396 CreateHarness()
    {
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();
        var server = new WebServerService(NullLogger<WebServerService>.Instance, provider);
        return new Harness396(server, eventBus, provider);
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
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

    private static FieldInfo RequiredField(Type type, string name)
        => type.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
           ?? throw new InvalidOperationException($"{type.Name}.{name} moved — update the #396 tests");
}

/// <summary>
/// Test-only hosting startup (issue #396): injected via
/// ASPNETCORE_HOSTINGSTARTUPASSEMBLIES for exactly one test. When armed, its
/// hosted service blocks host startup before ApplicationStarted — the
/// deterministic "parked in the readiness race" staging. When not armed it
/// is a no-op, so its mere registration in the test assembly is inert.
/// </summary>
public sealed class SlowHostingStartup396 : IHostingStartup
{
    public void Configure(IWebHostBuilder builder)
        => builder.ConfigureServices((context, services) =>
            services.AddHostedService<SlowStartHostedService396>());
}

internal static class SlowStartGate396
{
    public static volatile bool Armed;
    public static readonly ManualResetEventSlim Entered = new(false);
    public static readonly ManualResetEventSlim Release = new(false);
}

public sealed class SlowStartHostedService396 : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!SlowStartGate396.Armed)
            return;

        SlowStartGate396.Entered.Set();
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(() => { SlowStartGate396.Release.Wait(); released.TrySetResult(); });
        using var registration = cancellationToken.Register(() => released.TrySetResult());
        await released.Task.ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
