using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TwitchLib.EventSub.Websockets;
using TwitchLib.EventSub.Websockets.Extensions;
using VyralBot.Core.Services.EventBus;
using VyralBot.Data;
using VyralBot.Data.Entities;
using VyralBot.Integrations.Twitch;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #112 (held follow-up from PR #59 review): the
/// <c>IncrementCounterAsync</c> gate (<see cref="SemaphoreSlim"/>) can be
/// disposed while a <c>WaitAsync</c> is queued, while the holder is
/// mid read-modify-write, or by a call that arrives after
/// <see cref="TwitchEventSubService.Dispose"/>. The gate acquire sat
/// outside the helper's try/catch and the <c>Release()</c> in its finally
/// was unguarded, so an <see cref="ObjectDisposedException"/> escaped
/// <c>IncrementCounterAsync</c> (only caught upstream by
/// <c>SafeHandleAsync</c>, losing the follow/subscribe publish that
/// follows the increment), or queued waiters were never woken at all.
///
/// Fixed contract (any valid fix strategy must satisfy it):
///  - no exception escapes <c>IncrementCounterAsync</c> across Dispose —
///    increments either complete or are logged-and-skipped;
///  - the #55 serialization semantics are preserved (gate held across
///    the read-modify-write, publishing outside the gate — publishing is
///    covered by TwitchCounterConcurrencyTests).
///
/// The fake below blocks counter reads on a TCS until the test releases
/// them, so at Dispose time the test deterministically has one holder
/// inside the read-modify-write and 19 increments queued on the gate —
/// no timing races in the setup.
///
/// Issue #227: the follow-up reads/writes no longer stretch the window
/// with Task.Delay(10/5) and completion is no longer raced against a
/// 10s wall-clock deadline — under full-suite parallel load a legitimately
/// delayed thread-pool continuation could outlive 10s and flake the
/// test. The only timeouts left are 60s diagnostic backstops (same
/// pattern as the #212 TimerGating deflake); the gate release in each
/// test's finally keeps a failing test from leaving handlers blocked
/// (per-test isolation).
/// </summary>
public class TwitchCounterDisposeRaceTests
{
    private const int ConcurrentEvents = 20;
    private const int InitialFollowers = 100;

    /// <summary>Diagnostic backstop only — completion is signal-gated, never deadline-gated.</summary>
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// In-memory IDataService (interface reimplementation over
    /// Wave2TestDataService, same pattern as CounterRaceDataService).
    /// Every counter read snapshots under the lock and then awaits
    /// <see cref="ReleaseFirstGet"/>: before release, the single gate
    /// holder is blocked inside the read-modify-write (signalled via
    /// <see cref="FirstGetEntered"/>) and queued increments never reach
    /// a read; after release, reads observe the completed gate and
    /// proceed without blocking.
    /// </summary>
    private sealed class BlockingCounterDataService : Wave2TestDataService, IDataService
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase)
        {
            ["twitch-followercount"] = InitialFollowers.ToString(),
            ["twitch-subscribercount"] = "50"
        };

        public TaskCompletionSource<object?> FirstGetEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<object?> ReleaseFirstGet { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string? SnapshotValue(string name)
        {
            lock (_gate)
            {
                return _values.TryGetValue(name, out var value) ? value : null;
            }
        }

        public new async Task<Variable?> GetVariableByNameAsync(string name)
        {
            string? snapshot;
            lock (_gate)
            {
                snapshot = _values.TryGetValue(name, out var value) ? value : null;
            }

            // Holder-inside-RMW signal: the production gate is held and
            // this read will not return until the test releases it.
            FirstGetEntered.TrySetResult(null);
            await ReleaseFirstGet.Task.ConfigureAwait(false);

            if (snapshot == null)
            {
                return null;
            }

            return new Variable
            {
                Id = name,
                Name = name,
                DisplayName = name,
                Category = "Twitch",
                Value = snapshot
            };
        }

        public new Task UpdateVariableValueAsync(string name, string? value)
        {
            lock (_gate)
            {
                _values[name] = value ?? string.Empty;
            }

            return Task.CompletedTask;
        }
    }

    private sealed class NoOpBus : IEventBus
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

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public bool HasEntryContaining(params string[] texts)
            => _entries.Any(e => texts.Any(t =>
                e.Message.Contains(t, StringComparison.OrdinalIgnoreCase)
                || (e.Exception?.Message.Contains(t, StringComparison.OrdinalIgnoreCase) ?? false)));

        public string Dump()
            => string.Join("\n", _entries.Select(e => $"{e.Level}: {e.Message} [{e.Exception?.Message}]"));

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _entries.Enqueue((logLevel, formatter(state, exception), exception));

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }

    [Fact]
    public async Task ConcurrentIncrements_DisposeMidFlight_NoThrowEscapes()
    {
        var data = new BlockingCounterDataService();
        var logger = new CapturingLogger<TwitchEventSubService>();
        var (service, provider) = CreateService(data, logger);
        var increment = IncrementCounterMethod();

        try
        {
            // Invoke synchronously: async methods run until their first
            // incomplete await, so after this loop the first increment is
            // deterministically blocked inside GetVariableByNameAsync
            // (holding the gate) and the other 19 are queued on WaitAsync.
            var tasks = new List<Task>();
            for (var i = 0; i < ConcurrentEvents; i++)
            {
                tasks.Add((Task)increment.Invoke(service, new object?[] { "twitch-followercount" })!);
            }

            await data.FirstGetEntered.Task.WaitAsync(SignalTimeout);

            // Dispose racing the in-flight holder (Release in finally) and
            // the 19 queued waiters (WaitAsync), then let the holder finish.
            service.Dispose();
            data.ReleaseFirstGet.TrySetResult(null);

            var all = Task.WhenAll(tasks);
            var winner = await Task.WhenAny(all, Task.Delay(SignalTimeout));
            Assert.True(winner == all,
                "increments did not complete after Dispose (queued WaitAsync never resolved). Statuses: "
                + string.Join(", ", tasks.Select(t => t.Status.ToString())));

            var faults = tasks.Where(t => t.IsFaulted)
                .Select(t => t.Exception?.GetBaseException().GetType().Name + ": " + t.Exception?.GetBaseException().Message)
                .ToList();
            Assert.True(faults.Count == 0,
                "ObjectDisposedException (or other fault) escaped IncrementCounterAsync across Dispose: "
                + string.Join(" | ", faults));

            // Each increment either completed or was logged-and-skipped;
            // the counter must be a sane value in between either way.
            var final = data.SnapshotValue("twitch-followercount");
            Assert.True(int.TryParse(final, out var finalCount)
                        && finalCount >= InitialFollowers
                        && finalCount <= InitialFollowers + ConcurrentEvents,
                $"counter ended at '{final}', outside [{InitialFollowers}, {InitialFollowers + ConcurrentEvents}]");
        }
        finally
        {
            data.ReleaseFirstGet.TrySetResult(null);
            service.Dispose();
            provider.Dispose();
        }
    }

    [Fact]
    public async Task IncrementAfterDispose_DoesNotThrow()
    {
        var data = new BlockingCounterDataService();
        var logger = new CapturingLogger<TwitchEventSubService>();
        var (service, provider) = CreateService(data, logger);
        var increment = IncrementCounterMethod();

        try
        {
            service.Dispose();

            var task = (Task)increment.Invoke(service, new object?[] { "twitch-followercount" })!;

            // Must complete (increment applied) or complete-with-logged-skip;
            // an ObjectDisposedException escaping here fails the test.
            await task.WaitAsync(SignalTimeout);

            Assert.Equal(TaskStatus.RanToCompletion, task.Status);

            var final = data.SnapshotValue("twitch-followercount");
            Assert.True(int.TryParse(final, out var finalCount)
                        && finalCount >= InitialFollowers
                        && finalCount <= InitialFollowers + 1,
                $"counter ended at '{final}', outside [{InitialFollowers}, {InitialFollowers + 1}]");

            if (finalCount == InitialFollowers)
            {
                // Skipped increments must be visible in the log, not silent.
                Assert.True(
                    logger.HasEntryContaining("twitch-followercount", "dispos"),
                    "increment after Dispose was skipped without any log entry. Log so far:\n" + logger.Dump());
            }
        }
        finally
        {
            // No-op on the passing path (a disposed increment never reads);
            // releases a hypothetically regressed post-dispose read so the
            // failure surfaces as the backstop timeout, not a hung suite.
            data.ReleaseFirstGet.TrySetResult(null);
            service.Dispose();
            provider.Dispose();
        }
    }

    // ----------------------------------------------------------------------
    // Helpers
    // ----------------------------------------------------------------------

    private static (TwitchEventSubService Service, ServiceProvider Provider) CreateService(
        BlockingCounterDataService data, CapturingLogger<TwitchEventSubService> logger)
    {
        var clientProvider = new ServiceCollection()
            .AddLogging()
            .AddTwitchLibEventSubWebsockets()
            .BuildServiceProvider();
        var client = clientProvider.GetRequiredService<EventSubWebsocketClient>();
        var service = new TwitchEventSubService(logger, new NoOpBus(), data, client);
        return (service, clientProvider);
    }

    private static MethodInfo IncrementCounterMethod()
        => typeof(TwitchEventSubService).GetMethod(
               "IncrementCounterAsync", BindingFlags.NonPublic | BindingFlags.Instance)
           ?? throw new InvalidOperationException(
               "IncrementCounterAsync moved — update the #112 tests");
}
