using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.EventBus;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #276 (held follow-ups from the PR #273 review): the #257
/// identity-guarded clear must hold on <i>every</i> exit path, not only the
/// normal <see cref="WebServerService.StopAsync"/> finally.
/// <list type="number">
/// <item>Early-return / crashed-server paths: <c>StopAsync</c> used to return
/// immediately when <c>_isRunning</c> was false, and a crashed run task only
/// flipped <c>_isRunning</c> to false in its finally — both left the installed
/// <see cref="AudioWebSocketBroadcaster.BroadcastAsync"/> delegate (a stale
/// closure over the dead app instance's audio-client set) in the static slot.</item>
/// <item><see cref="AudioWebSocketBroadcaster.ClearBroadcast"/> used a
/// check-then-set (<c>if (same) slot = null</c>), so a concurrent reinstall
/// between the check and the assignment could be cleared by the losing
/// clearer. The clear must be a single atomic compare-exchange.</item>
/// <item>End-to-end live-socket restart: a client connected over a real
/// socket receives a broadcast, the server stops (delegate cleared), the
/// server restarts (fresh delegate instance), and a reconnected client
/// receives broadcasts on the new instance.</item>
/// </list>
/// Runs in <see cref="SoundServiceBroadcasterCollectionDefinition"/>
/// (DisableParallelization): these tests own the process-wide static
/// broadcaster slot, exactly like the #257 tests.
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue276WebServerBroadcasterClearPathTests
{
    // ------------------------------------------------------------------
    // #276.1a — StopAsync early-return path: _isRunning already false.
    // The flag flip below mirrors exactly what the run task's finally does
    // when the host exits on its own (crash): _isRunning = false while
    // _cts/_app/_audioBroadcast are still installed. StopAsync must not
    // early-return past the clear.
    // ------------------------------------------------------------------

    [Fact]
    public async Task StopAsync_WhenNotRunning_EarlyReturnPath_ClearsInstalledDelegate()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness();
        try
        {
            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0");
            Assert.NotNull(AudioWebSocketBroadcaster.BroadcastAsync);
            await WaitUntilAsync(() => harness.Server.IsRunning, "server to report running");

            // Simulate the crashed-server state the run-task finally leaves
            // behind: not running, but the delegate is still installed.
            SetIsRunning(harness.Server, false);

            await harness.Server.StopAsync();

            Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);
        }
        finally
        {
            await ForceTeardownAsync(harness);
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
        }
    }

    // ------------------------------------------------------------------
    // #276.1b — crashed-server path: the run task exits on its own (its
    // token is cancelled underneath StopAsync, the same finally an
    // exception/crash exit runs). The delegate must be cleared by that
    // exit itself — before anyone calls StopAsync — and IsRunning
    // flipping to false is the writer's own completion signal (the flag
    // is written last in the run-task finally).
    // ------------------------------------------------------------------

    [Fact]
    public async Task CrashedServer_RunTaskExit_ClearsDelegateWithoutStopAsync()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness();
        try
        {
            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0");
            Assert.NotNull(AudioWebSocketBroadcaster.BroadcastAsync);

            CancelServerCts(harness.Server);
            await WaitUntilAsync(() => !harness.Server.IsRunning, "crashed server to report not running");

            Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);
        }
        finally
        {
            await ForceTeardownAsync(harness);
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
        }
    }

    [Fact]
    public async Task StopAsync_AfterCrash_ClearsDelegateAndResetsCount()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness();
        try
        {
            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0");
            Assert.NotNull(AudioWebSocketBroadcaster.BroadcastAsync);

            // A client that died with the host: incremented, never decremented.
            AudioWebSocketBroadcaster.ClientConnected();

            CancelServerCts(harness.Server);
            await WaitUntilAsync(() => !harness.Server.IsRunning, "crashed server to report not running");

            await harness.Server.StopAsync();

            Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);
            Assert.Equal(0, AudioWebSocketBroadcaster.ConnectedClientCount);
        }
        finally
        {
            await ForceTeardownAsync(harness);
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
        }
    }

    [Fact]
    public async Task Dispose_AfterCrash_ClearsDelegate()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness();
        try
        {
            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0");
            Assert.NotNull(AudioWebSocketBroadcaster.BroadcastAsync);

            CancelServerCts(harness.Server);
            await WaitUntilAsync(() => !harness.Server.IsRunning, "crashed server to report not running");

            // Dispose is synchronous-over-async by design (existing shape);
            // run it pool-side so no test synchronization context is involved.
            await Task.Run(() => harness.Server.Dispose());

            Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);
        }
        finally
        {
            await ForceTeardownAsync(harness);
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
        }
    }

    // ------------------------------------------------------------------
    // #276.1c — start-failure path: a start that never installs (port
    // already in use) must leave nothing stale behind.
    // ------------------------------------------------------------------

    [Fact]
    public async Task FailedStart_OnOccupiedPort_LeavesNoStaleDelegate()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var occupiedPort = ((IPEndPoint)listener.LocalEndpoint).Port;

            Assert.False(await harness.Server.StartAsync(occupiedPort),
                "start on an occupied port must report failure");
            Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);
        }
        finally
        {
            listener.Stop();
            await ForceTeardownAsync(harness);
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
        }
    }

    // ------------------------------------------------------------------
    // #276.2 — atomic compare-exchange in ClearBroadcast.
    // Behavioural invariant (concurrent clear vs reinstall): the clearer's
    // compare-exchange either wins before the reinstall (slot null, then
    // the reinstall overwrites) or loses after it (comparand no longer
    // matches, slot untouched) — the newer delegate must survive in every
    // interleaving. The pre-fix check-then-set has a window between the
    // identity check and the assignment where the reinstall lands and is
    // then nulled by the losing clearer. Because that window is a handful
    // of instructions, the deterministic reproducer is the source pin
    // below; this loop is the behavioural invariant it protects.
    // ------------------------------------------------------------------

    [Fact]
    public async Task ClearBroadcast_ConcurrentClearVsReinstall_NeverClearsNewerDelegate()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        try
        {
            for (var iteration = 0; iteration < 300; iteration++)
            {
                var oldBroadcast = NewDelegate();
                var newBroadcast = NewDelegate();
                Assert.NotSame(oldBroadcast, newBroadcast);
                AudioWebSocketBroadcaster.BroadcastAsync = oldBroadcast;

                using var release = new ManualResetEventSlim(false);
                var clearer = Task.Run(() =>
                {
                    release.Wait();
                    for (var i = 0; i < 100; i++)
                        AudioWebSocketBroadcaster.ClearBroadcast(oldBroadcast);
                });
                var installer = Task.Run(() =>
                {
                    release.Wait();
                    // Vary where the reinstall lands inside the clearer's loop.
                    Thread.SpinWait(200 + (iteration % 7) * 300);
                    AudioWebSocketBroadcaster.BroadcastAsync = newBroadcast;
                });

                release.Set();
                await Task.WhenAll(clearer, installer).WaitAsync(TimeSpan.FromSeconds(30));

                Assert.Same(newBroadcast, AudioWebSocketBroadcaster.BroadcastAsync);
            }
        }
        finally
        {
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
        }
    }

    [Fact]
    public void ClearBroadcast_UsesAtomicCompareExchange_SourcePin()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        var source = File.ReadAllText(Path.Combine(
            root, "VyralBot/src/VyralBot.Core/Services/Audio/AudioWebSocketBroadcaster.cs"));

        var methodIndex = source.IndexOf("ClearBroadcast", StringComparison.Ordinal);
        Assert.True(methodIndex >= 0, "ClearBroadcast not found — update the #276 tests");
        var method = source.Substring(methodIndex, Math.Min(900, source.Length - methodIndex));

        // The pre-fix body checked identity and then assigned null in two
        // steps; a reinstall between them was cleared. The fix must be one
        // atomic compare-exchange against the expected delegate.
        Assert.Contains("Interlocked.CompareExchange(ref BroadcastAsync, null, expectedBroadcast)", method);
        Assert.DoesNotContain("BroadcastAsync = null", method);
    }

    // ------------------------------------------------------------------
    // #276.3 — live-socket restart: real WebSocket clients on both sides
    // of a stop/start cycle, broadcasts delivered by each delegate
    // instance in turn.
    // ------------------------------------------------------------------

    [Fact]
    public async Task LiveSocket_Restart_ReconnectReceivesBroadcastOnNewDelegate()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness();
        ClientWebSocket? firstClient = null;
        ClientWebSocket? secondClient = null;
        try
        {
            // First server life: connect a real socket client and broadcast.
            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0 (first start)");
            var firstPort = harness.Server.Port;
            Assert.True(firstPort > 0, $"first server reports Port={firstPort}");
            var firstBroadcast = AudioWebSocketBroadcaster.BroadcastAsync;
            Assert.NotNull(firstBroadcast);

            firstClient = await ConnectAudioClientAsync(firstPort);
            // ConnectedClientCount is incremented after the socket joins the
            // broadcast set, so count==1 is the writer-side signal that a
            // broadcast will actually reach this client.
            await WaitUntilAsync(
                () => AudioWebSocketBroadcaster.ConnectedClientCount == 1,
                "first audio client to join the broadcast set");

            await firstBroadcast!("vyral-276-first");
            Assert.Equal("vyral-276-first", await ReceiveTextAsync(firstClient));

            await CloseClientAsync(firstClient);
            firstClient.Dispose();
            firstClient = null;
            await WaitUntilAsync(
                () => AudioWebSocketBroadcaster.ConnectedClientCount == 0,
                "first audio client disconnect to be observed");

            // Stop clears the delegate; restart installs a fresh instance.
            await harness.Server.StopAsync();
            Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);

            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to restart on ephemeral port 0");
            var secondPort = harness.Server.Port;
            Assert.True(secondPort > 0, $"restarted server reports Port={secondPort}");
            var secondBroadcast = AudioWebSocketBroadcaster.BroadcastAsync;
            Assert.NotNull(secondBroadcast);
            Assert.NotSame(firstBroadcast, secondBroadcast);

            // Second life: a reconnected client receives on the new delegate.
            secondClient = await ConnectAudioClientAsync(secondPort);
            await WaitUntilAsync(
                () => AudioWebSocketBroadcaster.ConnectedClientCount == 1,
                "second audio client to join the broadcast set");

            await secondBroadcast!("vyral-276-second");
            Assert.Equal("vyral-276-second", await ReceiveTextAsync(secondClient));

            await CloseClientAsync(secondClient);
            secondClient.Dispose();
            secondClient = null;
            await WaitUntilAsync(
                () => AudioWebSocketBroadcaster.ConnectedClientCount == 0,
                "second audio client disconnect to be observed");

            await harness.Server.StopAsync();
            Assert.Null(AudioWebSocketBroadcaster.BroadcastAsync);
        }
        finally
        {
            firstClient?.Dispose();
            secondClient?.Dispose();
            await ForceTeardownAsync(harness);
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
        }
    }

    // ------------------------------------------------------------------
    // Harness / helpers
    // ------------------------------------------------------------------

    private static Func<string, Task> NewDelegate()
    {
        // Capture a fresh sink per call so every delegate is a distinct
        // instance with a distinct target: a non-capturing lambda hands
        // back the compiler-cached delegate instance every time, which
        // would make "old" and "new" literally the same instance (and
        // clearing old would then legitimately clear new).
        var sink = new object();
        return _ =>
        {
            GC.KeepAlive(sink);
            return Task.CompletedTask;
        };
    }

    private sealed record Harness276(WebServerService Server, EventBus Bus, ServiceProvider Provider);

    private static Harness276 CreateHarness()
    {
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();
        var server = new WebServerService(NullLogger<WebServerService>.Instance, provider);
        return new Harness276(server, eventBus, provider);
    }

    /// <summary>
    /// Best-effort teardown that also works against the pre-fix leaked states
    /// the reproduction tests deliberately create (delegate installed,
    /// <c>_isRunning</c> false): cancel the run token and dispose the app
    /// directly if <see cref="WebServerService.StopAsync"/> left them behind.
    /// </summary>
    private static async Task ForceTeardownAsync(Harness276 harness)
    {
        try { await harness.Server.StopAsync(); } catch { }

        try
        {
            var cts = (CancellationTokenSource?)RequiredField(typeof(WebServerService), "_cts")
                .GetValue(harness.Server);
            try { cts?.Cancel(); } catch { }

            var runTask = (Task?)RequiredField(typeof(WebServerService), "_runTask")
                .GetValue(harness.Server);
            if (runTask != null)
            {
                try { await runTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }

            var app = RequiredField(typeof(WebServerService), "_app").GetValue(harness.Server);
            if (app is IAsyncDisposable disposableApp)
            {
                try { await disposableApp.DisposeAsync(); } catch { }
            }

            try { cts?.Dispose(); } catch { }
        }
        catch { }

        try { harness.Server.Dispose(); } catch { }
        harness.Bus.Dispose();
        harness.Provider.Dispose();
    }

    private static async Task<ClientWebSocket> ConnectAudioClientAsync(int port)
    {
        var client = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await client.ConnectAsync(new Uri($"ws://localhost:{port}/audio-ws"), timeout.Token);
        return client;
    }

    private static async Task CloseClientAsync(ClientWebSocket client)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await client.CloseAsync(
            WebSocketCloseStatus.NormalClosure, "done", timeout.Token);
    }

    private static async Task<string> ReceiveTextAsync(ClientWebSocket client)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var buffer = new byte[4096];
        var text = new StringBuilder();
        while (true)
        {
            var result = await client.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
            Assert.Equal(WebSocketMessageType.Text, result.MessageType);
            text.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
            if (result.EndOfMessage)
                return text.ToString();
        }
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

    private static FieldInfo RequiredField(Type type, string name)
        => type.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
           ?? throw new InvalidOperationException($"{type.Name}.{name} moved — update the #276 tests");

    private static void SetIsRunning(WebServerService server, bool value)
        => RequiredField(typeof(WebServerService), "_isRunning").SetValue(server, value);

    private static void CancelServerCts(WebServerService server)
    {
        var cts = (CancellationTokenSource?)RequiredField(typeof(WebServerService), "_cts")
            .GetValue(server)
            ?? throw new InvalidOperationException("WebServerService._cts is null — update the #276 tests");
        cts.Cancel();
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
                    "VyralBot/src/VyralBot.Core/Services/Audio/AudioWebSocketBroadcaster.cs");
                if (File.Exists(candidate))
                    return dir.FullName;

                dir = dir.Parent;
            }
        }

        return null;
    }
}
