using System.Collections.Concurrent;
using System.Reflection;
using KickLib.Client.Models.Args;
using KickLib.Client.Models.Events.Channel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.EventBus.Events;
using VyralBot.Data;
using VyralBot.Integrations.Kick;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #64: <c>KickLibChatService.OnFollowersUpdated</c> fired a bare
/// <c>Task.Run</c> per Pusher follower-count event into
/// <c>UpdateVariableValueAsync("kick-followercount", …)</c> — a real SQLite
/// UPDATE. During a follow raid many tasks piled up on the thread pool
/// racing the same row, and an older count could land AFTER a newer one, so
/// the persisted <c>kick-followercount</c> visibly regressed. This is the
/// same unbounded/unordered class #54 removed from the chat-store path,
/// missed at this second site.
///
/// The contract under test (any serialisation that keeps the latest count
/// wins satisfies it):
///  - follower-count writes execute ONE at a time (max concurrency == 1),
///    never a <c>Task.Run</c> per event;
///  - writes land in arrival order — the persisted value ends at the LAST
///    count reported, never regressing to an older one;
///  - a faulting write is logged (<c>LogError</c>, same message as before)
///    and does not stop later counts from persisting.
/// </summary>
public class KickFollowerCountSerializationTests
{
    private const int BaseCount = 100;
    private const int EventCount = 10;

    // ------------------------------------------------------------------
    // Fakes
    // ------------------------------------------------------------------

    /// <summary>
    /// IDataService whose follower-count UPDATE latency DEcreases with the
    /// count value: if writes run concurrently, later (higher) counts land
    /// first and the oldest count is applied last — exactly the
    /// regression #64 describes. Records applied order + max concurrency.
    /// Interface reimplementation over the wave-2 fake (same pattern as
    /// TwitchCounterConcurrencyTests) so IDataService binds to the new member.
    /// </summary>
    private sealed class LatencyVariableDataService : Wave2TestDataService, IDataService
    {
        private readonly object _gate = new();
        private readonly List<int> _applied = new();
        private int _current;
        private int _maxConcurrent;
        private string? _stored;

        public int MaxConcurrent
        {
            get { lock (_gate) { return _maxConcurrent; } }
        }

        public string? StoredValue
        {
            get { lock (_gate) { return _stored; } }
        }

        public int[] AppliedSnapshot()
        {
            lock (_gate)
            {
                return _applied.ToArray();
            }
        }

        public new async Task UpdateVariableValueAsync(string name, string? value)
        {
            Assert.Equal("kick-followercount", name);
            var count = int.Parse(value!);
            var now = Interlocked.Increment(ref _current);
            lock (_gate)
            {
                if (now > _maxConcurrent) _maxConcurrent = now;
            }

            try
            {
                var latest = BaseCount + EventCount - 1;
                await Task.Delay((latest - count) * 25 + 5).ConfigureAwait(false);
                lock (_gate)
                {
                    _applied.Add(count);
                    _stored = value;
                }
            }
            finally
            {
                Interlocked.Decrement(ref _current);
            }
        }
    }

    /// <summary>Variable writes that fault on one specific count value.</summary>
    private sealed class FaultingVariableDataService : Wave2TestDataService, IDataService
    {
        private readonly object _gate = new();
        private readonly List<string> _applied = new();
        private string? _stored;

        public int FaultOnCount { get; init; }

        public string? StoredValue
        {
            get { lock (_gate) { return _stored; } }
        }

        public string[] AppliedSnapshot()
        {
            lock (_gate)
            {
                return _applied.ToArray();
            }
        }

        public new async Task UpdateVariableValueAsync(string name, string? value)
        {
            Assert.Equal("kick-followercount", name);
            await Task.Delay(5).ConfigureAwait(false);
            if (int.Parse(value!) == FaultOnCount)
            {
                throw new InvalidOperationException("variable store exploded");
            }

            lock (_gate)
            {
                _applied.Add(value!);
                _stored = value;
            }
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

        public bool HasErrorContaining(string text)
            => _entries.Any(e => e.Level >= LogLevel.Error
                                 && ((e.Exception?.Message.Contains(text) ?? false)
                                     || e.Message.Contains(text)));

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _entries.Enqueue((logLevel, formatter(state, exception), exception));

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }

    // ------------------------------------------------------------------
    // Behavioural: writes are serialised, latest count wins
    // ------------------------------------------------------------------

    [Fact]
    public async Task FollowerCountWrites_AreSerializedAndLatestWins()
    {
        var previousRouting = KickEventRouting.WebhookFollowsActive;
        KickEventRouting.WebhookFollowsActive = false;
        try
        {
            var data = new LatencyVariableDataService();
            using var service = new KickLibChatService(
                NullLogger<KickLibChatService>.Instance,
                data,
                new NoOpBus());

            var onFollowersUpdated = typeof(KickLibChatService).GetMethod(
                "OnFollowersUpdated", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException("OnFollowersUpdated moved — update the #64 tests");

            for (var i = 0; i < EventCount; i++)
            {
                onFollowersUpdated.Invoke(service, new object?[]
                {
                    null,
                    new FollowersUpdatedEventArgs
                    {
                        Data = new FollowersUpdatedEvent { FollowersCount = BaseCount + i }
                    }
                });
            }

            // Wait for the write path to go quiescent: a coalescing consumer
            // may persist fewer than EventCount writes, a serial queue all
            // of them — either way the applied sequence must never regress.
            await WaitUntilQuiescentAsync(() => data.AppliedSnapshot().Length, timeoutMs: 15000);

            var applied = data.AppliedSnapshot();
            Assert.NotEmpty(applied);
            Assert.Equal(1, data.MaxConcurrent);
            Assert.Equal(
                applied.OrderBy(x => x).ToArray(),
                applied);
            Assert.Equal(
                (BaseCount + EventCount - 1).ToString(),
                data.StoredValue);
        }
        finally
        {
            KickEventRouting.WebhookFollowsActive = previousRouting;
        }
    }

    // ------------------------------------------------------------------
    // Fault containment: a faulting write is logged and later counts persist
    // ------------------------------------------------------------------

    [Fact]
    public async Task FollowerCountWriteFault_IsLoggedAndLaterCountsPersist()
    {
        var previousRouting = KickEventRouting.WebhookFollowsActive;
        KickEventRouting.WebhookFollowsActive = false;
        try
        {
            var logger = new CapturingLogger<KickLibChatService>();
            var data = new FaultingVariableDataService { FaultOnCount = 1000 };
            using var service = new KickLibChatService(logger, data, new NoOpBus());

            var onFollowersUpdated = typeof(KickLibChatService).GetMethod(
                "OnFollowersUpdated", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException("OnFollowersUpdated moved — update the #64 tests");

            void Send(int count) => onFollowersUpdated.Invoke(service, new object?[]
            {
                null,
                new FollowersUpdatedEventArgs
                {
                    Data = new FollowersUpdatedEvent { FollowersCount = count }
                }
            });

            // Faulting count first; wait until the serial consumer has
            // actually attempted (and logged) it before sending later
            // counts — a coalescing consumer may legitimately skip an
            // intermediate pending value, so later sends are sequenced
            // after the fault rather than fired back-to-back.
            Send(1000);
            await WaitUntilAsync(
                () => logger.HasErrorContaining("kick-followercount"),
                timeoutMs: 10000);

            Send(1001);
            Send(1002);

            await WaitUntilAsync(
                () => data.StoredValue == "1002",
                timeoutMs: 10000);

            Assert.DoesNotContain("1000", data.AppliedSnapshot());
            Assert.Equal("1002", data.AppliedSnapshot().Last());
            Assert.True(logger.HasErrorContaining("kick-followercount"),
                "follower-count write fault was not logged");
        }
        finally
        {
            KickEventRouting.WebhookFollowsActive = previousRouting;
        }
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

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

    /// <summary>Returns once <paramref name="count"/> stops growing.</summary>
    private static async Task WaitUntilQuiescentAsync(Func<int> count, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        var lastCount = -1;
        var quietSince = DateTime.UtcNow;
        while (DateTime.UtcNow < deadline)
        {
            var current = count();
            if (current != lastCount)
            {
                lastCount = current;
                quietSince = DateTime.UtcNow;
            }
            else if (current > 0 && (DateTime.UtcNow - quietSince).TotalMilliseconds >= 400)
            {
                return;
            }

            await Task.Delay(10);
        }
    }
}
