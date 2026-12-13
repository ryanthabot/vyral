using System.Collections.Concurrent;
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
/// Issue #235 — held follow-up from the #231 review. Between the
/// intentional-disconnect early-out in <c>OnDisconnected</c> /
/// <c>OnAuthenticationFailed</c> and <c>TryBeginReconnectLoop</c> claiming
/// the single-flight slot, a concurrent intentional disconnect can land.
/// <c>TryBeginReconnectLoop</c> re-checked <c>_disposed</c> after claiming
/// the slot (#107) but NOT <c>_intentionalDisconnect</c>, so the loop
/// started despite the deliberate disconnect — and if the disconnect's
/// <c>CancelReconnectLoop</c> ran before the fresh source was published,
/// nobody cancelled the loop token at all.
///
/// Contract under test: <c>TryBeginReconnectLoop</c> rechecks
/// <c>_intentionalDisconnect</c> after claiming the slot; when set it
/// cancels the fresh source, releases the slot, and returns <c>null</c>
/// so no loop is dispatched. The #208 capture-before-publish order and
/// the #107 single-flight semantics are preserved.
///
/// Gating: the previous <c>_reconnectCts</c> is seeded with a cancellation
/// callback that parks the <c>TryBeginReconnectLoop</c> thread inside
/// <c>previous.Cancel()</c> — after the slot claim and the fresh-source
/// publish, before the post-claim recheck/return. The test thread then
/// lands the intentional disconnect in exactly that window, releases the
/// gate, and asserts no reconnect/refresh loop was dispatched.
/// </summary>
public class TwitchReconnectIntentional235Tests
{
    // ------------------------------------------------------------------
    // Fakes / helpers (mirrors TwitchReconnectFollowUps208Tests)
    // ------------------------------------------------------------------

    private sealed class NoOpBus235 : IEventBus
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

    private sealed class StubProfileService235 : IProfileService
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

    private sealed class CapturingLogger235<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public int CountContaining(string text)
            => _messages.Count(m => m.Contains(text, StringComparison.Ordinal));

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _messages.Enqueue(formatter(state, exception));

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }

    private static TwitchService CreateService(CapturingLogger235<TwitchService> logger)
    {
        var oauth = new TwitchOAuthService(
            NullLogger<TwitchOAuthService>.Instance,
            new Wave2TestDataService(),
            new StubProfileService235());
        var service = new TwitchService(
            logger,
            NullLoggerFactory.Instance,
            new NoOpBus235(),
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
            ?? throw new InvalidOperationException($"TwitchService.{name} moved — update the #235 tests");
        field.SetValue(target, value);
    }

    private static CancellationTokenSource? GetCts(TwitchService service)
    {
        var field = typeof(TwitchService).GetField("_reconnectCts", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("TwitchService._reconnectCts moved — update the #235 tests");
        return (CancellationTokenSource?)field.GetValue(service);
    }

    private static int GetLoopRunning(TwitchService service)
    {
        var field = typeof(TwitchService).GetField("_reconnectLoopRunning", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("TwitchService._reconnectLoopRunning moved — update the #235 tests");
        return (int)field.GetValue(service)!;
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
            ?? throw new InvalidOperationException("OnDisconnected moved — update the #235 tests");
        method.Invoke(service, new object?[] { null, EventArgs.Empty });
    }

    private static void InvokeAuthenticationFailed(TwitchService service)
    {
        var method = typeof(TwitchService).GetMethod(
                "OnAuthenticationFailed", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("OnAuthenticationFailed moved — update the #235 tests");
        method.Invoke(service, new object?[] { null, EventArgs.Empty });
    }

    /// <summary>
    /// Seeds a previous reconnect CTS whose cancellation callback parks the
    /// calling thread (inside TryBeginReconnectLoop's previous.Cancel())
    /// until <paramref name="release"/> is set, signalling
    /// <paramref name="entered"/> once parked.
    /// </summary>
    private static CancellationTokenRegistration SeedGatedPrevious(
        TwitchService service,
        ManualResetEventSlim entered,
        ManualResetEventSlim release)
    {
        var previous = new CancellationTokenSource();
        var registration = previous.Token.Register(() =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        });
        SetField(service, "_reconnectCts", previous);
        return registration;
    }

    private static Thread StartCaller(Action invoke, Action<Exception?> onError)
    {
        var thread = new Thread(() =>
        {
            try { invoke(); }
            catch (Exception ex) { onError(ex); }
        })
        { IsBackground = true };
        thread.Start();
        return thread;
    }

    // ------------------------------------------------------------------
    // #235 — intentional disconnect landing inside TryBeginReconnectLoop
    // (after the OnDisconnected early-out, before the loop is dispatched)
    // must not start a reconnect loop.
    // ------------------------------------------------------------------

    [Fact]
    public void OnDisconnected_IntentionalDisconnectRacingLoopStart_NoReconnectLoopRuns()
    {
        var logger = new CapturingLogger235<TwitchService>();
        var service = CreateService(logger);
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var registration = SeedGatedPrevious(service, entered, release);
        Exception? callerError = null;
        try
        {
            var caller = StartCaller(() => InvokeDisconnected(service), ex => callerError = ex);

            // Parked inside TryBeginReconnectLoop: slot claimed, fresh
            // source published, post-claim recheck not yet reached.
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)),
                "TryBeginReconnectLoop never reached the gated previous.Cancel() — the loop-start shape changed; update the #235 tests.");
            var fresh = GetCts(service);
            Assert.NotNull(fresh);
            var freshToken = fresh!.Token; // captured before any dispose, per #208

            // The concurrent intentional disconnect lands in the window.
            SetField(service, "_intentionalDisconnect", true);
            release.Set();

            Assert.True(caller.Join(TimeSpan.FromSeconds(10)),
                "OnDisconnected hung after the gate was released (#235).");
            Assert.Null(callerError);

            Assert.True(freshToken.IsCancellationRequested,
                "The fresh loop CTS was not cancelled when an intentional disconnect raced the loop start (#235).");
            Assert.True(IsDisposed(fresh),
                "The fresh loop CTS was not disposed when an intentional disconnect raced the loop start (#235).");
            Assert.Null(GetCts(service));
            Assert.Equal(0, GetLoopRunning(service));

            // No loop was dispatched: no "attempting" line, no attempt.
            // No settle wait needed (#228/#322): the caller thread has been
            // joined, so OnDisconnected has returned and its dispatch
            // decision is final. "Attempting to reconnect" is logged
            // synchronously on that thread immediately after a successful
            // TryBeginReconnectLoop, before the Task.Run dispatch — so its
            // absence (with the fresh source cancelled/disposed and the
            // slot released above) proves no loop was ever dispatched, and
            // "Reconnection attempt" (only logged inside ReconnectAsync)
            // cannot appear later. Same synchronous-final shape as
            // TwitchReconnectSingleFlightTests (#294).
            Assert.Equal(0, logger.CountContaining("Attempting to reconnect"));
            Assert.Equal(0, logger.CountContaining("Reconnection attempt"));
        }
        finally
        {
            release.Set();
            registration.Dispose();
            service.Dispose();
        }
    }

    [Fact]
    public async Task OnAuthenticationFailed_DisconnectAsyncRacingLoopStart_NoRefreshLoopRuns()
    {
        var logger = new CapturingLogger235<TwitchService>();
        var service = CreateService(logger);
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var registration = SeedGatedPrevious(service, entered, release);
        Exception? callerError = null;
        try
        {
            var caller = StartCaller(() => InvokeAuthenticationFailed(service), ex => callerError = ex);

            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)),
                "TryBeginReconnectLoop never reached the gated previous.Cancel() — the loop-start shape changed; update the #235 tests.");
            var fresh = GetCts(service);
            Assert.NotNull(fresh);
            var freshToken = fresh!.Token;

            // The real disconnect path: sets _intentionalDisconnect and
            // cancels whatever loop source is currently published.
            await service.DisconnectAsync();
            release.Set();

            Assert.True(caller.Join(TimeSpan.FromSeconds(10)),
                "OnAuthenticationFailed hung after the gate was released (#235).");
            Assert.Null(callerError);

            Assert.True(freshToken.IsCancellationRequested,
                "The fresh loop CTS was not cancelled when DisconnectAsync raced the loop start (#235).");
            Assert.True(IsDisposed(fresh),
                "The fresh loop CTS was not disposed when DisconnectAsync raced the loop start (#235).");
            Assert.Null(GetCts(service));
            Assert.Equal(0, GetLoopRunning(service));

            // TryBegin returned null, so the caller took the single-flight
            // early-out instead of dispatching a refresh loop.
            // No settle wait needed (#228/#322): the caller thread has been
            // joined, so OnAuthenticationFailed has returned and the
            // "already in progress" line above is only logged on the
            // begin==null branch — proof, synchronous with the return, that
            // no refresh Task.Run was dispatched. "Refreshing Twitch access
            // token" is only logged at the top of RefreshAndReconnectAsync,
            // which runs solely when dispatched, so it cannot appear later.
            Assert.Equal(1, logger.CountContaining("already in progress - ignoring authentication failure"));
            Assert.Equal(0, logger.CountContaining("Refreshing Twitch access token"));
        }
        finally
        {
            release.Set();
            registration.Dispose();
            service.Dispose();
        }
    }
}
