using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using VyralBot.Integrations.Lights;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #216 — held follow-ups from the PR #207 review:
///
///   1. HUE FAILURE SANITIZATION: HueLightsClient flash/power failure
///      strings must not echo raw <c>ex.Message</c> into chat/Discord
///      replies — exception text routinely embeds the Hue app key in a
///      URL path segment, query tokens, local paths and control chars
///      (same hazard the lights gate generic reason removed in #191).
///      Only a generic reason (plus the bridge's own Hue error-in-200
///      description, #73 semantics) may reach chat.
///   2. BOUNDED PRIOR SNAPSHOT: the mid-SetPower priors snapshot must
///      not multiply dead-bridge latency sequentially per light —
///      bounded concurrency + overall deadline, preserving per-light
///      restore priors and honest counts.
/// </summary>
public class StreamEffectFollowUp216Tests
{
    private const string SecretMessage =
        "boom opening C:\\Users\\streamer\\AppData\\Roaming\\VyralBot\\profiles\\stream.db " +
        "for http://192.168.1.2/api/HUEAPPKEY99/lights/1/state?token=TOPSECRET&apikey=HUEAPPKEY99#frag " +
        "with Bearer BEARERTOKEN123 password=hunter2\u0001\u0002 control";

    private static Task<(string? BridgeIp, string? AppKey, IReadOnlyList<string> LightIds)> HueConfig(
        IReadOnlyList<string> ids) =>
        Task.FromResult<(string?, string?, IReadOnlyList<string>)>(("192.168.1.2", "HUEAPPKEY99", ids));

    private static void AssertNoSecretMaterial(string result)
    {
        Assert.DoesNotContain("HUEAPPKEY99", result, StringComparison.Ordinal);
        Assert.DoesNotContain("TOPSECRET", result, StringComparison.Ordinal);
        Assert.DoesNotContain("BEARERTOKEN123", result, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Users", result, StringComparison.Ordinal);
        Assert.DoesNotContain("streamer", result, StringComparison.Ordinal);
        Assert.DoesNotContain("profiles", result, StringComparison.Ordinal);
        Assert.DoesNotContain("192.168.1.2", result, StringComparison.Ordinal);
        Assert.DoesNotContain("://", result, StringComparison.Ordinal);
        Assert.DoesNotContain("\u0001", result, StringComparison.Ordinal);
        Assert.DoesNotContain("\u0002", result, StringComparison.Ordinal);
    }

    // ── 1. credential-bearing exception text never reaches chat ─────────

    [Fact]
    public async Task Hue_Flash_ThrowingHandlerWithSecretMessage_FailureStringIsSanitized()
    {
        var handler = new ThrowingHueHandler(throwOnPut: true);
        var client = new HueLightsClient(() => HueConfig(["1"]), handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.Contains("Hue flash failed", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Flashed", result, StringComparison.Ordinal);
        AssertNoSecretMaterial(result);
    }

    [Fact]
    public async Task Hue_SetPower_ThrowingHandlerWithSecretMessage_FailureStringIsSanitized()
    {
        var handler = new ThrowingHueHandler(throwOnPut: true);
        var client = new HueLightsClient(() => HueConfig(["1"]), handler);

        var result = await client.SetPowerAsync(true);

        Assert.Contains("Hue power switch failed", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Lights on.", result, StringComparison.Ordinal);
        AssertNoSecretMaterial(result);
    }

    [Fact]
    public async Task Hue_Flash_PutErrorIn200_BridgeDescriptionStillSurfaces()
    {
        // #73 semantics preserved: the bridge's own error-in-200
        // description is safe/useful and must survive sanitization.
        var handler = new ThrowingHueHandler(throwOnPut: false);
        var client = new HueLightsClient(() => HueConfig(["1"]), handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.Contains("unauthorized", result, StringComparison.OrdinalIgnoreCase);
        AssertNoSecretMaterial(result);
    }

    [Fact]
    public async Task Hue_Flash_BridgeDescriptionWithSecretMaterial_IsScrubbed_WordsSurvive()
    {
        var handler = new BridgeSecretDescriptionHandler();
        var client = new HueLightsClient(() => HueConfig(["1"]), handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.Contains("unauthorized", result, StringComparison.OrdinalIgnoreCase);
        AssertNoSecretMaterial(result);
    }

    [Fact]
    public async Task Hue_GetLights_ThrowingHandlerWithSecretMessage_ExceptionIsSanitized()
    {
        var handler = new ThrowingHueHandler(throwOnPut: false, throwOnGet: true);
        var client = new HueLightsClient(() => HueConfig(["1"]), handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetLightsAsync());

        Assert.Contains("Could not load Hue lights", ex.Message, StringComparison.Ordinal);
        AssertNoSecretMaterial(ex.Message);
        // The raw credential-bearing exception must not ride along as
        // InnerException (it would re-leak via ex.ToString()).
        Assert.DoesNotContain("HUEAPPKEY99", ex.ToString(), StringComparison.Ordinal);
    }

    // ── 2. priors snapshot latency is bounded, not per-light sequential ─

    [Fact]
    public async Task Hue_SetPower_SlowPriorGets_LatencyBoundedNotSequentialPerLight()
    {
        var ids = new[] { "1", "2", "3", "4", "5", "6", "7", "8" };
        var handler = new SlowPriorHueHandler(delayMs: 400);
        var client = new HueLightsClient(() => HueConfig(ids), handler);

        var sw = Stopwatch.StartNew();
        var result = await client.SetPowerAsync(true);
        sw.Stop();

        Assert.Equal("💡 Lights on.", result);
        // Sequential priors would take 8 × 400ms = 3200ms before the
        // first toggle. Bounded-parallel priors (4-wide) take ~800ms.
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2),
            $"SetPower took {sw.ElapsedMilliseconds}ms; priors snapshot appears sequential per light");
        Assert.True(handler.MaxConcurrentGets <= 4,
            $"prior GET concurrency {handler.MaxConcurrentGets} exceeds bound 4");
        Assert.True(handler.MaxConcurrentGets >= 2,
            "prior GETs never ran concurrently — snapshot is sequential");
    }

    [Fact]
    public async Task Hue_SetPower_ParallelPriors_PreservesPerLightRestorePriorAndCounts()
    {
        // Light 1 prior ON, others OFF (distinct priors served by the
        // gated fake); abort flips after the first toggle PUT, so
        // light 1 must be restored to ON and the rest never attempted.
        var handler = new SlowPriorHueHandler(delayMs: 50, priorOnById: id => id == "1");
        var aborted = false;
        handler.OnFirstPut = () => aborted = true;
        var client = new HueLightsClient(
            () => HueConfig(["1", "2", "3", "4"]),
            handler,
            shouldAbort: () => Task.FromResult(aborted));

        var result = await client.SetPowerAsync(false);

        var puts = handler.Requests.Where(r => r.Method == "PUT").ToList();
        Assert.Equal(2, puts.Count); // switch light 1 off, restore it on
        Assert.EndsWith("/lights/1/state", puts[0].Url);
        Assert.Contains("\"on\":false", puts[0].Body);
        Assert.EndsWith("/lights/1/state", puts[1].Url);
        Assert.Contains("\"on\":true", puts[1].Body);
        Assert.Contains("1 of 4", result, StringComparison.Ordinal);
        Assert.Contains("restored", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("3 not attempted", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Lights off.", result, StringComparison.Ordinal);
    }

    // ── fakes ────────────────────────────────────────────────────────────

    /// <summary>PUTs answer Hue error-in-200 whose description itself embeds secret material.</summary>
    private sealed class BridgeSecretDescriptionHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"state":{"on":true,"xy":[0.3,0.3],"bri":200}}"""),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """[{"error":{"type":1,"description":"unauthorized user http://192.168.1.2/api/HUEAPPKEY99/lights?token=TOPSECRET C:\\Users\\streamer\\stream.db password=hunter2 Bearer BEARERTOKEN123 token: TOPSECRET2"}}]"""),
            });
        }
    }

    /// <summary>GETs serve state (or a Hue error-in-200); PUTs throw a credential-bearing exception.</summary>
    private sealed class ThrowingHueHandler(bool throwOnPut, bool throwOnGet = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                if (throwOnGet)
                    throw new HttpRequestException(SecretMessage);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        throwOnPut
                            ? """{"state":{"on":true,"xy":[0.3,0.3],"bri":200}}"""
                            : """[{"error":{"type":1,"description":"unauthorized user"}}]"""),
                });
            }

            if (throwOnPut)
                throw new HttpRequestException(SecretMessage);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""[{"error":{"type":1,"description":"unauthorized user"}}]"""),
            });
        }
    }

    /// <summary>
    /// GETs are gated slow (delay + concurrency tracking, thread-safe);
    /// per-light prior <c>on</c> served by id; PUTs succeed immediately.
    /// </summary>
    private sealed class SlowPriorHueHandler(int delayMs, Func<string, bool>? priorOnById = null) : HttpMessageHandler
    {
        private readonly object _lock = new();
        private int _concurrentGets;

        public List<(string Url, string Method, string? Body)> Requests { get; } = new();
        public int MaxConcurrentGets { get; private set; }
        public Action? OnFirstPut { get; set; }
        private bool _firstPutSeen;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            lock (_lock)
                Requests.Add((request.RequestUri!.ToString(), request.Method.ToString(), body));

            if (request.Method == HttpMethod.Get)
            {
                var now = Interlocked.Increment(ref _concurrentGets);
                lock (_lock) MaxConcurrentGets = Math.Max(MaxConcurrentGets, now);
                try
                {
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref _concurrentGets);
                }

                var id = request.RequestUri!.AbsolutePath.Split('/')[^1];
                var on = priorOnById?.Invoke(id) ?? false;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"state\":{\"on\":" + (on ? "true" : "false") + ",\"xy\":[0.3,0.3],\"bri\":200}}"),
                };
            }

            if (!_firstPutSeen)
            {
                _firstPutSeen = true;
                OnFirstPut?.Invoke();
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]"),
            };
        }
    }
}
