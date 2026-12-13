using System.Net;
using System.Net.Http;
using VyralBot.Core.Services.StreamStatus;
using VyralBot.Integrations.Lights;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #348: <c>SetPowerAsync</c> runs concurrently with a flash and the
/// flash's restore clobbers a power change that already reported success.
///
/// <c>_flashLock</c> in <see cref="LightsManager"/> guarded only
/// <c>FlashAsync</c>; <c>SetPowerAsync</c> took no lock, so the interleaving
/// below is reachable whenever EventBus handlers dispatch concurrently
/// (chat / deck / workflow triggers genuinely overlap):
///
///   light on → flash snapshots originals and PUTs the flash colour →
///   concurrent SetPower(false) PUTs off and returns "Lights off." →
///   flash loop finishes and restores the pre-flash "on" state,
///   silently reverting a change already reported as successful.
///
/// The gated Hue handler holds the first matching PUT open on a
/// <see cref="TaskCompletionSource"/> so each overlap is staged
/// deterministically — no wall-clock races.
///
/// Expected contract (mirroring the existing non-queuing flash refusal):
/// light-state mutations are serialized on one shared lock. A SetPower
/// that arrives while a flash is in flight is refused with
/// <see cref="LightsManager.AlreadyRunningMessage"/> (never a success
/// string a later restore can clobber), a flash that arrives while a
/// SetPower is in flight is refused the same way, and
/// <see cref="LightsManager.CheckGateAsync"/> peeks report the same
/// refusal for both verbs while any mutation is in flight — so the
/// Discord preflight can never claim "triggered" for an effect that
/// execution is about to refuse.
/// </summary>
public class LightsPowerFlashConcurrencyIssue348Tests
{
    private static LightsConfig HueLiveConfig() => new(
        "Hue", HueBridgeIp: "192.168.1.2", HueAppKey: "appkey", HueLightIds: ["1"],
        FlashCooldownSeconds: 0, PowerDebounceMs: 0);

    private static LightsManager HueManager(HttpMessageHandler handler) => new(
        () => Task.FromResult(HueLiveConfig()),
        handler,
        liveRegistry: new LiveRegistry(live: true));

    // ── SetPower during a flash must not succeed-then-be-clobbered ─────────

    [Fact]
    public async Task SetPower_DuringFlash_MustNotReportSuccessThatFlashRestoreClobbers()
    {
        var handler = new GatedHueHandler(gateBodyContains: "\"alert\":\"select\"");
        var manager = HueManager(handler);

        var flashTask = manager.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        // The flash has snapshotted the originals (on:true) and its flash
        // PUT is held open inside the bridge handler.
        await handler.GatedPutStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        string powerResult;
        List<(string Url, string Method, string? Body)> requestsBeforeRelease;
        try
        {
            powerResult = await manager.SetPowerAsync(false)
                .WaitAsync(TimeSpan.FromSeconds(10));
            lock (handler.RecordGate)
                requestsBeforeRelease = [.. handler.Requests];
        }
        finally
        {
            handler.ReleaseGatedPut.TrySetResult();
        }

        var flashResult = await flashTask.WaitAsync(TimeSpan.FromSeconds(10));

        // The flash itself completes normally and restores its snapshot.
        Assert.Contains("Flashed", flashResult, StringComparison.Ordinal);

        // ...but the concurrent power change must not have reported
        // success: a "Lights off." claim here is silently reverted by the
        // flash restore PUT below. It must be refused instead.
        Assert.Equal(LightsManager.AlreadyRunningMessage, powerResult);
        Assert.DoesNotContain(powerResult, "Lights off.", StringComparison.Ordinal);

        // And no off PUT may reach the bridge while the flash is in flight.
        Assert.DoesNotContain(requestsBeforeRelease,
            r => r.Method == "PUT" && r.Body == "{\"on\":false}");

        // The only power-affecting PUTs are the flash PUT and its restore
        // of the pre-flash state — the refused SetPower touched nothing.
        Assert.DoesNotContain(handler.Requests,
            r => r.Method == "PUT" && r.Body == "{\"on\":false}");
        Assert.Contains(handler.Requests,
            r => r.Method == "PUT" && r.Body != null
                 && r.Body.Contains("\"alert\":\"none\"", StringComparison.Ordinal)
                 && r.Body.Contains("\"on\":true", StringComparison.Ordinal));
    }

    // ── The gate peek must mirror execution for the power verb too ────────

    [Fact]
    public async Task CheckGate_DuringFlash_ReportsAlreadyRunningForPowerAndFlash()
    {
        var handler = new GatedHueHandler(gateBodyContains: "\"alert\":\"select\"");
        var manager = HueManager(handler);

        var flashTask = manager.FlashAsync("#FF00AA", times: 1, intervalMs: 50);

        await handler.GatedPutStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        string? powerGate;
        string? flashGate;
        try
        {
            powerGate = await manager.CheckGateAsync(isFlash: false);
            flashGate = await manager.CheckGateAsync(isFlash: true);
        }
        finally
        {
            handler.ReleaseGatedPut.TrySetResult();
        }

        await flashTask.WaitAsync(TimeSpan.FromSeconds(10));

        // Flash peeks already reported the running flash; the power peek
        // must agree while any mutation is in flight, or the Discord path
        // publishes/audits a "triggered" power effect that execution then
        // refuses (issue #139 honesty rule).
        Assert.Equal(LightsManager.AlreadyRunningMessage, flashGate);
        Assert.Equal(LightsManager.AlreadyRunningMessage, powerGate);
    }

    // ── Symmetric: a flash during an in-flight SetPower must not run ──────

    [Fact]
    public async Task Flash_DuringSetPower_MustNotRunConcurrently()
    {
        // Gate the SetPower PUT itself (exact power body, no alert flash).
        var handler = new GatedHueHandler(gateBodyContains: "{\"on\":true}");
        var manager = HueManager(handler);

        var powerTask = manager.SetPowerAsync(true);

        // The power PUT is held open inside the bridge handler; the
        // SetPower batch is genuinely in flight.
        await handler.GatedPutStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        string flashResult;
        List<(string Url, string Method, string? Body)> requestsBeforeRelease;
        try
        {
            flashResult = await manager.FlashAsync("#FF00AA", times: 1, intervalMs: 50)
                .WaitAsync(TimeSpan.FromSeconds(10));
            lock (handler.RecordGate)
                requestsBeforeRelease = [.. handler.Requests];
        }
        finally
        {
            handler.ReleaseGatedPut.TrySetResult();
        }

        var powerResult = await powerTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("💡 Lights on.", powerResult);

        // The flash must be refused while the power change is in flight —
        // running concurrently lets its snapshot/restore fight the
        // in-flight power PUT over the same light state.
        Assert.Equal(LightsManager.AlreadyRunningMessage, flashResult);
        Assert.DoesNotContain(requestsBeforeRelease,
            r => r.Method == "PUT" && r.Body != null
                 && r.Body.Contains("\"alert\":\"select\"", StringComparison.Ordinal));
    }

    // ── Two overlapping SetPowers must not interleave ─────────────────────

    [Fact]
    public async Task SetPower_DuringSetPower_MustNotRunConcurrently()
    {
        var handler = new GatedHueHandler(gateBodyContains: "{\"on\":true}");
        var manager = HueManager(handler);

        var firstTask = manager.SetPowerAsync(true);

        await handler.GatedPutStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        string secondResult;
        try
        {
            secondResult = await manager.SetPowerAsync(false)
                .WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            handler.ReleaseGatedPut.TrySetResult();
        }

        var firstResult = await firstTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("💡 Lights on.", firstResult);

        // The second power change arrives while the first is mid-batch:
        // it must be refused, not interleaved snapshot/PUT phase against
        // the first (whose priors were read before either PUT landed).
        Assert.Equal(LightsManager.AlreadyRunningMessage, secondResult);
        Assert.DoesNotContain(handler.Requests,
            r => r.Method == "PUT" && r.Body == "{\"on\":false}");
    }

    /// <summary>In-memory live registry: Twitch live when <paramref name="live"/>.</summary>
    private sealed class LiveRegistry(bool live) : IStreamLiveRegistry
    {
        private readonly HashSet<string> _live = live
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Twitch" }
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public bool IsLive(string platform) => platform is not null && _live.Contains(platform);

        public void SetLive(string platform, bool isLive)
        {
            if (string.IsNullOrWhiteSpace(platform)) return;
            if (isLive) _live.Add(platform); else _live.Remove(platform);
        }

        public event EventHandler<string>? StreamLiveChanged { add { } remove { } }
    }

    /// <summary>
    /// Hue bridge fake whose first PUT matching <paramref name="gateBodyContains"/>
    /// is held open on a gate, so a test can stage a genuinely concurrent
    /// second mutation mid-effect. Records every request (thread-safe:
    /// concurrent priors snapshot reads may record at the same time).
    /// </summary>
    private sealed class GatedHueHandler(string gateBodyContains) : HttpMessageHandler
    {
        public List<(string Url, string Method, string? Body)> Requests { get; } = new();
        public object RecordGate { get; } = new();
        public TaskCompletionSource GatedPutStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseGatedPut { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _gatedPuts;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            lock (RecordGate)
                Requests.Add((request.RequestUri!.ToString(), request.Method.ToString(), body));

            if (request.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"state":{"on":true,"xy":[0.3,0.3],"bri":200}}"""),
                };
            }

            if (body != null && body.Contains(gateBodyContains, StringComparison.Ordinal)
                && Interlocked.Increment(ref _gatedPuts) == 1)
            {
                GatedPutStarted.TrySetResult();
                await ReleaseGatedPut.Task.ConfigureAwait(false);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]"),
            };
        }
    }
}
