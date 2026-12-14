using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Models;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Profiles;
using VyralBot.Integrations.Twitch;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #208 — held follow-ups from the #190/#107 single-flight review:
///
/// 1. <b>Token capture before Task.Run.</b> The reconnect/refresh wrappers
///    must not read <c>reconnectCts.Token</c> inside the dispatched
///    <c>Task.Run</c> lambda: between dispatch and the pool thread running
///    the lambda, <c>Dispose</c> (or a replace) can cancel AND dispose the
///    source, so the deferred <c>.Token</c> read races it and throws
///    <see cref="ObjectDisposedException"/> on a discarded task instead of
///    observing a clean cancellation. The token must be captured
///    synchronously, before the source is published/dispatched, and the
///    loop must run on the captured token. Pinned by a source-order test
///    plus a dispose-immediately-after-disconnect behavioural test.
///
/// 2. <b>Auth-failure intentional-disconnect early-out.</b>
///    <c>OnDisconnected</c> early-outs when the disconnect is intentional,
///    but <c>OnAuthenticationFailed</c> must do the same: an auth failure
///    arriving after the user disconnected (or during teardown) must not
///    start a refresh loop that resurrects the client — no reconnect
///    storm against a socket the streamer deliberately closed. The #107
///    single-flight guard is preserved for the non-intentional paths.
///
/// 3. AppDocs mirror is docs-only (see the PR description).
/// </summary>
public class TwitchReconnectFollowUps208Tests
{
    // ------------------------------------------------------------------
    // Fakes / helpers (mirrors TwitchReconnectSingleFlightTests)
    // ------------------------------------------------------------------

    private sealed class NoOpBus208 : IEventBus
    {
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
            => Task.CompletedTask;

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
            => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }
        public int SubscriptionCount => 0;
    }

    private sealed class StubProfileService208 : IProfileService
    {
        public string? GetCurrentProfileName() => "default";
        public Task<Profile> GetCurrentProfileAsync() => throw new NotImplementedException();
        public Task<IEnumerable<Profile>> GetProfilesAsync() => throw new NotImplementedException();
        public Task<Profile> CreateProfileAsync(string name, string? displayName = null, string? pinCode = null) => throw new NotImplementedException();
        public Task SwitchProfileAsync(string name, string? pinCode = null) => throw new NotImplementedException();
        public Task DeleteProfileAsync(string name) => throw new NotImplementedException();
        public string GetProfileDataPath(string profileName) => throw new NotImplementedException();
        public string GetProfileCredentialsPath(string profileName) => throw new NotImplementedException();
        public Task<bool> ValidatePinAsync(string profileName, string pinCode) => throw new NotImplementedException();
        public Task UpdateProfilePinAsync(string profileName, string? currentPin, string? newPin) => throw new NotImplementedException();
        public Task UpdateProfileAsync(Profile profile) => throw new NotImplementedException();
        public Task<string> ExportProfileAsync(string profileName, string destinationPath) => throw new NotImplementedException();
        public Task<Profile> ImportProfileAsync(string zipPath) => throw new NotImplementedException();
    }

    private sealed class CapturingLogger208<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public int CountContaining(string text)
            => _messages.Count(m => m.Contains(text, StringComparison.Ordinal));

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _messages.Enqueue(formatter(state, exception));

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }

    private static TwitchService CreateService(CapturingLogger208<TwitchService> logger)
    {
        var oauth = new TwitchOAuthService(
            NullLogger<TwitchOAuthService>.Instance,
            new Wave2TestDataService(),
            new StubProfileService208());
        var service = new TwitchService(
            logger,
            NullLoggerFactory.Instance,
            new NoOpBus208(),
            oauth);

        SetField(service, "_botUsername", "bot");
        SetField(service, "_accessToken", "access-token");
        SetField(service, "_refreshToken", "refresh-token");
        SetField(service, "_channel", "somechannel");
        SetField(service, "_intentionalDisconnect", false);
        return service;
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = typeof(TwitchService).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"TwitchService.{name} moved — update the #208 tests");
        field.SetValue(target, value);
    }

    private static CancellationTokenSource? GetCts(TwitchService service)
    {
        var field = typeof(TwitchService).GetField("_reconnectCts", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("TwitchService._reconnectCts moved — update the #208 tests");
        return (CancellationTokenSource?)field.GetValue(service);
    }

    private static bool IsDisposed(CancellationTokenSource cts)
    {
        try
        {
            _ = cts.Token;
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    private static void InvokeDisconnected(TwitchService service)
    {
        var method = typeof(TwitchService).GetMethod(
                "OnDisconnected", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("OnDisconnected moved — update the #208 tests");
        method.Invoke(service, new object?[] { null, EventArgs.Empty });
    }

    private static void InvokeAuthenticationFailed(TwitchService service)
    {
        var method = typeof(TwitchService).GetMethod(
                "OnAuthenticationFailed", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("OnAuthenticationFailed moved — update the #208 tests");
        method.Invoke(service, new object?[] { null, EventArgs.Empty });
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, "VyralBot/src/VyralBot.Integrations/Twitch/TwitchService.cs");
                if (File.Exists(candidate))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        return null;
    }

    // ------------------------------------------------------------------
    // #208.1 — token captured before dispatch, never re-read inside the
    // Task.Run lambda (source pin: the deferred read is the race).
    // ------------------------------------------------------------------

    [Fact]
    public void ReconnectToken_IsNeverReadInsideTaskRunLambda_SourcePin()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root (VyralBot/src) from " + AppContext.BaseDirectory);
        var source = File.ReadAllText(
            Path.Combine(root, "VyralBot/src/VyralBot.Integrations/Twitch/TwitchService.cs"));

        // The pre-fix wrappers dispatched Task.Run(async () =>
        // ReconnectAsync(reconnectCts.Token)) — reading .Token on the pool
        // thread, where Dispose may already have disposed the source.
        // After the fix the token is captured synchronously before
        // dispatch/publish and the lambdas run on the captured token, so
        // "reconnectCts.Token" must not appear anywhere.
        Assert.DoesNotContain("reconnectCts.Token", source);

        // The capture itself must happen before the source is published
        // into _reconnectCts: only then can no racing Dispose/replace
        // dispose the source before its token is copied.
        var captureIndex = source.IndexOf("cts.Token", StringComparison.Ordinal);
        var publishIndex = source.IndexOf("Interlocked.Exchange(ref _reconnectCts, cts)", StringComparison.Ordinal);
        Assert.True(captureIndex >= 0,
            "No token capture from the freshly created reconnect CTS found — the loop token must be captured before publish/dispatch (#208).");
        Assert.True(publishIndex > captureIndex,
            "The reconnect token is captured after the CTS is published into _reconnectCts — a racing Dispose can still dispose the source first (#208).");
    }

    // ------------------------------------------------------------------
    // #208.1 — behavioural pin: dispose immediately after disconnect.
    // The dispatched loop must observe the captured (cancelled) token and
    // wind down promptly: Dispose never hangs, the token is cancelled,
    // the source disposed, and no further reconnect attempts are logged
    // once the loop has settled. (Whether the pool thread manages to log
    // its first attempt line before cancellation lands is scheduling
    // noise — the deterministic pin for the capture-before-dispatch race
    // itself is the source-order test above; the pre-fix deferred
    // .Token read faults the discarded task with ObjectDisposedException
    // in exactly this window instead of observing cancellation.)
    // ------------------------------------------------------------------

    [Fact]
    public async Task DisposeImmediatelyAfterDisconnect_CancelsCapturedTokenAndLoopSettles()
    {
        var logger = new CapturingLogger208<TwitchService>();
        var service = CreateService(logger);

        InvokeDisconnected(service);
        var cts = GetCts(service);
        Assert.NotNull(cts);
        // Capture the token struct synchronously, as the fixed wrappers
        // do, before disposing — reading it after Dispose would throw.
        var token = cts!.Token;

        // Dispose on this thread with no delay/yield for the pool thread
        // to start the loop first.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        service.Dispose();
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5),
            "Dispose hung (>5s) when called immediately after a disconnect (#208).");

        Assert.True(token.IsCancellationRequested,
            "The captured reconnect token was not cancelled by Dispose (#208).");
        Assert.True(IsDisposed(cts),
            "Dispose did not dispose the reconnect CTS (#208).");

        // Once settled, the loop must be gone: no growing attempt count,
        // no resurrected client, single-flight field cleared.
        await Task.Delay(400);
        var settledAttempts = logger.CountContaining("Reconnection attempt");
        await Task.Delay(400);
        Assert.Equal(settledAttempts, logger.CountContaining("Reconnection attempt"));
        Assert.Null(GetCts(service));
    }

    // ------------------------------------------------------------------
    // #208.2 — auth failure after an intentional disconnect must not
    // start a refresh loop (no resurrecting a deliberately closed chat).
    // ------------------------------------------------------------------

    [Fact]
    public async Task OnAuthenticationFailed_WhenIntentionalDisconnect_DoesNotStartRefreshLoop()
    {
        var logger = new CapturingLogger208<TwitchService>();
        var service = CreateService(logger);
        try
        {
            SetField(service, "_intentionalDisconnect", true);
            InvokeAuthenticationFailed(service);

            // Give any (incorrectly) started refresh loop time to log.
            await Task.Delay(500);

            Assert.Equal(0, logger.CountContaining("Refreshing Twitch access token"));
            Assert.Null(GetCts(service));
        }
        finally
        {
            service.Dispose();
        }
    }

    [Fact]
    public async Task OnAuthenticationFailed_AfterDisconnectAsync_DoesNotStartRefreshLoop()
    {
        var logger = new CapturingLogger208<TwitchService>();
        var service = CreateService(logger);
        try
        {
            await service.DisconnectAsync();
            InvokeAuthenticationFailed(service);

            await Task.Delay(500);

            Assert.Equal(0, logger.CountContaining("Refreshing Twitch access token"));
            Assert.Null(GetCts(service));
        }
        finally
        {
            service.Dispose();
        }
    }
}
