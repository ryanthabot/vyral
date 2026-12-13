using Xunit;
using static VyralBot.UI.Tests.TwitchCounterConcurrencyTests;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #227 regression pin for the Twitch counter flake.
///
/// The pre-deflake harness (CounterRaceDataService with Task.Delay(40/10)
/// + a polling WaitUntilAsync whose 15s deadline silently returned on
/// expiry) failed deterministically when completion was held past that
/// deadline — the original probe replicated that harness verbatim with
/// the first read TCS-gated and failed with the exact flake signature
/// (Expected 20, Actual 0 after 15s) even though production serialisation
/// was correct.
///
/// This regression drives the SAME scenario through the deflaked,
/// signal-gated harness (TwitchCounterConcurrencyTests fakes): the reads
/// stay gated ~16s — past the old 15s deadline, simulating full-suite
/// parallel load stretching thread-pool continuations — and completion
/// is then awaited on the bus TCS signal, which has no wall-clock expiry
/// (60s diagnostic backstop only). All 20 increments and publishes must
/// still land exactly once.
/// </summary>
public class TwitchCounterFlakeProbeTests
{
    private const int ConcurrentEvents = 20;

    [Fact]
    public async Task CompletionPastOldDeadline_StillDeliversAllIncrements()
    {
        var data = new CounterRaceDataService();
        var bus = new CountingBus(ConcurrentEvents);
        var (service, handler, provider) = CreateService(data, bus, "ChannelFollow");

        try
        {
            for (var i = 0; i < ConcurrentEvents; i++)
            {
                handler.DynamicInvoke(null, MakeFollowArgs($"viewer{i}"));
            }

            await data.FirstGetEntered.Task.WaitAsync(SignalTimeout);

            // Deterministic precondition: with the reads still gated, no
            // handler can have published yet — the holder is blocked in
            // its read and the rest are queued on the production gate.
            Assert.False(bus.FollowCompletion.Task.IsCompleted);

            // Hold completion ~16s — past the old harness's 15s polling
            // deadline, which is exactly where it flaked under load.
            // (Same shape as the #212 regression holding dispatch ~6s
            // past its old 5s deadline; xUnit runs this class in parallel
            // with the rest of the suite.)
            await Task.Delay(TimeSpan.FromSeconds(16));
            Assert.False(bus.FollowCompletion.Task.IsCompleted);

            data.ReleaseReads.TrySetResult(null);
            await bus.FollowCompletion.Task.WaitAsync(SignalTimeout);

            Assert.Equal(ConcurrentEvents, Volatile.Read(ref bus.FollowCount));
            Assert.Equal("120", data.SnapshotValue("twitch-followercount"));
        }
        finally
        {
            data.ReleaseReads.TrySetResult(null);
            service.Dispose();
            provider.Dispose();
        }
    }
}
