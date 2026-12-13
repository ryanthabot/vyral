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
/// Issue #303 — the in-loop window left after the entry fixes (#208/#235/#248).
/// <c>OnAuthenticationFailed</c> early-outs on
/// <c>_intentionalDisconnect</c>/<c>_disposed</c> and
/// <c>TryBeginReconnectLoop</c> rechecks both after publishing the fresh
/// source, but the loops' last token checks sit BEFORE teardown:
/// <c>RefreshAndReconnectAsync</c> checks at entry and after the token
/// refresh, then tears down the old client, creates the new one and awaits
/// <c>ConnectAsync</c> (which takes no token) with no further
/// token/<c>_intentionalDisconnect</c>/<c>_disposed</c> check before or
/// after the connect. <c>ReconnectAsync</c> has the same shape per attempt,
/// and its delay's <see cref="OperationCanceledException"/> falls into the
/// generic attempt-failure catch instead of being treated as cancellation.
/// A DISCONNECT (or Dispose) landing after the last check — during teardown
/// or during the <c>ConnectAsync</c> await — therefore still ends with a
/// connected, JOINed client: the deliberate disconnect is resurrected.
///
/// Contract under test:
///  - both loops recheck cancellation/intentional-disconnect/disposed
///    immediately before <c>ConnectAsync</c>;
///  - both loops recheck again after <c>ConnectAsync</c> completes and, if
///    cancellation landed during the connect, tear down the new client and
///    skip the success path;
///  - an <see cref="OperationCanceledException"/> from the reconnect delay
///    is treated as cancellation, not a generic attempt failure.
///
/// The loops construct the concrete <c>LightweightTwitchIrc</c> directly
/// and its <c>ConnectAsync</c> performs a real wss connect with no token,
/// so the before/after-connect windows cannot be staged behaviourally
/// without network access or a new seam — they are pinned by deterministic
/// source order here (the #208 precedent), paired with a behavioural test
/// for the delay-cancellation symptom, which needs no network because a
/// cancelled delay never reaches the connect.
/// </summary>
public class TwitchReconnectInLoop303Tests
{
    // ------------------------------------------------------------------
    // Fakes / helpers (mirrors TwitchReconnectIntentional235Tests)
    // ------------------------------------------------------------------

    private sealed class NoOpBus303 : IEventBus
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

    private sealed class StubProfileService303 : IProfileService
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

    private sealed class CapturingLogger303<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public int CountContaining(string text)
            => _messages.Count(m => m.Contains(text, StringComparison.Ordinal));

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _messages.Enqueue(formatter(state, exception));

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }

    private static TwitchService CreateService(CapturingLogger303<TwitchService> logger)
    {
        var oauth = new TwitchOAuthService(
            NullLogger<TwitchOAuthService>.Instance,
            new Wave2TestDataService(),
            new StubProfileService303());
        var service = new TwitchService(
            logger,
            NullLoggerFactory.Instance,
            new NoOpBus303(),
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
            ?? throw new InvalidOperationException($"TwitchService.{name} moved — update the #303 tests");
        field.SetValue(target, value);
    }

    private static string ReadTwitchServiceSource()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, "VyralBot/src/VyralBot.Integrations/Twitch/TwitchService.cs");
                if (File.Exists(candidate))
                {
                    return File.ReadAllText(candidate);
                }

                dir = dir.Parent;
            }
        }

        throw new InvalidOperationException(
            "Could not locate VyralBot/src/VyralBot.Integrations/Twitch/TwitchService.cs from " + AppContext.BaseDirectory);
    }

    private static string ExtractMethodBody(string source, string signature, string nextSignature, string loopName)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0,
            $"{loopName} not found in TwitchService.cs — the loop shape changed; update the #303 tests.");
        var end = source.IndexOf(nextSignature, start, StringComparison.Ordinal);
        Assert.True(end > start,
            $"No following method found after {loopName} in TwitchService.cs — the loop shape changed; update the #303 tests.");
        return source[start..end];
    }

    private static readonly string[] GuardMarkers =
    {
        "IsCancellationRequested",
        "_intentionalDisconnect",
        "_disposed",
    };

    private static bool GuardOccursBetween(string body, int fromExclusive, int toExclusive)
    {
        if (fromExclusive < 0 || toExclusive <= fromExclusive)
        {
            return false;
        }

        var window = body.Substring(fromExclusive + 1, toExclusive - fromExclusive - 1);
        return GuardMarkers.Any(marker => window.Contains(marker, StringComparison.Ordinal));
    }

    private static void AssertInLoopRechecks(string body, string loopName)
    {
        var createIndex = body.IndexOf("_client = new LightweightTwitchIrc", StringComparison.Ordinal);
        Assert.True(createIndex >= 0,
            $"{loopName} no longer creates its replacement client inline — update the #303 source pin.");

        var connectIndex = body.IndexOf("_client.ConnectAsync(_botUsername!", StringComparison.Ordinal);
        Assert.True(connectIndex > createIndex,
            $"{loopName} no longer awaits _client.ConnectAsync after creating the replacement client — update the #303 source pin.");

        var successIndex = body.IndexOf("Successfully reconnected to Twitch", connectIndex, StringComparison.Ordinal);
        Assert.True(successIndex > connectIndex,
            $"{loopName} success log not found after its ConnectAsync — update the #303 source pin.");

        // Before-connect recheck: a disconnect/Dispose landing during the
        // teardown between the loop's last existing check and the connect
        // must be observed before a new socket is opened.
        Assert.True(GuardOccursBetween(body, createIndex, connectIndex),
            $"{loopName} has no cancellation/_intentionalDisconnect/_disposed recheck between creating the new client and ConnectAsync — " +
            "a disconnect landing during teardown still resurrects the client (#303).");

        // After-connect recheck: cancellation landing during the token-less
        // ConnectAsync await must be observed before the success path.
        Assert.True(GuardOccursBetween(body, connectIndex, successIndex),
            $"{loopName} has no cancellation/_intentionalDisconnect/_disposed recheck between ConnectAsync and its success log — " +
            "a disconnect landing during the connect still ends JOINed (#303).");

        // The after-connect guard must tear the just-connected client down,
        // not merely log and keep it. (The old client's teardown Dispose()
        // sits before the connect, so any Dispose()/Disconnect() in this
        // window is the replacement client's.)
        var afterConnectWindow = body.Substring(connectIndex, successIndex - connectIndex);
        Assert.True(
            afterConnectWindow.Contains("Dispose()", StringComparison.Ordinal) ||
            afterConnectWindow.Contains("Disconnect()", StringComparison.Ordinal),
            $"{loopName} does not dispose/disconnect the new client between ConnectAsync and its success log — " +
            "a disconnect landing during the connect would leave the resurrected client connected (#303).");
    }

    // ------------------------------------------------------------------
    // #303 — RefreshAndReconnectAsync: rechecks around ConnectAsync.
    // ------------------------------------------------------------------

    [Fact]
    public void RefreshAndReconnectAsync_RechecksCancellationAroundConnect_SourcePin()
    {
        var source = ReadTwitchServiceSource();
        var body = ExtractMethodBody(
            source,
            "private async Task RefreshAndReconnectAsync",
            "private void OnDisconnected",
            "RefreshAndReconnectAsync");

        AssertInLoopRechecks(body, "RefreshAndReconnectAsync");
    }

    // ------------------------------------------------------------------
    // #303 — ReconnectAsync: rechecks around ConnectAsync.
    // ------------------------------------------------------------------

    [Fact]
    public void ReconnectAsync_RechecksCancellationAroundConnect_SourcePin()
    {
        var source = ReadTwitchServiceSource();
        var body = ExtractMethodBody(
            source,
            "private async Task ReconnectAsync",
            "private async Task SafePublishAsync",
            "ReconnectAsync");

        AssertInLoopRechecks(body, "ReconnectAsync");
    }

    // ------------------------------------------------------------------
    // #303 — ReconnectAsync delay cancellation is cancellation, not a
    // generic attempt failure. Behavioural: the loop is parked in its
    // first 5s Task.Delay when the token is cancelled (the attempt log is
    // written before the delay), so no network is ever touched.
    // ------------------------------------------------------------------

    [Fact]
    public async Task ReconnectAsync_CancelledDuringDelay_IsCancellationNotAttemptFailure()
    {
        var logger = new CapturingLogger303<TwitchService>();
        var service = CreateService(logger);
        using var cts = new CancellationTokenSource();
        try
        {
            var method = typeof(TwitchService).GetMethod(
                    "ReconnectAsync", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException("ReconnectAsync moved — update the #303 tests");

            var loopTask = (Task)method.Invoke(service, new object[] { cts.Token })!;

            // Wait until the loop is inside its first backoff delay
            // (the attempt line is logged immediately before Task.Delay).
            var waited = TimeSpan.Zero;
            while (logger.CountContaining("Reconnection attempt") == 0 && waited < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(50);
                waited += TimeSpan.FromMilliseconds(50);
            }

            Assert.True(logger.CountContaining("Reconnection attempt") > 0,
                "ReconnectAsync never logged its first attempt — the loop shape changed; update the #303 tests.");

            cts.Cancel();

            var completed = await Task.WhenAny(loopTask, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(loopTask, completed);
            await loopTask; // surface any fault instead of swallowing it

            Assert.Equal(0, logger.CountContaining("Reconnection attempt 1 failed"));
            Assert.Equal(0, logger.CountContaining("Failed to reconnect to Twitch after"));
            Assert.Equal(0, logger.CountContaining("Successfully reconnected to Twitch"));
        }
        finally
        {
            service.Dispose();
        }
    }
}
