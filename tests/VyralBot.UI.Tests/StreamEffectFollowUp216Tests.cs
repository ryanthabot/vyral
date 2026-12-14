using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using VyralBot.Integrations.Lights;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #216 — held follow-ups from the PR #207 review:
///
///   1. HUE FAILURE SANITIZATION: Hue flash/power failure strings echoed the
///      raw <c>ex.Message</c>. Transport exception text routinely embeds the
///      request URI (with the Hue app key in a path segment), credentials,
///      local paths and control chars — the same material the lights gate
///      stopped echoing into Discord in issue #191. Only a generic reason
///      may reach chat/logs for those; Hue error-in-200 bridge descriptions
///      (#73 semantics) are preserved, but scrubbed the same way.
///   2. PARALLEL PRIOR SNAPSHOT: the mid-SetPower priors snapshot issued
///      sequential per-light GETs, so a dead/slow bridge multiplied its
///      timeout per light before any toggle. Priors must be read with
///      bounded concurrency under an overall deadline, preserving the
///      per-light restore priors and the honest switched/restored counts.
/// </summary>
public class StreamEffectFollowUp216Tests
{
    private const string BridgeIp = "192.168.1.2";
    private const string AppKey = "HUEAPPKEY99";

    // Control chars are built with (char) casts so this source file stays
    // plain text (a literal NUL in a string literal would not compile clean).
    private static readonly string ControlChars = new[] { (char)0, (char)1 }.Aggregate("", (s, c) => s + c);

    // Credential-bearing transport message, shaped like what HttpClient
    // produces around a failing Hue request URI (app key in the path).
    private static readonly string SecretMessage =
        "An error occurred while sending the request to " +
        "https://user:s3cr3tpass@example.com:8443/api/HUEAPPKEY99/lights/1/state?token=TOPSECRET&apikey=HUEAPPKEY99#frag " +
        "opening C:\\Users\\streamer\\AppData\\Roaming\\VyralBot\\profiles\\stream.db " +
        "with Bearer BEARERTOKEN123 password=hunter2" + ControlChars;

    private static Task<(string? BridgeIp, string? AppKey, IReadOnlyList<string> LightIds)> HueConfig(
        IReadOnlyList<string> ids) =>
        Task.FromResult<(string? BridgeIp, string? AppKey, IReadOnlyList<string> LightIds)>(
            (BridgeIp, AppKey, ids));

    private static void AssertNoSecretMaterial(string text)
    {
        Assert.DoesNotContain("s3cr3tpass", text, StringComparison.Ordinal);
        Assert.DoesNotContain("TOPSECRET", text, StringComparison.Ordinal);
        Assert.DoesNotContain("HUEAPPKEY99", text, StringComparison.Ordinal);
        Assert.DoesNotContain("BEARERTOKEN123", text, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Users", text, StringComparison.Ordinal);
        Assert.DoesNotContain("streamer", text, StringComparison.Ordinal);
        Assert.DoesNotContain("example.com", text, StringComparison.Ordinal);
        Assert.DoesNotContain(BridgeIp, text, StringComparison.Ordinal);
        Assert.DoesNotContain("://", text, StringComparison.Ordinal);
        Assert.DoesNotContain(CharacterString((char)92), text, StringComparison.Ordinal);
        Assert.DoesNotContain(CharacterString((char)0), text, StringComparison.Ordinal);
        Assert.DoesNotContain(CharacterString((char)1), text, StringComparison.Ordinal);
    }

    private static string CharacterString(char c) => c.ToString();

    // ── 1a. flash transport failure: generic reason only ─────────────────

    [Fact]
    public async Task Hue_Flash_TransportFailureWithSecretMaterial_RepliesSanitized()
    {
        var handler = new ThrowingHueHandler(
            request => request.Method == HttpMethod.Put,
            () => new HttpRequestException(SecretMessage));
        var client = new HueLightsClient(() => HueConfig(["1"]), handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.StartsWith("❌", result);
        Assert.Contains("Hue flash failed", result, StringComparison.Ordinal);
        Assert.Contains("could not be reached", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Flashed", result, StringComparison.Ordinal);
        AssertNoSecretMaterial(result);
    }

    // ── 1b. power transport failure: generic reason only ─────────────────

    [Fact]
    public async Task Hue_SetPower_TransportFailureWithSecretMaterial_RepliesSanitized()
    {
        var handler = new ThrowingHueHandler(
            request => request.Method == HttpMethod.Put,
            () => new HttpRequestException(SecretMessage));
        var client = new HueLightsClient(() => HueConfig(["1"]), handler);

        var result = await client.SetPowerAsync(true);

        Assert.StartsWith("❌", result);
        Assert.Contains("Hue power switch failed", result, StringComparison.Ordinal);
        Assert.Contains("could not be reached", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Lights on.", result, StringComparison.Ordinal);
        AssertNoSecretMaterial(result);
    }

    // ── 1c. GetLights transport failure: sanitized exception, no inner ───

    [Fact]
    public async Task Hue_GetLights_TransportFailureWithSecretMaterial_ThrowsSanitizedWithoutInner()
    {
        var handler = new ThrowingHueHandler(
            _ => true,
            () => new HttpRequestException(SecretMessage));
        var client = new HueLightsClient(() => HueConfig([]), handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetLightsAsync());

        Assert.Contains("could not be reached", ex.Message, StringComparison.OrdinalIgnoreCase);
        AssertNoSecretMaterial(ex.Message);
        // The caller logs the exception object (Settings page); an inner
        // exception carrying the raw transport message would re-leak the
        // secret material into the log even with a sanitized Message.
        Assert.Null(ex.InnerException);
    }

    // ── 1d. bridge error-in-200 description preserved, but scrubbed ──────

    [Fact]
    public async Task Hue_SetPower_BridgeErrorDescription_PreservedButScrubbed()
    {
        var hostileDescription =
            "unauthorized user https://user:s3cr3tpass@example.com/api/HUEAPPKEY99/lights?token=TOPSECRET " +
            "C:\\Users\\streamer\\secret.db Bearer BEARERTOKEN123 password=hunter2" + ControlChars;
        var handler = new BridgeErrorHueHandler(hostileDescription);
        var client = new HueLightsClient(() => HueConfig(["1"]), handler);

        var result = await client.SetPowerAsync(true);

        Assert.StartsWith("❌", result);
        // #73 semantics: the bridge's own description still reaches the user…
        Assert.Contains("unauthorized user", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Lights on.", result, StringComparison.Ordinal);
        // …with every credential-bearing fragment stripped from it.
        AssertNoSecretMaterial(result);
    }

    [Fact]
    public async Task Hue_Flash_BridgeErrorDescription_PreservedButScrubbed()
    {
        var handler = new BridgeErrorHueHandler("unauthorized user");
        var client = new HueLightsClient(() => HueConfig(["1"]), handler);

        var result = await client.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        Assert.Contains("Hue bridge error 1", result, StringComparison.Ordinal);
        Assert.Contains("unauthorized user", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Flashed", result, StringComparison.Ordinal);
    }

    // ── 2a. priors snapshot is parallel, bounded, and latency-bounded ────

    [Fact]
    public async Task Hue_SetPower_GatedPriorGets_ProveParallelWithBoundedConcurrency()
    {
        // Issue #417 (same deflake as the #394/#403 PUT proofs): the
        // first bounded wave of prior GETs is held in flight (none can
        // complete) until the test observes it — exactly 4 GETs in
        // flight before any completes proves parallel-but-bounded
        // deterministically, with no elapsed/window assertion a loaded
        // runner could miss. A sequential snapshot can never reach 4,
        // so the wait times out (diagnostic backstop only).
        var ids = new[] { "1", "2", "3", "4", "5", "6", "7", "8" };
        var handler = new SlowPriorsHueHandler(getDelayMs: 0, priorOnById: null, gateGets: true);
        var client = new HueLightsClient(() => HueConfig(ids), handler);

        var powerTask = client.SetPowerAsync(true);
        try
        {
            await handler.FourthGetStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(4, handler.CurrentInFlightGets);
            Assert.True(handler.MaxConcurrentGets >= 2 && handler.MaxConcurrentGets <= 4,
                $"expected parallel-but-bounded prior GETs, max in-flight was {handler.MaxConcurrentGets}");
        }
        finally
        {
            handler.ReleaseGets.TrySetResult();
        }

        var result = await powerTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("💡 Lights on.", result);
        Assert.Equal(ids.Length, handler.PutCount);
        Assert.True(handler.MaxConcurrentGets >= 2 && handler.MaxConcurrentGets <= 4,
            $"expected parallel-but-bounded prior GETs, max in-flight was {handler.MaxConcurrentGets}");
    }

    // ── 2b. parallel priors keep per-light restore + honest counts ───────

    [Fact]
    public async Task Hue_SetPower_SlowPriorsThenMidBatchFailure_RestoresCorrectPriorAndCountsHonestly()
    {
        // Priors: light 1 OFF, light 2 ON, light 3 OFF. The batch asks ON;
        // light 2's PUT throws (credential-bearing). Since issue #403 the
        // batch PUTs run bounded-parallel, so light 3's PUT is issued
        // concurrently with light 2's: lights 1 and 3 switch and must both
        // be restored to OFF, and the counts must say exactly that (2 of 3
        // switched, 2 restored, 1 not attempted) — with no secret material
        // in the failure text.
        var handler = new SlowPriorsHueHandler(
            getDelayMs: 150,
            priorOnById: new Dictionary<string, bool> { ["1"] = false, ["2"] = true, ["3"] = false },
            throwOnPut: (url, body) => url.EndsWith("/lights/2/state", StringComparison.Ordinal)
                && body != null && body.Contains("\"on\":true", StringComparison.Ordinal));
        var client = new HueLightsClient(() => HueConfig(["1", "2", "3"]), handler);

        var result = await client.SetPowerAsync(true);

        Assert.StartsWith("❌", result);
        Assert.Contains("Hue power switch failed", result, StringComparison.Ordinal);
        Assert.Contains("could not be reached", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Lights on.", result, StringComparison.Ordinal);
        Assert.Contains("2 of 3", result, StringComparison.Ordinal);
        Assert.Contains("2 restored", result, StringComparison.Ordinal);
        Assert.Contains("1 not attempted", result, StringComparison.Ordinal);
        AssertNoSecretMaterial(result);

        // Exactly: switch PUTs to all three lights (light 2's throws), then
        // restore PUTs (each body's pre-batch power) to lights 1 and 3
        // only. Concurrent issue order is not pinned — the sets are.
        var puts = handler.Puts;
        Assert.Equal(5, puts.Count);
        var switchPuts = puts.Where(p => p.Body != null && p.Body.Contains("\"on\":true", StringComparison.Ordinal)).ToList();
        var restorePuts = puts.Where(p => p.Body == "{\"on\":false}").ToList();
        Assert.Equal(3, switchPuts.Count);
        Assert.Equal(
            ["/lights/1/state", "/lights/2/state", "/lights/3/state"],
            switchPuts.Select(p => p.Url[p.Url.IndexOf("/lights/", StringComparison.Ordinal)..])
                .OrderBy(u => u, StringComparer.Ordinal).ToArray());
        Assert.Equal(2, restorePuts.Count);
        Assert.Equal(
            ["/lights/1/state", "/lights/3/state"],
            restorePuts.Select(p => p.Url[p.Url.IndexOf("/lights/", StringComparison.Ordinal)..])
                .OrderBy(u => u, StringComparer.Ordinal).ToArray());
    }

    // ── fakes ────────────────────────────────────────────────────────────

    /// <summary>Throws a configured exception for matching requests; serves a benign prior state otherwise.</summary>
    private sealed class ThrowingHueHandler(
        Func<HttpRequestMessage, bool> shouldThrow,
        Func<Exception> exceptionFactory) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content != null)
                await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (shouldThrow(request))
                throw exceptionFactory();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"state":{"on":false,"xy":[0.3,0.3],"bri":200}}""", Encoding.UTF8, "application/json"),
            };
        }
    }

    /// <summary>Answers PUTs with a Hue error-in-200 carrying the given bridge description.</summary>
    private sealed class BridgeErrorHueHandler(string description) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content != null)
                await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (request.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"state":{"on":false,"xy":[0.3,0.3],"bri":200}}""", Encoding.UTF8, "application/json"),
                };
            }

            var json = JsonSerializer.Serialize(new[]
            {
                new { error = new { type = 1, description } },
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }
    }

    /// <summary>
    /// Slow-priors fake: every GET is delayed (and in-flight GETs counted),
    /// PUTs answer immediately unless <paramref name="throwOnPut"/> matches,
    /// in which case they throw the credential-bearing transport exception.
    /// Thread-safe: the priors snapshot now issues concurrent GETs. With
    /// <paramref name="gateGets"/> the GETs are held until released (the
    /// #417 sentinel: a bounded wave accumulates in flight first).
    /// </summary>
    private sealed class SlowPriorsHueHandler(
        int getDelayMs,
        IReadOnlyDictionary<string, bool>? priorOnById,
        Func<string, string?, bool>? throwOnPut = null,
        bool gateGets = false) : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<(string Url, string? Body)> _puts = [];
        private int _inFlightGets;
        private int _maxConcurrentGets;

        public TaskCompletionSource ReleaseGets { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FourthGetStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int MaxConcurrentGets => Volatile.Read(ref _maxConcurrentGets);

        public int CurrentInFlightGets => Volatile.Read(ref _inFlightGets);

        public int PutCount
        {
            get { lock (_gate) return _puts.Count; }
        }

        public List<(string Url, string? Body)> Puts
        {
            get { lock (_gate) return _puts.ToList(); }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (request.Method == HttpMethod.Get)
            {
                var inFlight = Interlocked.Increment(ref _inFlightGets);
                try
                {
                    int seen;
                    while (inFlight > (seen = Volatile.Read(ref _maxConcurrentGets)))
                    {
                        if (Interlocked.CompareExchange(ref _maxConcurrentGets, inFlight, seen) == seen)
                            break;
                    }

                    if (inFlight == 4)
                        FourthGetStarted.TrySetResult();

                    if (gateGets)
                        await ReleaseGets.Task.WaitAsync(ct).ConfigureAwait(false);

                    if (getDelayMs > 0)
                        await Task.Delay(getDelayMs, ct).ConfigureAwait(false);

                    var id = url[(url.LastIndexOf('/') + 1)..];
                    var on = priorOnById is not null && priorOnById.TryGetValue(id, out var prior)
                        ? prior
                        : false;
                    var json = on
                        ? """{"state":{"on":true,"xy":[0.3,0.3],"bri":200}}"""
                        : """{"state":{"on":false,"xy":[0.3,0.3],"bri":200}}""";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(json, Encoding.UTF8, "application/json"),
                    };
                }
                finally
                {
                    Interlocked.Decrement(ref _inFlightGets);
                }
            }

            lock (_gate)
                _puts.Add((url, body));

            if (throwOnPut is not null && throwOnPut(url, body))
                throw new HttpRequestException(SecretMessage);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json"),
            };
        }
    }
}
