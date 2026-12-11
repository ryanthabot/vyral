using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Performance;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression tests for the EventBus reader loop (issue #13): the reader
/// used to await <c>ProcessEventAsync</c> for every channel item, so one
/// slow handler head-of-line blocked every subsequent event on every
/// platform until it finished, despite the 4-handler semaphore. Events
/// must dispatch concurrently under that cap instead.
/// </summary>
public class EventBusConcurrencyTests
{
    private sealed record SlowEvent : EventBase
    {
        public SlowEvent() { Source = "EventBusTest"; }
    }

    private sealed record FastEvent : EventBase
    {
        public FastEvent() { Source = "EventBusTest"; }
    }

    private sealed record SequencedEvent : EventBase
    {
        public SequencedEvent() { Source = "EventBusTest"; }
        public required int Id { get; init; }
    }

    [Fact]
    public async Task SlowHandler_DoesNotBlockLaterFastEvent_OfDifferentType()
    {
        var bus = new EventBus(NullLogger<EventBus>.Instance);
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            await bus.SubscribeAsync<SlowEvent>(async _ =>
            {
                slowStarted.TrySetResult();
                await slowGate.Task;
            });
            await bus.SubscribeAsync<FastEvent>(_ =>
            {
                fastDone.TrySetResult();
                return Task.CompletedTask;
            });

            await bus.PublishAsync(new SlowEvent { Source = "EventBusTest" });
            // Ensure the slow handler is actually in flight before the fast
            // event is published, so ordering cannot explain a pass.
            await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await bus.PublishAsync(new FastEvent { Source = "EventBusTest" });

            var completed = await Task.WhenAny(fastDone.Task, Task.Delay(TimeSpan.FromSeconds(3)));
            Assert.True(
                completed == fastDone.Task,
                "Fast event was not dispatched while a slow handler was still running: "
                + "the EventBus reader is blocked awaiting the slow event's handlers "
                + "(head-of-line blocking in ProcessEventsAsync).");
        }
        finally
        {
            slowGate.TrySetResult();
            bus.Dispose();
        }
    }

    [Fact]
    public async Task SlowHandler_DoesNotBlockLaterEvent_OfSameType()
    {
        var bus = new EventBus(NullLogger<EventBus>.Instance);
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            await bus.SubscribeAsync<SequencedEvent>(async evt =>
            {
                if (evt.Id == 1)
                {
                    slowStarted.TrySetResult();
                    await slowGate.Task;
                }
                else
                {
                    fastDone.TrySetResult();
                }
            });

            await bus.PublishAsync(new SequencedEvent { Id = 1, Source = "EventBusTest" });
            await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await bus.PublishAsync(new SequencedEvent { Id = 2, Source = "EventBusTest" });

            var completed = await Task.WhenAny(fastDone.Task, Task.Delay(TimeSpan.FromSeconds(3)));
            Assert.True(
                completed == fastDone.Task,
                "Second event of the same type was not dispatched while the first "
                + "event's handler was still running (head-of-line blocking).");
        }
        finally
        {
            slowGate.TrySetResult();
            bus.Dispose();
        }
    }

    [Fact]
    public async Task ConcurrentHandlerExecutions_NeverExceedFour_AndQueuedHandlersAllComplete()
    {
        var bus = new EventBus(NullLogger<EventBus>.Instance);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sync = new object();
        var started = 0;
        var completed = 0;
        var current = 0;
        var maxConcurrent = 0;

        try
        {
            await bus.SubscribeAsync<SequencedEvent>(async _ =>
            {
                var now = Interlocked.Increment(ref current);
                lock (sync)
                {
                    if (now > maxConcurrent) maxConcurrent = now;
                }
                Interlocked.Increment(ref started);
                try
                {
                    await gate.Task;
                }
                finally
                {
                    Interlocked.Increment(ref completed);
                    Interlocked.Decrement(ref current);
                }
            });

            for (var i = 0; i < 8; i++)
            {
                await bus.PublishAsync(new SequencedEvent { Id = i, Source = "EventBusTest" });
            }

            // Wait until the cap is saturated, then prove no 5th handler starts.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (Volatile.Read(ref started) < 4)
            {
                Assert.True(DateTime.UtcNow < deadline,
                    "Only " + Volatile.Read(ref started) + " handlers started within 5s; expected the 4-handler cap to saturate.");
                await Task.Delay(20);
            }

            await Task.Delay(300);
            Assert.Equal(4, Volatile.Read(ref started));
            lock (sync)
            {
                Assert.True(maxConcurrent <= 4, $"Observed {maxConcurrent} concurrent handlers, cap is 4.");
            }

            gate.TrySetResult();

            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (Volatile.Read(ref completed) < 8)
            {
                Assert.True(DateTime.UtcNow < deadline,
                    "Only " + Volatile.Read(ref completed) + " of 8 queued handlers completed within 5s of release.");
                await Task.Delay(20);
            }

            Assert.Equal(8, Volatile.Read(ref completed));
            lock (sync)
            {
                Assert.Equal(4, maxConcurrent);
            }
        }
        finally
        {
            gate.TrySetResult();
            bus.Dispose();
        }
    }

    [Fact]
    public async Task ThrowingHandler_IsCounted_AndDoesNotBlockLaterEvents()
    {
        var metrics = new MetricsRegistry();
        var bus = new EventBus(NullLogger<EventBus>.Instance, metrics);
        var fastDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            await bus.SubscribeAsync<SlowEvent>(_ => throw new InvalidOperationException("boom"));
            await bus.SubscribeAsync<FastEvent>(_ =>
            {
                fastDone.TrySetResult();
                return Task.CompletedTask;
            });

            await bus.PublishAsync(new SlowEvent { Source = "EventBusTest" });
            await bus.PublishAsync(new FastEvent { Source = "EventBusTest" });

            // Later event still dispatches despite the throwing handler.
            await fastDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // The failure is counted as handler_errors, as before.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (metrics.GetSnapshot().GetCounterSum("handler_errors") < 1)
            {
                Assert.True(DateTime.UtcNow < deadline, "Throwing handler was never counted in handler_errors metrics.");
                await Task.Delay(20);
            }
        }
        finally
        {
            bus.Dispose();
        }
    }

    [Fact]
    public async Task Dispose_WithHandlerInFlight_CompletesWithoutDeadlock()
    {
        var bus = new EventBus(NullLogger<EventBus>.Instance);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await bus.SubscribeAsync<SlowEvent>(async _ =>
        {
            started.TrySetResult();
            await gate.Task;
        });

        await bus.PublishAsync(new SlowEvent { Source = "EventBusTest" });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Dispose with a handler still in flight (it blocks on its bounded
        // wait for the processing task). Releasing the gate lets the drain
        // finish; Dispose must return promptly, without deadlock or throwing.
        var disposeTask = Task.Run(() => bus.Dispose());
        await Task.Delay(300);
        gate.TrySetResult();

        await disposeTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(disposeTask.IsCompletedSuccessfully);
    }
}
