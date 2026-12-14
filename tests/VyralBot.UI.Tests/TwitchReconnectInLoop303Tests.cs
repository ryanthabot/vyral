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
/// Issue #323 follow-ups from the #321 review:
///  - the source pins assert the FULL guard block (all three recheck
///    terms in one condition, plus the teardown
///    <c>ReferenceEquals(_client, cancelledClient)</c> path) in BOTH
///    windows of BOTH loops — mutation-verified: removing any guard
///    term or teardown line, from either window, fails a pin (the old
///    any-marker fragment checks passed with <c>|| _disposed</c> removed);
///  - a final (5th) reconnect attempt cancelled by an intentional
///    disconnect/dispose logs a cancelled outcome via
///    <c>LogReconnectOutcome</c>, never "failed after 5 attempts".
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

    // The FULL guard condition, all three terms in one `if` (#323): the
    // #303 any-marker fragment checks passed a mutation that deleted a
    // single term (e.g. `|| _disposed`) from one guard, so the pins now
    // assert this exact condition twice per loop (before AND after the
    // token-less ConnectAsync) plus the whole teardown path.
    private const string FullGuardCondition =
        "if (cancellationToken.IsCancellationRequested || _intentionalDisconnect || _disposed)";

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    /// <summary>
    /// Asserts one complete #303 guard block in <paramref name="window"/>:
    /// the full three-term condition, the cancelled-client teardown
    /// (unsubscribe all four handlers, dispose, and null-swap only under
    /// <c>ReferenceEquals(_client, cancelledClient)</c>), in order, ending
    /// with the loop's exit (<paramref name="exitKeyword"/>).
    /// </summary>
    private static void AssertGuardBlock(string window, string loopName, string phase, string exitKeyword)
    {
        var guardIndex = window.IndexOf(FullGuardCondition, StringComparison.Ordinal);
        Assert.True(guardIndex >= 0,
            $"{loopName} {phase} guard is not the FULL cancellation/_intentionalDisconnect/_disposed condition " +
            $"\"{FullGuardCondition}\" — a removed term silently reopens the resurrection window (#303/#323).");

        Assert.Contains("var cancelledClient = _client;", window);
        Assert.Contains("cancelledClient.Connected -= OnConnected;", window);
        Assert.Contains("cancelledClient.MessageReceived -= OnMessageReceived;", window);
        Assert.Contains("cancelledClient.Disconnected -= OnDisconnected;", window);
        Assert.Contains("cancelledClient.AuthenticationFailed -= OnAuthenticationFailed;", window);

        var disposeIndex = window.IndexOf("cancelledClient.Dispose();", StringComparison.Ordinal);
        Assert.True(disposeIndex > guardIndex,
            $"{loopName} {phase} guard does not dispose the replacement client — " +
            "a disconnect landing in this window would leave it connected (#303/#323).");

        var referenceEqualsIndex = window.IndexOf("if (ReferenceEquals(_client, cancelledClient))", StringComparison.Ordinal);
        Assert.True(referenceEqualsIndex > disposeIndex,
            $"{loopName} {phase} guard does not null _client under ReferenceEquals(_client, cancelledClient) " +
            "after disposing the replacement — a successor client could be clobbered or the dead one kept (#303/#323).");

        Assert.True(window.IndexOf("_client = null;", referenceEqualsIndex, StringComparison.Ordinal) > referenceEqualsIndex,
            $"{loopName} {phase} guard does not set _client = null inside the ReferenceEquals check (#303/#323).");

        Assert.Contains($"{exitKeyword};", window[guardIndex..]);
    }

    private static void AssertInLoopRechecks(string body, string loopName, string exitKeyword)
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

        // Full-block counts (#323): exactly two full guards and two
        // teardown ReferenceEquals paths per loop. Removing any guard
        // term, either guard, or any teardown line fails here.
        Assert.Equal(2, CountOccurrences(body, FullGuardCondition));
        Assert.Equal(2, CountOccurrences(body, "cancelledClient.Dispose();"));
        Assert.Equal(2, CountOccurrences(body, "if (ReferenceEquals(_client, cancelledClient))"));
        Assert.Equal(2, CountOccurrences(body, "_client = null;"));

        // Before-connect guard block: a disconnect/Dispose landing during
        // the teardown between the loop's last existing check and the
        // connect must be observed — and the never-connected replacement
        // torn down — before a new socket is opened.
        var beforeConnectWindow = body.Substring(createIndex, connectIndex - createIndex);
        AssertGuardBlock(beforeConnectWindow, loopName, "before-connect", exitKeyword);

        // After-connect guard block: cancellation landing during the
        // token-less ConnectAsync await must be observed — and the
        // just-connected replacement torn down — before the success path.
        var afterConnectWindow = body.Substring(connectIndex, successIndex - connectIndex);
        AssertGuardBlock(afterConnectWindow, loopName, "after-connect", exitKeyword);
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

        AssertInLoopRechecks(body, "RefreshAndReconnectAsync", "return");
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

        AssertInLoopRechecks(body, "ReconnectAsync", "break");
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

    // ------------------------------------------------------------------
    // #323 — terminal outcome: a final (5th) attempt cancelled by an
    // intentional disconnect/dispose must NOT log "failed after
    // 5 attempts" (cancellation is not failure); it logs the cancelled
    // outcome instead. Reaching attempt 5 behaviourally would need the
    // real 5+10+15+20s backoff delays plus network connects, so the
    // outcome decision is exercised directly at (5, 5) — the exact
    // state a cancelled 5th attempt reaches the tail in — paired with
    // the source pin below proving the loop tail routes the full
    // token/_intentionalDisconnect/_disposed recheck into it, and the
    // behavioural delay-cancel test above proving the live loop takes
    // the cancellation exits into that tail.
    // ------------------------------------------------------------------

    private static void InvokeLogReconnectOutcome(
        TwitchService service, int retryCount, int maxRetries, bool cancelled)
    {
        var method = typeof(TwitchService).GetMethod(
                "LogReconnectOutcome", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("LogReconnectOutcome moved — update the #323 tests");
        method.Invoke(service, new object[] { retryCount, maxRetries, cancelled });
    }

    [Fact]
    public void LogReconnectOutcome_CancelledOnFinalAttempt_LogsCancelledNotFailure()
    {
        var logger = new CapturingLogger303<TwitchService>();
        var service = CreateService(logger);
        try
        {
            // Cancel during the 5th attempt reaches the tail as (5, 5, cancelled).
            InvokeLogReconnectOutcome(service, retryCount: 5, maxRetries: 5, cancelled: true);

            Assert.Equal(0, logger.CountContaining("Failed to reconnect to Twitch after"));
            Assert.Equal(1, logger.CountContaining("not reporting reconnect failure"));
        }
        finally
        {
            service.Dispose();
        }
    }

    [Fact]
    public void LogReconnectOutcome_GenuineFailureOnFinalAttempt_LogsFailureNotCancelled()
    {
        var logger = new CapturingLogger303<TwitchService>();
        var service = CreateService(logger);
        try
        {
            InvokeLogReconnectOutcome(service, retryCount: 5, maxRetries: 5, cancelled: false);

            Assert.Equal(1, logger.CountContaining("Failed to reconnect to Twitch after"));
            Assert.Equal(0, logger.CountContaining("not reporting reconnect failure"));
        }
        finally
        {
            service.Dispose();
        }
    }

    [Fact]
    public void LogReconnectOutcome_CancelledBeforeFinalAttempt_NoOutcomeLog()
    {
        var logger = new CapturingLogger303<TwitchService>();
        var service = CreateService(logger);
        try
        {
            // Early cancellation already logged at its exit path (#303);
            // the tail must not add a failure or outcome line.
            InvokeLogReconnectOutcome(service, retryCount: 1, maxRetries: 5, cancelled: true);

            Assert.Equal(0, logger.CountContaining("Failed to reconnect to Twitch after"));
            Assert.Equal(0, logger.CountContaining("not reporting reconnect failure"));
        }
        finally
        {
            service.Dispose();
        }
    }

    [Fact]
    public void ReconnectAsync_Tail_RoutesCancelledFinalAttemptToSuppressedOutcome_SourcePin()
    {
        var source = ReadTwitchServiceSource();
        var body = ExtractMethodBody(
            source,
            "private async Task ReconnectAsync",
            "private void LogReconnectOutcome",
            "ReconnectAsync");

        // Tail (from the generic attempt-failure catch) must route the
        // FULL token/_intentionalDisconnect/_disposed recheck into the
        // outcome logger, and must not itself contain the failure log —
        // that log lives only in the helper's non-cancelled branch.
        var catchIndex = body.LastIndexOf("catch (Exception ex)", StringComparison.Ordinal);
        Assert.True(catchIndex >= 0, "ReconnectAsync generic catch not found — update the #323 tests.");
        var tail = body[catchIndex..];

        Assert.Contains("LogReconnectOutcome(retryCount, maxRetries", tail);
        Assert.Contains("cancellationToken.IsCancellationRequested || _intentionalDisconnect || _disposed", tail);
        Assert.DoesNotContain("Failed to reconnect to Twitch after", tail);

        var helper = ExtractMethodBody(
            source,
            "private void LogReconnectOutcome",
            "private async Task SafePublishAsync",
            "LogReconnectOutcome");
        var cancelledIndex = helper.IndexOf("if (cancelled)", StringComparison.Ordinal);
        var failureIndex = helper.IndexOf("Failed to reconnect to Twitch after", StringComparison.Ordinal);
        Assert.True(cancelledIndex >= 0 && failureIndex > cancelledIndex,
            "LogReconnectOutcome must branch on cancelled BEFORE the failure log — " +
            "a cancelled final attempt must never reach the failure error (#323).");
        Assert.Contains("not reporting reconnect failure", helper);
    }
}
