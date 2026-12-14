using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Models;
using VyralBot.Core.Services.EventBus;
using VyralBot.Data.Entities;
using VyralBot.Integrations.YouTube;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #95: <c>QueryBroadcastsForChatIdAsync</c> retried a 401/403 by
/// recursing into itself after a token refresh. The comment said "retry
/// once", but a token that refreshes successfully yet is still rejected
/// (revoked scope, forbidden grant, …) recursed without bound — hanging
/// the connect/poll/disconnect paths that await broadcast discovery and
/// burning Google API quota on every spin.
///
/// These tests pin the bounded behaviour with a fake handler: a single
/// refresh + single retry, then a clean null. The handler carries a
/// circuit breaker (token endpoint starts failing after N broadcast calls)
/// purely so a pre-fix runaway recursion unwinds instead of orphaning a
/// spinning task inside the test host; the pinned attempt counts are what
/// fail pre-fix.
/// </summary>
public class YouTubeBroadcastRetryBoundTests
{
    // ------------------------------------------------------------------
    // Fakes
    // ------------------------------------------------------------------

    private sealed class NoOpBus95 : IEventBus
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

    private sealed class FakeYouTubeHandler : HttpMessageHandler
    {
        private int _broadcastCalls;
        private int _tokenCalls;

        public int BroadcastCalls => Volatile.Read(ref _broadcastCalls);
        public int TokenCalls => Volatile.Read(ref _tokenCalls);

        /// <summary>Status returned for liveBroadcasts calls (until the success call).</summary>
        public HttpStatusCode BroadcastStatus { get; set; } = HttpStatusCode.Unauthorized;

        /// <summary>1-based broadcast call that succeeds with a liveChatId; never by default.</summary>
        public int SucceedOnBroadcastCall { get; set; } = int.MaxValue;

        /// <summary>When true, broadcast calls block until the request token cancels.</summary>
        public bool BlockBroadcastUntilCancelled { get; set; }

        /// <summary>
        /// Test-harness circuit breaker: past this many broadcast calls the
        /// token endpoint fails, so a runaway pre-fix recursion unwinds
        /// (RefreshTokenAsync returns false) instead of spinning forever.
        /// The pinned counts (2 broadcasts / 1 refresh) fail long before it.
        /// </summary>
        private const int CircuitBreaker = 50;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? string.Empty;

            if (url.Contains("oauth2.googleapis.com/token", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _tokenCalls);
                if (Volatile.Read(ref _broadcastCalls) > CircuitBreaker)
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("{\"error\":\"invalid_grant\"}", Encoding.UTF8, "application/json"),
                    };
                }

                // Refresh always succeeds and hands back a fresh token — the
                // persistently-rejected scenario from #95.
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"access_token\":\"fresh-token\",\"expires_in\":3600}",
                        Encoding.UTF8, "application/json"),
                };
            }

            var call = Interlocked.Increment(ref _broadcastCalls);

            if (BlockBroadcastUntilCancelled)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }

            if (call == SucceedOnBroadcastCall)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"items\":[{\"snippet\":{\"liveChatId\":\"chat-123\"}}]}",
                        Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(BroadcastStatus)
            {
                Content = new StringContent("{\"error\":\"rejected\"}", Encoding.UTF8, "application/json"),
            };
        }
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static void SetField(object target, string name, object? value)
    {
        var field = typeof(YouTubeChatService).GetField(
                        name, BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? throw new InvalidOperationException($"Field {name} moved — update the #95 tests");
        field.SetValue(target, value);
    }

    private static YouTubeChatService CreateService(FakeYouTubeHandler handler)
    {
        var service = new YouTubeChatService(
            NullLogger<YouTubeChatService>.Instance,
            new IntegrationWave8DataService(),
            new NoOpBus95());

        // Swap in the fake transport (the service constructs its own
        // 15s-timeout client; tests replace it via reflection, same field
        // the #63 timeout test reads).
        var fakeClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        SetField(service, "_httpClient", fakeClient);

        SetField(service, "_accessToken", "stale-token");
        SetField(service, "_refreshToken", "refresh-token-1");
        SetField(service, "_platform", new Platform
        {
            Name = "YouTube",
            ClientId = "test-client-id",
            ClientSecret = "test-client-secret",
            AccessToken = "stale-token",
            RefreshToken = "refresh-token-1",
            TokenExpiresAt = DateTime.UtcNow.AddHours(1),
        });

        return service;
    }

    /// <summary>
    /// Invokes the private query, passing a CancellationToken when the
    /// signature accepts one (post-fix) so the same test compiles/runs
    /// against the pre-fix signature.
    /// </summary>
    private static async Task<string?> InvokeQueryAsync(
        YouTubeChatService service, CancellationToken cancellationToken = default)
    {
        var method = typeof(YouTubeChatService).GetMethod(
                         "QueryBroadcastsForChatIdAsync", BindingFlags.NonPublic | BindingFlags.Instance)
                     ?? throw new InvalidOperationException(
                         "QueryBroadcastsForChatIdAsync moved — update the #95 tests");

        var parameters = method.GetParameters();
        // #170 added an optional shared per-round refresh-budget parameter;
        // standalone queries pass null (own single-refresh bound).
        object?[] args = parameters.Length >= 3
            ? new object?[] { "active", cancellationToken, null }
            : parameters.Length >= 2
                ? new object?[] { "active", cancellationToken }
                : new object?[] { "active" };

        return await (Task<string?>)method.Invoke(service, args)!;
    }

    private static async Task<string?> InvokeWithTimeoutAsync(
        YouTubeChatService service, FakeYouTubeHandler handler, int timeoutSeconds = 10,
        CancellationToken cancellationToken = default)
    {
        var task = InvokeQueryAsync(service, cancellationToken);
        var winner = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds)));
        if (winner != task)
        {
            Assert.Fail(
                $"QueryBroadcastsForChatIdAsync did not terminate within {timeoutSeconds}s " +
                $"(broadcastCalls={handler.BroadcastCalls}, tokenCalls={handler.TokenCalls}) — " +
                "unbounded 401/403 refresh-retry recursion (#95).");
        }

        return await task;
    }

    // ------------------------------------------------------------------
    // (1) Persistent 401: refresh succeeds, API still rejects
    // ------------------------------------------------------------------

    [Fact]
    public async Task Persistent401_TerminatesAfterSingleRefreshAndRetry()
    {
        var handler = new FakeYouTubeHandler { BroadcastStatus = HttpStatusCode.Unauthorized };
        using var service = CreateService(handler);

        var result = await InvokeWithTimeoutAsync(service, handler);

        Assert.Null(result);
        Assert.Equal(2, handler.BroadcastCalls); // initial + one retry, then clean give-up
        Assert.Equal(1, handler.TokenCalls);      // exactly one refresh
    }

    // ------------------------------------------------------------------
    // (2) Persistent 403: same bound
    // ------------------------------------------------------------------

    [Fact]
    public async Task Persistent403_TerminatesAfterSingleRefreshAndRetry()
    {
        var handler = new FakeYouTubeHandler { BroadcastStatus = HttpStatusCode.Forbidden };
        using var service = CreateService(handler);

        var result = await InvokeWithTimeoutAsync(service, handler);

        Assert.Null(result);
        Assert.Equal(2, handler.BroadcastCalls);
        Assert.Equal(1, handler.TokenCalls);
    }

    // ------------------------------------------------------------------
    // (3) Happy path preserved: 401 -> refresh -> 200 returns the chatId
    // ------------------------------------------------------------------

    [Fact]
    public async Task UnauthorizedThenSuccessAfterRefresh_ReturnsChatId()
    {
        var handler = new FakeYouTubeHandler
        {
            BroadcastStatus = HttpStatusCode.Unauthorized,
            SucceedOnBroadcastCall = 2,
        };
        using var service = CreateService(handler);

        var result = await InvokeWithTimeoutAsync(service, handler);

        Assert.Equal("chat-123", result);
        Assert.Equal(2, handler.BroadcastCalls);
        Assert.Equal(1, handler.TokenCalls);
    }

    // ------------------------------------------------------------------
    // (4) Cancellation: a cancelled token stops the query promptly and
    //     no API call is made.
    // ------------------------------------------------------------------

    [Fact]
    public async Task CancelledToken_ReturnsPromptlyWithoutCallingApi()
    {
        var handler = new FakeYouTubeHandler { BlockBroadcastUntilCancelled = true };
        using var service = CreateService(handler);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await InvokeWithTimeoutAsync(service, handler, timeoutSeconds: 6, cancellationToken: cts.Token);

        Assert.Null(result);
        Assert.Equal(0, handler.BroadcastCalls);
    }
}
