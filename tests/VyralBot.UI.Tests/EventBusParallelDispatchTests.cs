using System.Diagnostics;
using System.IO;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Performance;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #13: EventBus reader loop awaited ProcessEventAsync serially, so one
/// slow handler head-of-line blocked every subsequent event. The reader must
/// dispatch events concurrently (still under the 4-handler semaphore cap).
/// </summary>
public class EventBusParallelDispatchTests
{
    private sealed record TestEvent : EventBase
    {
        public int Value { get; init; }
    }

    [Fact]
    public async Task SlowHandler_DoesNotBlock_NextEvent()
    {
        using var bus = new EventBus(NullLogger<EventBus>.Instance);

        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            bus.Subscribe<TestEvent>(async e =>
            {
                if (e.Value == 1)
                {
                    slowStarted.TrySetResult();
                    await slowGate.Task;
                }
                else if (e.Value == 2)
                {
                    fastCompleted.TrySetResult();
                }
            });

            await bus.PublishAsync(new TestEvent { Source = "test", Value = 1 });

            // Slow handler must be in flight before we publish the fast event.
            var started = await Task.WhenAny(slowStarted.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(slowStarted.Task, started);

            await bus.PublishAsync(new TestEvent { Source = "test", Value = 2 });

            // Fast event must complete while slow handler is still blocked.
            var completed = await Task.WhenAny(fastCompleted.Task, Task.Delay(TimeSpan.FromSeconds(3)));
            Assert.Same(fastCompleted.Task, completed);
        }
        finally
        {
            slowGate.TrySetResult();
        }
    }

    [Fact]
    public async Task ConcurrentHandlers_NeverExceedFour_AndAllCompleteAfterRelease()
    {
        using var bus = new EventBus(NullLogger<EventBus>.Instance);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateLock = new object();
        var started = 0;
        var completed = 0;
        var current = 0;
        var maxConcurrent = 0;

        bus.Subscribe<TestEvent>(async e =>
        {
            var now = Interlocked.Increment(ref current);
            lock (gateLock)
            {
                if (now > maxConcurrent)
                {
                    maxConcurrent = now;
                }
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

        try
        {
            for (var i = 0; i < 10; i++)
            {
                await bus.PublishAsync(new TestEvent { Source = "test", Value = i });
            }

            // Poll until all 10 dispatches are launched (issue #228): the reader
            // has drained the channel and queued every handler task behind the
            // semaphore, so an over-eager 5th start would already be counted in
            // `started`. A fixed sleep to "give it a chance" flakes under load.
            var deadline = DateTime.UtcNow.AddSeconds(10);
            var saturated = false;
            while (DateTime.UtcNow < deadline)
            {
                if (Volatile.Read(ref started) == 4 && InFlightDispatchCount(bus) == 10)
                {
                    saturated = true;
                    break;
                }

                await Task.Delay(10);
            }

            Assert.True(saturated,
                $"precondition: cap saturation never observed within 10s (started={Volatile.Read(ref started)}, inFlight={InFlightDispatchCount(bus)})");

            Assert.Equal(4, Volatile.Read(ref started));
            lock (gateLock)
            {
                Assert.Equal(4, maxConcurrent);
            }
        }
        finally
        {
            gate.TrySetResult();
        }

        await WaitUntilAsync(() => Volatile.Read(ref completed) >= 10, timeoutMs: 5000);
        Assert.Equal(10, Volatile.Read(ref completed));
        lock (gateLock)
        {
            Assert.True(maxConcurrent <= 4, $"Observed {maxConcurrent} concurrent handlers, cap is 4");
        }
    }

    [Fact]
    public async Task ThrowingHandler_IsCounted_AndDoesNotBlockLaterEvents()
    {
        var registry = new MetricsRegistry();
        using var bus = new EventBus(NullLogger<EventBus>.Instance, registry);
        var goodCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        bus.Subscribe<TestEvent>(e =>
        {
            if (e.Value == 1)
            {
                throw new InvalidOperationException("boom");
            }

            goodCompleted.TrySetResult();
            return Task.CompletedTask;
        });

        await bus.PublishAsync(new TestEvent { Source = "test", Value = 1 });
        await bus.PublishAsync(new TestEvent { Source = "test", Value = 2 });

        var completed = await Task.WhenAny(goodCompleted.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(goodCompleted.Task, completed);

        await WaitUntilAsync(
            () => registry.GetSnapshot().GetCounter("EventBus", "handler_errors") >= 1,
            timeoutMs: 5000);
        Assert.Equal(1, registry.GetSnapshot().GetCounter("EventBus", "handler_errors"));
    }

    [Fact]
    public async Task Dispose_WithHandlerInFlight_ReturnsWithinBoundedWait_WithoutThrowing()
    {
        var bus = new EventBus(NullLogger<EventBus>.Instance);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // #317 item 3: signal-gated handler completion (see wait below).
        // The counter stays as the exact-total assertion; the TCS is set
        // in the same finally, after the increment, so awaiting it
        // happens-after the counter write (writer's own synchronization).
        var handlerCompleted = 0;
        var handlerCompletedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        bus.Subscribe<TestEvent>(async e =>
        {
            started.TrySetResult();
            try
            {
                await gate.Task;
            }
            finally
            {
                Interlocked.Increment(ref handlerCompleted);
                handlerCompletedSignal.TrySetResult();
            }
        });

        await bus.PublishAsync(new TestEvent { Source = "test", Value = 1 });
        var startedTask = await Task.WhenAny(started.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(started.Task, startedTask);

        var sw = Stopwatch.StartNew();
        bus.Dispose();
        sw.Stop();

        // Existing disposal waits at most 5s for the processing loop, then returns.
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"Dispose took {sw.Elapsed}");

        // Releasing the stranded handler afterwards must not crash the process
        // (no semaphore release on a disposed semaphore escaping a task).
        // #317 item 3: signal-gated completion — await the handler's own
        // TCS (set in its finally, after the counter increment) instead
        // of the old silent 5s WaitUntilAsync poll bound on
        // `handlerCompleted`. The 5s WaitAsync below is a diagnostic
        // backstop only (a hung handler fails the test with
        // TimeoutException instead of hanging the suite); correctness
        // waits on the signal, not the clock.
        gate.TrySetResult();
        await handlerCompletedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref handlerCompleted));

        // Second Dispose is a no-op (via `using var` pattern equivalent).
        bus.Dispose();
    }

    /// <summary>
    /// #317 item 3 source pin: the dispose test's handler-completion wait
    /// stays signal-gated (TCS set by the handler writer, after its
    /// counter increment) and does not regress to the silent 5s
    /// WaitUntilAsync poll on the counter that #294 left behind.
    /// </summary>
    [Fact]
    public void DisposeTest_HandlerCompletionWait_StaysSignalGated()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException("Could not locate the repo root from " + AppContext.BaseDirectory);
        var source = File.ReadAllText(Path.Combine(
            root, "tests", "VyralBot.UI.Tests", "EventBusParallelDispatchTests.cs"));

        Assert.Contains("handlerCompletedSignal.Task.WaitAsync", source);
        Assert.Contains("handlerCompletedSignal.TrySetResult()", source);
        // Split literal: this pin's own source must not contain the
        // forbidden contiguous spelling it searches for.
        Assert.DoesNotContain(
            "WaitUntilAsync(() => Volatile.Read(ref handler" + "Completed)", source);
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, "VyralBot/src/VyralBot.Integrations/Discord/DiscordService.cs");
                if (File.Exists(candidate))
                    return dir.FullName;

                dir = dir.Parent;
            }
        }

        return null;
    }

    private static int InFlightDispatchCount(EventBus bus)
    {
        var field = typeof(EventBus).GetField("_inFlightDispatches", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_inFlightDispatches not found — update the #13/#228 tests");
        return ((HashSet<Task>)field.GetValue(bus)!).Count;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }
    }
}
