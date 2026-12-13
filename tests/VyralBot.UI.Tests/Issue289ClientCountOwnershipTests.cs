using System;
using System.IO;
using System.Reflection;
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
/// Issue #289 (held follow-up from the PR #284 review): since #276
/// <see cref="AudioWebSocketBroadcaster.ClearBroadcast"/> is a CAS that
/// reports whether the caller owned the clear, but the web server's exit
/// paths reset the connected-client count independently of that result.
/// A losing clearer — the old instance's finally racing a newer start
/// that already installed its delegate and accepted clients — zeroes the
/// new instance's <see cref="AudioWebSocketBroadcaster.ConnectedClientCount"/>
/// even though its own delegate clear correctly lost. The reset must be
/// tied to the ownership return: only the clearer that actually cleared
/// the slot may reset the count.
///
/// Each test stages the losing-clearer state deterministically (newer
/// delegate installed in the static slot, new-instance clients counted)
/// and then drives one old-instance exit path, instead of relying on a
/// probabilistic concurrent stop/start race. A source pin covers the
/// pairing on every exit path. Runs in
/// <see cref="SoundServiceBroadcasterCollectionDefinition"/>
/// (DisableParallelization): these tests own the process-wide static
/// broadcaster slot, exactly like the #257/#276 tests.
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue289ClientCountOwnershipTests
{
    // ------------------------------------------------------------------
    // StopAsync finally: the old instance stops after a newer instance
    // has installed its delegate and counted its clients. The old
    // instance's clear loses (its delegate is no longer in the slot);
    // the new instance's count must survive.
    // ------------------------------------------------------------------

    [Fact]
    public async Task StopAsync_LosingClearer_PreservesNewerInstanceClientCount()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness();
        try
        {
            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0");

            // A newer instance has since installed its delegate in the
            // static slot and accepted two clients.
            var newBroadcast = NewDelegate();
            AudioWebSocketBroadcaster.BroadcastAsync = newBroadcast;
            AudioWebSocketBroadcaster.ClientConnected();
            AudioWebSocketBroadcaster.ClientConnected();
            Assert.Equal(2, AudioWebSocketBroadcaster.ConnectedClientCount);

            await harness.Server.StopAsync();

            Assert.Same(newBroadcast, AudioWebSocketBroadcaster.BroadcastAsync);
            Assert.Equal(2, AudioWebSocketBroadcaster.ConnectedClientCount);
        }
        finally
        {
            await ForceTeardownAsync(harness);
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // Run-task finally: the old host exits on its own after the newer
    // instance installed. IsRunning flips false last in that finally,
    // so it is the writer-side completion signal for the clear attempt.
    // (Pinned by #276 as already ownership-tied; kept here so the
    // #289 invariant covers every exit path in one place.)
    // ------------------------------------------------------------------

    [Fact]
    public async Task RunTaskExit_LosingClearer_PreservesNewerInstanceClientCount()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness();
        try
        {
            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0");

            var newBroadcast = NewDelegate();
            AudioWebSocketBroadcaster.BroadcastAsync = newBroadcast;
            AudioWebSocketBroadcaster.ClientConnected();
            AudioWebSocketBroadcaster.ClientConnected();
            Assert.Equal(2, AudioWebSocketBroadcaster.ConnectedClientCount);

            CancelServerCts(harness.Server);
            await WaitUntilAsync(() => !harness.Server.IsRunning,
                "old server run-task exit to report not running");

            Assert.Same(newBroadcast, AudioWebSocketBroadcaster.BroadcastAsync);
            Assert.Equal(2, AudioWebSocketBroadcaster.ConnectedClientCount);
        }
        finally
        {
            await ForceTeardownAsync(harness);
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // Failed-start catch: this instance installed its delegate, a newer
    // instance then replaced it in the slot and counted clients, and
    // this start fails. The catch's clear loses; the new count must
    // survive. Staged deterministically: _audioBroadcast holds this
    // instance's (now losing) delegate exactly as it does at catch
    // entry after a real install-then-fail, and the missing IEventBus
    // registration makes the start throw into that catch.
    // ------------------------------------------------------------------

    [Fact]
    public async Task FailedStart_LosingClearer_PreservesNewerInstanceClientCount()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        // No IEventBus registered: StartAsync throws at the parent-service
        // lookup and lands in the failed-start catch.
        var emptyProvider = new ServiceCollection().BuildServiceProvider();
        var server = new WebServerService(
            NullLogger<WebServerService>.Instance, emptyProvider);
        try
        {
            var oldBroadcast = NewDelegate();
            SetAudioBroadcast(server, oldBroadcast);

            var newBroadcast = NewDelegate();
            AudioWebSocketBroadcaster.BroadcastAsync = newBroadcast;
            AudioWebSocketBroadcaster.ClientConnected();
            AudioWebSocketBroadcaster.ClientConnected();
            Assert.Equal(2, AudioWebSocketBroadcaster.ConnectedClientCount);

            Assert.False(await server.StartAsync(0),
                "start without a registered IEventBus must report failure");

            Assert.Same(newBroadcast, AudioWebSocketBroadcaster.BroadcastAsync);
            Assert.Equal(2, AudioWebSocketBroadcaster.ConnectedClientCount);
        }
        finally
        {
            try { await server.StopAsync(); } catch { }
            emptyProvider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }

    // ------------------------------------------------------------------
    // Source pin: every ResetClientCount in WebServerService must sit
    // behind the ClearBroadcast ownership check — the behavioural
    // tests above can only stage one interleaving per exit path, this
    // pins the pairing itself so a future unconditional reset fails
    // deterministically.
    // ------------------------------------------------------------------

    [Fact]
    public void ResetClientCount_OnlyBehindClearBroadcastOwnership_SourcePin()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        var source = File.ReadAllText(Path.Combine(
            root, "VyralBot/src/VyralBot.Api/Services/WebServerService.cs"));

        var guardedClears = CountOccurrences(source,
            "if (VyralBot.Core.Services.Audio.AudioWebSocketBroadcaster.ClearBroadcast(");
        var resets = CountOccurrences(source, "ResetClientCount()");

        Assert.Equal(3, resets);
        Assert.Equal(resets, guardedClears);
    }

    // ------------------------------------------------------------------
    // Harness / helpers (mirrors the #276 harness)
    // ------------------------------------------------------------------

    private static Func<string, Task> NewDelegate()
    {
        var sink = new object();
        return _ =>
        {
            GC.KeepAlive(sink);
            return Task.CompletedTask;
        };
    }

    private sealed record Harness289(WebServerService Server, EventBus Bus, ServiceProvider Provider);

    private static Harness289 CreateHarness()
    {
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();
        var server = new WebServerService(NullLogger<WebServerService>.Instance, provider);
        return new Harness289(server, eventBus, provider);
    }

    private static async Task ForceTeardownAsync(Harness289 harness)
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

    private static int CountOccurrences(string source, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = source.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    private static FieldInfo RequiredField(Type type, string name)
        => type.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
           ?? throw new InvalidOperationException($"{type.Name}.{name} moved — update the #289 tests");

    private static void SetAudioBroadcast(WebServerService server, Func<string, Task>? value)
        => RequiredField(typeof(WebServerService), "_audioBroadcast").SetValue(server, value);

    private static void CancelServerCts(WebServerService server)
    {
        var cts = (CancellationTokenSource?)RequiredField(typeof(WebServerService), "_cts")
            .GetValue(server)
            ?? throw new InvalidOperationException("WebServerService._cts is null — update the #289 tests");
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
                    dir.FullName, "VyralBot/src/VyralBot.Api/Services/WebServerService.cs");
                if (File.Exists(candidate))
                    return dir.FullName;

                dir = dir.Parent;
            }
        }

        return null;
    }
}
