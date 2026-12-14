using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Models;
using VyralBot.Core.Services.Profiles;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #365: the /audio-ws broadcast delegate installed by
/// <see cref="WebServerService"/> fanned out with
/// <c>Task.WhenAll(ws.SendAsync(..., CancellationToken.None))</c> and
/// re-encoded the payload inside the per-client select. One connected
/// OBS browser-source socket whose <c>SendAsync</c> never completes
/// (stalled client / half-open connection) therefore hung every sound
/// play indefinitely (SoundService awaits the delegate inline), and the
/// first client's fault failed the whole broadcast even when the other
/// clients had received the payload.
///
/// The behavioural tests drive the real installed delegate with a real
/// healthy <see cref="ClientWebSocket"/> plus a fake
/// <see cref="WebSocket"/> (injected into the delegate's captured
/// client dictionary) whose send either never completes or faults.
/// The broadcast must complete within a bound, must not fault because
/// of the bad client, the healthy client must still receive, the bad
/// send must carry a cancellable (bounded) token, and the timeout /
/// fault must be logged per client.
///
/// Runs in the existing <see cref="SoundServiceBroadcasterCollectionDefinition"/>
/// (DisableParallelization) because the broadcaster slot is process-wide
/// static state shared with the real-server WebServerService harnesses.
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue365AudioBroadcastStallTests
{
    private static readonly TimeSpan BroadcastBound = TimeSpan.FromSeconds(12);

    [Fact]
    public async Task Broadcast_WithStalledClient_CompletesWithinBound_HealthyClientStillReceives_AndStallIsLogged()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var logger = new CapturingLogger365<WebServerService>();
        var harness = CreateHarness(logger);
        ClientWebSocket? healthy = null;
        ConcurrentDictionary<WebSocket, bool>? clients = null;
        FakeWebSocket? stalled = null;
        Task? broadcastTask = null;
        try
        {
            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0");
            var port = harness.Server.Port;
            Assert.True(port > 0, $"server reports Port={port}");
            var broadcast = AudioWebSocketBroadcaster.BroadcastAsync;
            Assert.NotNull(broadcast);

            healthy = await ConnectAudioClientAsync(port);
            await WaitUntilAsync(
                () => AudioWebSocketBroadcaster.ConnectedClientCount == 1,
                "healthy audio client to join the broadcast set");

            // Inject a socket that is Open but whose SendAsync never
            // completes (unless its token is cancelled) — the stalled
            // OBS browser source from the issue. Reflection over the
            // delegate closure is required because the client set is a
            // captured local with no production seam (the fix is scoped
            // to the delegate itself); the field is found by type, not
            // by name, so display-class renames do not matter.
            clients = GetAudioClients(broadcast!);
            stalled = new FakeWebSocket(FakeSendMode.StallForever);
            clients[stalled] = true;

            const string payload = "vyral-365-stall-payload";
            var receiveTask = ReceiveTextAsync(healthy);

            broadcastTask = broadcast!(payload);
            var winner = await Task.WhenAny(broadcastTask, Task.Delay(BroadcastBound));
            Assert.True(winner == broadcastTask,
                $"broadcast did not complete within {BroadcastBound.TotalSeconds}s while one client was stalled " +
                $"(status={broadcastTask.Status}); SoundService awaits this delegate inline, so every sound play hangs");

            // Per-client fault/timeout handling: the broadcast itself must
            // not fault just because the stalled client's send timed out.
            await broadcastTask;

            Assert.Equal(payload, await receiveTask.WaitAsync(TimeSpan.FromSeconds(15)));

            // The stalled send must have carried a bounded (cancellable)
            // token, not CancellationToken.None.
            Assert.True(stalled.SendCalls >= 1, "stalled fake never received a send");
            Assert.True(stalled.LastToken.CanBeCanceled,
                "broadcast send to the stalled client carried CancellationToken.None (unbounded)");

            // The stall is logged per client, not silently swallowed.
            Assert.Contains(logger.Entries,
                e => e.Level == LogLevel.Warning
                     && e.Message.Contains("broadcast", StringComparison.OrdinalIgnoreCase)
                     && e.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase));

            // A follow-up broadcast still reaches the healthy client
            // (the stalled socket must not poison subsequent plays).
            var secondReceive = ReceiveTextAsync(healthy);
            var secondBroadcast = broadcast!("vyral-365-second");
            var secondWinner = await Task.WhenAny(secondBroadcast, Task.Delay(BroadcastBound));
            Assert.True(secondWinner == secondBroadcast,
                $"follow-up broadcast did not complete within {BroadcastBound.TotalSeconds}s (status={secondBroadcast.Status})");
            await secondBroadcast;
            Assert.Equal("vyral-365-second",
                await secondReceive.WaitAsync(TimeSpan.FromSeconds(15)));
        }
        finally
        {
            if (stalled != null)
            {
                stalled.Abort();
                clients?.TryRemove(stalled, out _);
            }

            if (broadcastTask != null)
            {
                try { await broadcastTask.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch { }
            }

            healthy?.Dispose();
            try { await harness.Server.StopAsync(); } catch { }
            harness.Server.Dispose();
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
        }
    }

    [Fact]
    public async Task Broadcast_WithFaultingClient_CompletesAndHealthyClientStillReceives_FaultIsLogged()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var logger = new CapturingLogger365<WebServerService>();
        var harness = CreateHarness(logger);
        ClientWebSocket? healthy = null;
        ConcurrentDictionary<WebSocket, bool>? clients = null;
        FakeWebSocket? faulting = null;
        try
        {
            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0");
            var port = harness.Server.Port;
            Assert.True(port > 0, $"server reports Port={port}");
            var broadcast = AudioWebSocketBroadcaster.BroadcastAsync;
            Assert.NotNull(broadcast);

            healthy = await ConnectAudioClientAsync(port);
            await WaitUntilAsync(
                () => AudioWebSocketBroadcaster.ConnectedClientCount == 1,
                "healthy audio client to join the broadcast set");

            clients = GetAudioClients(broadcast!);
            faulting = new FakeWebSocket(FakeSendMode.Fault);
            clients[faulting] = true;

            const string payload = "vyral-365-fault-payload";
            var receiveTask = ReceiveTextAsync(healthy);

            var broadcastTask = broadcast!(payload);
            var winner = await Task.WhenAny(broadcastTask, Task.Delay(BroadcastBound));
            Assert.True(winner == broadcastTask,
                $"broadcast did not complete within {BroadcastBound.TotalSeconds}s (status={broadcastTask.Status})");

            // One client's fault must not fail the whole broadcast:
            // WhenAll used to propagate the first fault even though the
            // healthy client received (or was receiving) the payload.
            await broadcastTask;

            Assert.Equal(payload, await receiveTask.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Contains(logger.Entries,
                e => e.Level == LogLevel.Warning
                     && e.Message.Contains("broadcast", StringComparison.OrdinalIgnoreCase)
                     && e.Message.Contains("failed", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (faulting != null)
            {
                faulting.Abort();
                clients?.TryRemove(faulting, out _);
            }

            healthy?.Dispose();
            try { await harness.Server.StopAsync(); } catch { }
            harness.Server.Dispose();
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
        }
    }

    [Fact]
    public async Task SoundService_PlaySoundFileAsync_WithStalledBroadcastClient_CompletesInsteadOfHanging()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var harness = CreateHarness(new CapturingLogger365<WebServerService>());
        var root = Path.Combine(Path.GetTempPath(), "vyral-issue365-" + Guid.NewGuid().ToString("N"));
        var profileDir = Path.Combine(root, "profile");
        var soundsDir = Path.Combine(profileDir, "sounds");
        ConcurrentDictionary<WebSocket, bool>? clients = null;
        FakeWebSocket? stalled = null;
        try
        {
            Directory.CreateDirectory(soundsDir);
            File.WriteAllText(Path.Combine(soundsDir, "test.wav"), "fake audio bytes");

            Assert.True(await harness.Server.StartAsync(0),
                "embedded web server failed to start on ephemeral port 0");
            var broadcast = AudioWebSocketBroadcaster.BroadcastAsync;
            Assert.NotNull(broadcast);

            // No healthy client needed here: the stalled fake alone must
            // not hang SoundService, which awaits the delegate inline.
            clients = GetAudioClients(broadcast!);
            stalled = new FakeWebSocket(FakeSendMode.StallForever);
            clients[stalled] = true;

            var data = new IntegrationWave8DataService();
            data.ConfigValues["AudioSettings"] =
                """{"StreamerSoundsEnabled":false,"StreamSoundsEnabled":true,"MasterVolume":100,"WebSocketPort":8080}""";
            var soundLogger = new CapturingLogger365<SoundService>();
            var soundService = new SoundService(
                soundLogger,
                data,
                new StubProfileService365(profileDir));

            var playTask = soundService.PlaySoundFileAsync("test.wav", 1f);
            var winner = await Task.WhenAny(playTask, Task.Delay(BroadcastBound));
            Assert.True(winner == playTask,
                $"PlaySoundFileAsync did not complete within {BroadcastBound.TotalSeconds}s while a broadcast client was stalled (status={playTask.Status})");
            await playTask;

            // The post-broadcast log line is reached and the play is not
            // reported as an error.
            Assert.Contains(soundLogger.Entries,
                e => e.Message.Contains("Played sound"));
            Assert.DoesNotContain(soundLogger.Entries,
                e => e.Level == LogLevel.Error
                     && e.Message.Contains("Error playing sound file"));
        }
        finally
        {
            if (stalled != null)
            {
                stalled.Abort();
                clients?.TryRemove(stalled, out _);
            }

            try { await harness.Server.StopAsync(); } catch { }
            harness.Server.Dispose();
            harness.Bus.Dispose();
            harness.Provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BroadcastDelegate_EncodesOnceBeforeFanOut_AndSendsWithBoundedPerClientTimeout_SourcePin()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        var source = File.ReadAllText(Path.Combine(
            root, "VyralBot/src/VyralBot.Api/Services/WebServerService.cs"));

        var start = source.IndexOf("broadcast = async", StringComparison.Ordinal);
        Assert.True(start >= 0, "audio broadcast delegate assignment not found — update the #365 tests");
        var end = source.IndexOf("_audioBroadcast = broadcast;", start, StringComparison.Ordinal);
        Assert.True(end > start, "broadcast delegate terminator not found — update the #365 tests");
        var region = source.Substring(start, end - start);

        // Encode once per broadcast, before (not inside) the fan-out.
        var encodeCount = region.Split("Encoding.UTF8.GetBytes").Length - 1;
        Assert.True(encodeCount == 1,
            $"expected exactly one Encoding.UTF8.GetBytes in the broadcast delegate, found {encodeCount}: {region}");
        var encodeIndex = region.IndexOf("Encoding.UTF8.GetBytes", StringComparison.Ordinal);
        var fanOutIndex = region.IndexOf(".Select(", StringComparison.Ordinal);
        // #423 item 3: the fan-out is REQUIRED — a missing .Select(
        // (fanOutIndex < 0) must fail, not short-circuit the ordering
        // assert vacuously.
        Assert.True(fanOutIndex >= 0,
            $"per-client fan-out .Select( not found in the broadcast delegate: {region}");
        Assert.True(encodeIndex < fanOutIndex,
            $"payload must be encoded before the per-client fan-out: {region}");

        // No unbounded send: CancellationToken.None must not appear, and
        // each per-client send carries its own bounded timeout.
        Assert.DoesNotContain("CancellationToken.None", region);
        Assert.Contains("CancellationTokenSource", region);

        // #423 item 3 mutation-sensitive token-flow pin: the per-client
        // sendCts (created inside the fan-out with the bounded
        // sendTimeout) must be the token handed to that client's
        // SendAsync — presence of a CancellationTokenSource somewhere
        // in the region is not enough.
        var sendCtsIndex = region.IndexOf("CancellationTokenSource(sendTimeout)", StringComparison.Ordinal);
        Assert.True(sendCtsIndex > fanOutIndex,
            $"per-client sendCts must be created inside the fan-out with the bounded sendTimeout: {region}");
        var sendIndex = region.IndexOf(".SendAsync(", sendCtsIndex, StringComparison.Ordinal);
        Assert.True(sendIndex > sendCtsIndex,
            $"per-client SendAsync not found after its sendCts creation: {region}");
        var tokenIndex = region.IndexOf("sendCts.Token", sendIndex, StringComparison.Ordinal);
        Assert.True(tokenIndex > sendIndex,
            $"sendCts.Token must reach the per-client SendAsync call: {region}");
        var callClose = region.IndexOf("ConfigureAwait(false)", sendIndex, StringComparison.Ordinal);
        Assert.True(callClose > tokenIndex,
            $"the SendAsync call carrying sendCts.Token must complete after the token argument: {region}");
        var sendCall = region.Substring(sendIndex, callClose - sendIndex);
        Assert.Contains("sendCts.Token", sendCall);
        Assert.DoesNotContain("CancellationToken.None", sendCall);
    }

    // ------------------------------------------------------------------
    // Harness / helpers
    // ------------------------------------------------------------------

    private sealed record Harness365(WebServerService Server, EventBus Bus, ServiceProvider Provider);

    private static Harness365 CreateHarness(ILogger<WebServerService> logger)
    {
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();
        var server = new WebServerService(logger, provider);
        return new Harness365(server, eventBus, provider);
    }

    /// <summary>
    /// Finds the live audio-client dictionary captured by the installed
    /// broadcast delegate (closure field, located by type).
    /// </summary>
    private static ConcurrentDictionary<WebSocket, bool> GetAudioClients(Func<string, Task> broadcast)
    {
        var target = broadcast.Target
            ?? throw new InvalidOperationException("broadcast delegate has no closure target");
        foreach (var field in target.GetType().GetFields(
                     BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (field.FieldType == typeof(ConcurrentDictionary<WebSocket, bool>)
                && field.GetValue(target) is ConcurrentDictionary<WebSocket, bool> clients)
            {
                return clients;
            }
        }

        throw new InvalidOperationException(
            "could not locate the audioClients dictionary in the broadcast delegate closure — update the #365 tests");
    }

    private static async Task<ClientWebSocket> ConnectAudioClientAsync(int port)
    {
        var client = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await client.ConnectAsync(new Uri($"ws://localhost:{port}/audio-ws"), timeout.Token);
        return client;
    }

    private static async Task<string> ReceiveTextAsync(ClientWebSocket client)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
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

    private enum FakeSendMode
    {
        StallForever,
        Fault,
    }

    /// <summary>
    /// An Open socket whose sends either never complete (until the
    /// caller's token cancels them) or fault immediately.
    /// </summary>
    private sealed class FakeWebSocket(FakeSendMode mode) : WebSocket
    {
        private int _sendCalls;
        private WebSocketState _state = WebSocketState.Open;

        public int SendCalls => Volatile.Read(ref _sendCalls);

        public CancellationToken LastToken { get; private set; }

        public override WebSocketCloseStatus? CloseStatus => null;

        public override string? CloseStatusDescription => null;

        public override WebSocketState State => _state;

        public override string? SubProtocol => null;

        public override void Abort() => _state = WebSocketState.Aborted;

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override void Dispose() => _state = WebSocketState.Closed;

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ContinueWith(
                _ => new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _sendCalls);
            LastToken = cancellationToken;
            return mode == FakeSendMode.StallForever
                ? Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)
                : Task.FromException(new InvalidOperationException("fake broadcast send fault"));
        }
    }

    /// <summary>Profile seam pinned to a temp dir so sounds land in <c>&lt;dir&gt;/sounds</c>.</summary>
    private sealed class StubProfileService365(string profileDir) : IProfileService
    {
        public string? GetCurrentProfileName() => "test";
        public string GetProfileDataPath(string profileName) => profileDir;
        public string GetProfileCredentialsPath(string profileName) => profileDir;

        public Task<Profile> GetCurrentProfileAsync() => throw new NotImplementedException();
        public Task<IEnumerable<Profile>> GetProfilesAsync() => throw new NotImplementedException();
        public Task<Profile> CreateProfileAsync(string name, string? displayName = null, string? pinCode = null) => throw new NotImplementedException();
        public Task SwitchProfileAsync(string name, string? pinCode = null) => throw new NotImplementedException();
        public Task DeleteProfileAsync(string profileName) => throw new NotImplementedException();
        public Task<bool> ValidatePinAsync(string profileName, string pinCode) => throw new NotImplementedException();
        public Task UpdateProfilePinAsync(string profileName, string? currentPin, string? newPin) => throw new NotImplementedException();
        public Task UpdateProfileAsync(Profile profile) => throw new NotImplementedException();
        public Task<string> ExportProfileAsync(string profileName, string destinationPath) => throw new NotImplementedException();
        public Task<Profile> ImportProfileAsync(string zipPath) => throw new NotImplementedException();
    }

    private sealed class CapturingLogger365<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public IReadOnlyCollection<(LogLevel Level, string Message, Exception? Exception)> Entries
            => _entries.ToArray();

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _entries.Enqueue((logLevel, formatter(state, exception), exception));

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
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
                    "VyralBot/src/VyralBot.Api/Services/WebServerService.cs");
                if (File.Exists(candidate))
                    return dir.FullName;

                dir = dir.Parent;
            }
        }

        return null;
    }
}
