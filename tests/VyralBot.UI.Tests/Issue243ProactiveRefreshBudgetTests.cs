using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.EventBus;
using VyralBot.Data.Entities;
using VyralBot.Integrations.YouTube;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #243 (follow-up of #170/#232): <c>EnsureTokenFreshAsync</c> used to
/// return true whenever a proactive (expiry-driven) refresh was <i>attempted</i>,
/// regardless of whether it succeeded. <c>FindActiveLiveChatIdAsync</c> treated
/// true as "budget claimed", so a transient proactive failure consumed the
/// round's single refresh budget and blocked the reactive refresh+retry path
/// in <c>QueryBroadcastsForChatIdAsync</c> on the subsequent 401.
/// Budget must be claimed only by a refresh that actually succeeded; a failed
/// proactive refresh leaves the reactive retry available. Persistent
/// rejection must still terminate with bounded calls.
/// </summary>
public class Issue243ProactiveRefreshBudgetTests
{
    private sealed class NoOpBus243 : IEventBus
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

    private sealed class FakeYouTubeHandler243 : HttpMessageHandler
    {
        private int _broadcastCalls;
        private int _tokenCalls;

        public int BroadcastCalls => Volatile.Read(ref _broadcastCalls);
        public int TokenCalls => Volatile.Read(ref _tokenCalls);

        /// <summary>Number of initial token-endpoint calls that fail transiently (throw).</summary>
        public int FailFirstTokenCalls { get; set; }

        /// <summary>When true, every token-endpoint call throws (persistent refresh failure).</summary>
        public bool FailAllTokenCalls { get; set; }

        /// <summary>When true, broadcasts always 401, even with the fresh token.</summary>
        public bool AlwaysRejectBroadcasts { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? string.Empty;

            if (url.Contains("oauth2.googleapis.com/token", StringComparison.Ordinal))
            {
                var call = Interlocked.Increment(ref _tokenCalls);
                if (FailAllTokenCalls || call <= FailFirstTokenCalls)
                {
                    // Transient transport failure: RefreshTokenAsync catches and returns false.
                    throw new HttpRequestException("simulated transient token endpoint failure");
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"access_token\":\"fresh-token\",\"expires_in\":3600}",
                        Encoding.UTF8, "application/json"),
                });
            }

            Interlocked.Increment(ref _broadcastCalls);

            var isFresh = request.Headers.Authorization?.Parameter == "fresh-token";
            if (!AlwaysRejectBroadcasts && isFresh)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"items\":[{\"snippet\":{\"liveChatId\":\"chat-123\"}}]}",
                        Encoding.UTF8, "application/json"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("{\"error\":\"rejected\"}", Encoding.UTF8, "application/json"),
            });
        }
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = typeof(YouTubeChatService).GetField(
                        name, BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? throw new InvalidOperationException($"Field {name} moved — update the #243 tests");
        field.SetValue(target, value);
    }

    private static YouTubeChatService CreateService(FakeYouTubeHandler243 handler)
    {
        var service = new YouTubeChatService(
            NullLogger<YouTubeChatService>.Instance,
            new IntegrationWave8DataService(),
            new NoOpBus243());

        var fakeClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        SetField(service, "_httpClient", fakeClient);

        SetField(service, "_accessToken", "stale-token");
        SetField(service, "_refreshToken", "refresh-token-1");
        // Expiring within 5 minutes => proactive refresh in EnsureTokenFreshAsync.
        SetField(service, "_platform", new Platform
        {
            Name = "YouTube",
            ClientId = "test-client-id",
            ClientSecret = "test-client-secret",
            AccessToken = "stale-token",
            RefreshToken = "refresh-token-1",
            TokenExpiresAt = DateTime.UtcNow.AddMinutes(1),
        });

        return service;
    }

    private static async Task<string?> InvokeFindActiveAsync(YouTubeChatService service)
    {
        var method = typeof(YouTubeChatService).GetMethod(
                         "FindActiveLiveChatIdAsync", BindingFlags.NonPublic | BindingFlags.Instance)
                     ?? throw new InvalidOperationException(
                         "FindActiveLiveChatIdAsync moved — update the #243 tests");

        var parameters = method.GetParameters();
        object?[] args = parameters.Length >= 1
            ? new object?[] { CancellationToken.None }
            : Array.Empty<object?>();

        var task = (Task<string?>)method.Invoke(service, args)!;
        var winner = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)));
        if (winner != task)
        {
            Assert.Fail("FindActiveLiveChatIdAsync did not terminate within 10s.");
        }

        return await task;
    }

    // (1) Core regression: proactive refresh fails transiently (1st token call
    //     throws), the 'active' query then rejects the stale token (401), the
    //     reactive retry refreshes successfully (2nd token call) and discovery
    //     completes with the fresh token.
    //     Calls post-fix: 2 token, 2 broadcast (active 401 + retry 200).
    //     Pre-fix: proactive failure claimed the budget, so no reactive refresh
    //     happened and discovery returned null with 1 token call.
    [Fact]
    public async Task ProactiveRefreshFailsTransiently_ReactiveRetrySucceedsAndDiscoveryCompletes()
    {
        var handler = new FakeYouTubeHandler243 { FailFirstTokenCalls = 1 };
        using var service = CreateService(handler);

        var result = await InvokeFindActiveAsync(service);

        Assert.Equal("chat-123", result);
        Assert.Equal(2, handler.TokenCalls);
        Assert.Equal(2, handler.BroadcastCalls);
    }

    // (2) Persistent broadcast rejection after a SUCCESSFUL proactive refresh:
    //     the successful refresh claims the budget, so neither query performs
    //     a reactive refresh/retry. Terminates within the shared budget.
    //     Calls: 1 token (proactive), 2 broadcast (active + fallback, both 401).
    [Fact]
    public async Task ProactiveRefreshSucceedsButBroadcastsPersistentlyReject_TerminatesWithinBudget()
    {
        var handler = new FakeYouTubeHandler243 { AlwaysRejectBroadcasts = true };
        using var service = CreateService(handler);

        var result = await InvokeFindActiveAsync(service);

        Assert.Null(result);
        Assert.Equal(1, handler.TokenCalls);
        Assert.Equal(2, handler.BroadcastCalls);
    }

    // (3) Persistent refresh failure: proactive + reactive attempts all fail,
    //     broadcasts always 401. Discovery must still terminate with bounded
    //     calls (no unbounded refresh loop). Because only a successful
    //     refresh claims the budget (#243), the round spends one failed
    //     proactive attempt plus one failed reactive attempt per query
    //     (active + fallback) = 3 token calls, and exactly one broadcast
    //     call per query (no retry broadcast when the refresh it depended
    //     on failed).
    [Fact]
    public async Task RefreshPersistentlyFails_DiscoveryTerminatesWithBoundedCalls()
    {
        var handler = new FakeYouTubeHandler243 { FailAllTokenCalls = true };
        using var service = CreateService(handler);

        var result = await InvokeFindActiveAsync(service);

        Assert.Null(result);
        Assert.Equal(3, handler.TokenCalls);
        Assert.Equal(2, handler.BroadcastCalls);
    }

    // (4) Reactive failure is transient too: proactive fails (token call 1),
    //     the 'active' reactive refresh fails (token call 2), then the
    //     fallback query's reactive refresh succeeds (token call 3) and its
    //     retry completes discovery. Failed refreshes do not claim the
    //     budget (#243), so the fallback still gets its one reactive attempt.
    //     Calls: 3 token, 3 broadcast (active 401, fallback 401 + retry 200).
    [Fact]
    public async Task ProactiveAndActiveReactiveFailTransiently_FallbackReactiveSucceeds()
    {
        var handler = new FakeYouTubeHandler243 { FailFirstTokenCalls = 2 };
        using var service = CreateService(handler);

        var result = await InvokeFindActiveAsync(service);

        Assert.Equal("chat-123", result);
        Assert.Equal(3, handler.TokenCalls);
        Assert.Equal(3, handler.BroadcastCalls);
    }
}
