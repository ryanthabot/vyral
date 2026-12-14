using System.Diagnostics;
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
/// Issue #170 (follow-up of #95): <c>FindActiveLiveChatIdAsync</c> runs
/// <c>QueryBroadcastsForChatIdAsync</c> twice per discovery round
/// (broadcastStatus='active', then the all-broadcasts fallback), and each
/// query carried its own retry-once-after-refresh budget. With a
/// persistently rejected token one round therefore cost 2 token refreshes
/// + 4 API queries instead of the single-refresh intent.
///
/// These tests pin the shared per-round budget: at most one
/// RefreshTokenAsync per round; the second query still runs (with the
/// possibly-refreshed token) but does not refresh again. Also covers the
/// missing mid-flight cancellation case for discovery.
/// </summary>
public class YouTubeBroadcastSharedRefreshBudgetTests
{
    private sealed class NoOpBus170 : IEventBus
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

    private sealed class FakeYouTubeHandler170 : HttpMessageHandler
    {
        private int _broadcastCalls;
        private int _tokenCalls;

        public int BroadcastCalls => Volatile.Read(ref _broadcastCalls);
        public int TokenCalls => Volatile.Read(ref _tokenCalls);

        public HttpStatusCode BroadcastStatus { get; set; } = HttpStatusCode.Unauthorized;
        public int SucceedOnBroadcastCall { get; set; } = int.MaxValue;
        public bool BlockBroadcastUntilCancelled { get; set; }

        /// <summary>
        /// Optional per-URL status override: return this status when the
        /// request URL contains the key, else <see cref="BroadcastStatus"/>.
        /// Lets a test make the 'active' query return 200-empty while the
        /// fallback query is auth-rejected (or vice versa).
        /// </summary>
        public Dictionary<string, HttpStatusCode> StatusByUrlSubstring { get; } = new();

        /// <summary>1-based broadcast call that succeeds with empty items (200, no liveChatId).</summary>
        public int EmptySuccessOnBroadcastCall { get; set; } = int.MinValue;

        /// <summary>Signalled when the first broadcast call has entered the handler.</summary>
        public TaskCompletionSource BroadcastStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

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

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"access_token\":\"fresh-token\",\"expires_in\":3600}",
                        Encoding.UTF8, "application/json"),
                };
            }

            var call = Interlocked.Increment(ref _broadcastCalls);
            BroadcastStarted.TrySetResult();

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

            if (call == EmptySuccessOnBroadcastCall)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"items\":[]}", Encoding.UTF8, "application/json"),
                };
            }

            var status = BroadcastStatus;
            foreach (var (needle, s) in StatusByUrlSubstring)
            {
                if (url.Contains(needle, StringComparison.Ordinal)) { status = s; break; }
            }

            return new HttpResponseMessage(status)
            {
                Content = new StringContent("{\"error\":\"rejected\"}", Encoding.UTF8, "application/json"),
            };
        }
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = typeof(YouTubeChatService).GetField(
                        name, BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? throw new InvalidOperationException($"Field {name} moved — update the #170 tests");
        field.SetValue(target, value);
    }

    private static YouTubeChatService CreateService(FakeYouTubeHandler170 handler)
    {
        var service = new YouTubeChatService(
            NullLogger<YouTubeChatService>.Instance,
            new IntegrationWave8DataService(),
            new NoOpBus170());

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

    private static async Task<string?> InvokeFindActiveAsync(
        YouTubeChatService service, CancellationToken cancellationToken = default)
    {
        var method = typeof(YouTubeChatService).GetMethod(
                         "FindActiveLiveChatIdAsync", BindingFlags.NonPublic | BindingFlags.Instance)
                     ?? throw new InvalidOperationException(
                         "FindActiveLiveChatIdAsync moved — update the #170 tests");

        var parameters = method.GetParameters();
        object?[] args = parameters.Length >= 1
            ? new object?[] { cancellationToken }
            : Array.Empty<object?>();

        return await (Task<string?>)method.Invoke(service, args)!;
    }

    private static async Task<string?> InvokeWithTimeoutAsync(
        YouTubeChatService service, FakeYouTubeHandler170 handler, int timeoutSeconds = 10,
        CancellationToken cancellationToken = default)
    {
        var task = InvokeFindActiveAsync(service, cancellationToken);
        var winner = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds)));
        if (winner != task)
        {
            Assert.Fail(
                $"FindActiveLiveChatIdAsync did not terminate within {timeoutSeconds}s " +
                $"(broadcastCalls={handler.BroadcastCalls}, tokenCalls={handler.TokenCalls}).");
        }

        return await task;
    }

    // (1) Persistent 401 across the whole round: shared budget => 1 refresh.
    //     Query 'active': 401 -> refresh -> 401 (retry, still rejected).
    //     Fallback query: 401 -> budget exhausted, NO second refresh/retry.
    //     Total: 3 broadcast calls, 1 token call. Pre-fix: 4 + 2.
    [Fact]
    public async Task Persistent401_OneDiscoveryRound_RefreshesAtMostOnce()
    {
        var handler = new FakeYouTubeHandler170 { BroadcastStatus = HttpStatusCode.Unauthorized };
        using var service = CreateService(handler);

        var result = await InvokeWithTimeoutAsync(service, handler);

        Assert.Null(result);
        Assert.Equal(1, handler.TokenCalls);
        Assert.Equal(3, handler.BroadcastCalls);
    }

    // (2) Persistent 403: same shared bound.
    [Fact]
    public async Task Persistent403_OneDiscoveryRound_RefreshesAtMostOnce()
    {
        var handler = new FakeYouTubeHandler170 { BroadcastStatus = HttpStatusCode.Forbidden };
        using var service = CreateService(handler);

        var result = await InvokeWithTimeoutAsync(service, handler);

        Assert.Null(result);
        Assert.Equal(1, handler.TokenCalls);
        Assert.Equal(3, handler.BroadcastCalls);
    }

    // (3) Budget is per-round and still available to the fallback query when
    //     the 'active' query did not consume it: active -> 200 empty,
    //     fallback -> 401 -> refresh -> 200 with chatId.
    //     Calls: active 1 (200 empty), fallback 2 (401, retry 200) = 3 broadcasts, 1 token.
    [Fact]
    public async Task ActiveEmptyThenFallback401_RefreshesOnceInFallbackAndReturnsChatId()
    {
        var handler = new FakeYouTubeHandler170
        {
            BroadcastStatus = HttpStatusCode.Unauthorized,
            SucceedOnBroadcastCall = 3,
            EmptySuccessOnBroadcastCall = 1,
        };
        using var service = CreateService(handler);

        var result = await InvokeWithTimeoutAsync(service, handler);

        Assert.Equal("chat-123", result);
        Assert.Equal(1, handler.TokenCalls);
        Assert.Equal(3, handler.BroadcastCalls);
    }

    // (4) Mid-flight cancellation: HTTP call blocks, discovery token is
    //     cancelled while in flight. Must return promptly, null, and with
    //     no token refresh (no refresh storm).
    [Fact]
    public async Task MidFlightCancellation_ReturnsPromptlyWithoutRefresh()
    {
        var handler = new FakeYouTubeHandler170 { BlockBroadcastUntilCancelled = true };
        using var service = CreateService(handler);

        using var cts = new CancellationTokenSource();
        var sw = Stopwatch.StartNew();
        var task = InvokeFindActiveAsync(service, cts.Token);

        // Wait until the HTTP call is actually in flight, then cancel.
        var started = await Task.WhenAny(handler.BroadcastStarted.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.True(started == handler.BroadcastStarted.Task, "Broadcast HTTP call never started");

        cts.Cancel();

        var winner = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(6)));
        sw.Stop();
        if (winner != task)
        {
            Assert.Fail(
                $"FindActiveLiveChatIdAsync did not return promptly after mid-flight cancellation " +
                $"(broadcastCalls={handler.BroadcastCalls}, tokenCalls={handler.TokenCalls}).");
        }

        var result = await task;
        Assert.Null(result);
        Assert.Equal(0, handler.TokenCalls);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(6),
            $"Mid-flight cancellation took {sw.Elapsed} — not prompt.");
    }
}
