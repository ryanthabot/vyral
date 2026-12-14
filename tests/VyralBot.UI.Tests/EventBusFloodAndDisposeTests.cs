using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.EventBus;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #114 behavioural pins for the two EventBus bounds/contracts that
/// previously had no direct test:
///
///   1. FLOOD BOUND: with handlers gated shut, a 40-event burst saturates
///      the reader at exactly <c>MaxInFlightEvents</c> (16) tracked
///      dispatches — <c>WaitForDispatchSlotAsync</c> stops the reader
///      draining the DropOldest channel into waiting tasks — while the
///      global semaphore still caps executing handlers at 4. Releasing
///      the gate drains every event (nothing is dropped below channel
///      capacity) and handler concurrency never exceeds 4.
///
///   2. POST-DISPOSE CONTRACT: <see cref="EventBus.PublishAsync{TEvent}"/>
///      after <see cref="EventBus.Dispose"/> throws
///      <see cref="ChannelClosedException"/> (the completed writer).
///      This matches production callers: every hot-path publisher wraps
///      the call in a log-and-swallow helper (Twitch/Kick/Discord
///      <c>SafePublishAsync</c>, YouTube's per-publish try/catch), and the
///      remaining bare awaits sit inside connect/disconnect try/catch
///      blocks that log and rethrow to their own caller. No production
///      change was needed to align the contract (issue #114 allows one
///      only if the pin exposes an inconsistency; it does not).
/// </summary>
public class EventBusFloodAndDisposeTests
{
    private sealed record FloodEvent : EventBase;

    private static int InFlightDispatchCount(EventBus bus)
    {
        var field = typeof(EventBus).GetField("_inFlightDispatches", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_inFlightDispatches not found — update the #114 tests");
        return ((HashSet<Task>)field.GetValue(bus)!).Count;
    }

    [Fact]
    public async Task Flood_Beyond16_GatedHandlers_PinInFlightBoundAndHandlerCap()
    {
        var bus = new EventBus(NullLogger<EventBus>.Instance);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var entered = 0;
            var completed = 0;
            var current = 0;
            var maxConcurrent = 0;
            await bus.SubscribeAsync<FloodEvent>(async _ =>
            {
                Interlocked.Increment(ref entered);
                var now = Interlocked.Increment(ref current);
                int seen;
                while ((seen = Volatile.Read(ref maxConcurrent)) < now)
                {
                    if (Interlocked.CompareExchange(ref maxConcurrent, now, seen) == seen) break;
                }

                await gate.Task;
                Interlocked.Increment(ref completed);
                Interlocked.Decrement(ref current);
            });

            for (var i = 0; i < 40; i++)
            {
                await bus.PublishAsync(new FloodEvent { Source = "test" });
            }

            // Deadline-poll until saturation is actually observed (issue
            // #199): 4 handler slots are running (blocked on the gate), 12
            // more dispatches are tracked waiting for a slot (16 in-flight
            // in total), and the reader is parked in
            // WaitForDispatchSlotAsync instead of draining the channel.
            // A fixed sleep before asserting this flakes under parallel
            // load; polling the observed counters (bounded, failing on
            // expiry) removes the wall-clock dependence.
            var deadline = DateTime.UtcNow.AddSeconds(10);
            var saturated = false;
            while (DateTime.UtcNow < deadline)
            {
                if (Volatile.Read(ref entered) == 4 && InFlightDispatchCount(bus) == 16)
                {
                    saturated = true;
                    break;
                }

                await Task.Delay(20);
            }

            Assert.True(
                saturated,
                $"precondition: saturation never observed within 10s (entered={Volatile.Read(ref entered)}, inFlight={InFlightDispatchCount(bus)})");

            Assert.Equal(16, InFlightDispatchCount(bus));
            Assert.Equal(4, Volatile.Read(ref entered));

            gate.TrySetResult();
            deadline = DateTime.UtcNow.AddSeconds(15);
            while (Volatile.Read(ref completed) < 40 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            Assert.Equal(40, Volatile.Read(ref completed));
            Assert.Equal(40, Volatile.Read(ref entered));
            Assert.True(
                Volatile.Read(ref maxConcurrent) <= 4,
                $"handler concurrency exceeded the 4-handler cap: {Volatile.Read(ref maxConcurrent)}");
        }
        finally
        {
            gate.TrySetResult();
            bus.Dispose();
        }
    }

    [Fact]
    public async Task PublishAsync_AfterDispose_ThrowsChannelClosed()
    {
        var bus = new EventBus(NullLogger<EventBus>.Instance);
        bus.Dispose();

        await Assert.ThrowsAsync<ChannelClosedException>(
            () => bus.PublishAsync(new FloodEvent { Source = "test" }));
    }
}
