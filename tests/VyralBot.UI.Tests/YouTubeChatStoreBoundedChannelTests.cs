using System.Collections.Concurrent;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Models;
using VyralBot.Core.Services.Chat;
using VyralBot.Core.Services.EventBus;
using VyralBot.Data.Entities;
using VyralBot.Integrations.YouTube;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #63: YouTube is the last chat path #61 didn't fix.
///  - <c>ProcessChatMessageAsync</c> awaits <c>_chatMessageStore.AddAsync</c>
///    (a SQLite INSERT) inline inside the serial per-item loop in
///    <c>PollMessagesAsync</c>, so every message in a batch waits on disk I/O
///    before the next is published and before the next poll; a slow/locked DB
///    stretches polling and delays chat. Twitch/Kick got a bounded DropOldest
///    channel consumer (capacity 1024) in #61.
///  - <c>_httpClient = new HttpClient()</c> inherits the 100s default timeout;
///    most call sites pass no CancellationToken, so one stalled Google response
///    freezes polling/disconnect for ~100s. The fix constructs the client with
///    an explicit 15s Timeout so every path is time-bounded.
///
/// These tests invoke the private <c>ProcessChatMessageAsync</c> via reflection
/// (same approach as <see cref="EventBusPublishOrderingTests"/>) with a gated
/// store: pre-fix, processing cannot complete until the store write is
/// released (poll path blocked on disk I/O); post-fix it returns promptly —
/// the write is only enqueued to the bounded channel consumer.
/// </summary>
public class YouTubeChatStoreBoundedChannelTests
{
    // ------------------------------------------------------------------
    // Fakes
    // ------------------------------------------------------------------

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

    private static int ExtractSeq(IEvent evt)
    {
        var message = evt.GetType().GetProperty("Message")?.GetValue(evt) as string
            ?? throw new InvalidOperationException($"No Message on {evt.GetType().Name}");
        return int.Parse(message.AsSpan(4));
    }

    /// <summary>Store that blocks every write on a gate until released.</summary>
    private sealed class GatedStore : IChatMessageStore
    {
        private readonly object _gate = new();
        private readonly List<int> _completions = new();

        public TaskCompletionSource FirstEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int[] CompletionsSnapshot()
        {
            lock (_gate)
            {
                return _completions.ToArray();
            }
        }

        public async Task<bool> AddAsync(string platform, string channel, IEvent evt)
        {
            var seq = ExtractSeq(evt);
            FirstEntered.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            lock (_gate)
            {
                _completions.Add(seq);
            }

            return true;
        }

        public Task<IReadOnlyList<IEvent>> GetRecentAsync(string platform, string channel, int limit = 200)
            => Task.FromResult<IReadOnlyList<IEvent>>(Array.Empty<IEvent>());

        public Task DeleteAsync(string platform, string channel) => Task.CompletedTask;
    }

    /// <summary>Store that faults on seq 0 and records every later write.</summary>
    private sealed class FaultOnFirstStore : IChatMessageStore
    {
        private readonly object _gate = new();
        private readonly List<int> _completions = new();

        public int[] CompletionsSnapshot()
        {
            lock (_gate)
            {
                return _completions.ToArray();
            }
        }

        public async Task<bool> AddAsync(string platform, string channel, IEvent evt)
        {
            var seq = ExtractSeq(evt);
            await Task.Yield();
            if (seq == 0)
            {
                throw new InvalidOperationException("chat store exploded");
            }

            lock (_gate)
            {
                _completions.Add(seq);
            }

            return true;
        }

        public Task<IReadOnlyList<IEvent>> GetRecentAsync(string platform, string channel, int limit = 200)
            => Task.FromResult<IReadOnlyList<IEvent>>(Array.Empty<IEvent>());

        public Task DeleteAsync(string platform, string channel) => Task.CompletedTask;
    }

    /// <summary>
    /// Store whose write latency DEcreases with sequence number and which
    /// records max concurrency: with one consumer, completion order equals
    /// arrival order and max concurrency is 1 regardless of latencies.
    /// </summary>
    private sealed class SequencedLatencyStore : IChatMessageStore
    {
        private const int Count = 10;
        private readonly object _gate = new();
        private readonly List<int> _completions = new();
        private int _current;
        private int _maxConcurrent;

        public int[] CompletionsSnapshot()
        {
            lock (_gate)
            {
                return _completions.ToArray();
            }
        }

        public int MaxConcurrent
        {
            get { lock (_gate) { return _maxConcurrent; } }
        }

        public async Task<bool> AddAsync(string platform, string channel, IEvent evt)
        {
            var seq = ExtractSeq(evt);
            var now = Interlocked.Increment(ref _current);
            lock (_gate)
            {
                if (now > _maxConcurrent) _maxConcurrent = now;
            }

            try
            {
                await Task.Delay((Count - seq) * 20).ConfigureAwait(false);
                lock (_gate)
                {
                    _completions.Add(seq);
                }

                return true;
            }
            finally
            {
                Interlocked.Decrement(ref _current);
            }
        }

        public Task<IReadOnlyList<IEvent>> GetRecentAsync(string platform, string channel, int limit = 200)
            => Task.FromResult<IReadOnlyList<IEvent>>(Array.Empty<IEvent>());

        public Task DeleteAsync(string platform, string channel) => Task.CompletedTask;
    }

    /// <summary>Instant store that just records the seqs it received.</summary>
    private sealed class RecordingStore : IChatMessageStore
    {
        private readonly object _gate = new();
        private readonly List<int> _received = new();

        public int[] ReceivedSnapshot()
        {
            lock (_gate)
            {
                return _received.ToArray();
            }
        }

        public Task<bool> AddAsync(string platform, string channel, IEvent evt)
        {
            lock (_gate)
            {
                _received.Add(ExtractSeq(evt));
            }

            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<IEvent>> GetRecentAsync(string platform, string channel, int limit = 200)
            => Task.FromResult<IReadOnlyList<IEvent>>(Array.Empty<IEvent>());

        public Task DeleteAsync(string platform, string channel) => Task.CompletedTask;
    }

    private sealed class CapturingLogger63<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public bool HasWarningContaining(string text)
            => _entries.Any(e => e.Level == LogLevel.Warning
                                 && ((e.Exception?.Message.Contains(text) ?? false)
                                     || e.Message.Contains(text)));

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _entries.Enqueue((logLevel, formatter(state, exception), exception));

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static MethodInfo ProcessMethod()
        => typeof(YouTubeChatService).GetMethod(
               "ProcessChatMessageAsync", BindingFlags.NonPublic | BindingFlags.Instance)
           ?? throw new InvalidOperationException("ProcessChatMessageAsync moved — update the #63 tests");

    private static Task ProcessOneAsync(YouTubeChatService service, string id, string text)
    {
        var json = $$"""
            {
              "id": "{{id}}",
              "snippet": {
                "type": "textMessageEvent",
                "publishedAt": "2026-01-01T00:00:00Z",
                "textMessageDetails": { "messageText": "{{text}}" }
              },
              "authorDetails": {
                "displayName": "alice",
                "channelId": "chan1",
                "profileImageUrl": "",
                "isChatModerator": false,
                "isChatOwner": false,
                "isChatSponsor": false
              }
            }
            """;
        using var doc = JsonDocument.Parse(json);
        var item = doc.RootElement.Clone();
        return (Task)ProcessMethod().Invoke(service, new object[] { item })!;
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

    // ------------------------------------------------------------------
    // (1) Inline store write blocks the poll path
    // ------------------------------------------------------------------

    [Fact]
    public async Task YouTubeProcessChatMessage_DoesNotBlockOnGatedStoreWrite()
    {
        var store = new GatedStore();
        using var service = new YouTubeChatService(
            NullLogger<YouTubeChatService>.Instance,
            new Wave2TestDataService(),
            new NoOpBus(),
            chatMessageStore: store);

        // Pre-fix: ProcessChatMessageAsync awaits AddAsync inline, so this
        // cannot complete while the store gate is held — every message in
        // the poll batch waits on disk I/O before the next is processed.
        var first = ProcessOneAsync(service, "msg1", "seq-00");
        var winner = await Task.WhenAny(first, Task.Delay(TimeSpan.FromSeconds(3)));
        if (winner != first)
        {
            // Unblock so the orphaned awaited write can finish and Dispose
            // cannot hang, then report the failure on the actual reason.
            store.Release.TrySetResult();
            await first;
            Assert.Fail(
                "ProcessChatMessageAsync blocked on the gated store write for >3s — " +
                "store writes are awaited inline on the poll path instead of being " +
                "enqueued to a bounded consumer (#63).");
        }

        await first;
        await store.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // A second message must also process (publish) while the first store
        // write is still gated.
        var second = ProcessOneAsync(service, "msg2", "seq-01");
        var winner2 = await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(3)));
        if (winner2 != second)
        {
            store.Release.TrySetResult();
            await second;
            Assert.Fail(
                "Second ProcessChatMessageAsync blocked on the gated store write — " +
                "the poll loop cannot publish the next message until SQLite returns (#63).");
        }

        await second;

        store.Release.TrySetResult();
        await WaitUntilAsync(() => store.CompletionsSnapshot().Length >= 2, timeoutMs: 10000);

        Assert.Equal(new[] { 0, 1 }, store.CompletionsSnapshot());
    }

    // ------------------------------------------------------------------
    // (2) HttpClient inherits the 100s default timeout
    // ------------------------------------------------------------------

    [Fact]
    public void YouTubeHttpClient_HasExplicitShortTimeout()
    {
        using var service = new YouTubeChatService(
            NullLogger<YouTubeChatService>.Instance,
            new Wave2TestDataService(),
            new NoOpBus());

        var field = typeof(YouTubeChatService).GetField(
                        "_httpClient", BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? throw new InvalidOperationException("_httpClient field moved — update the #63 tests");
        var httpClient = (HttpClient)field.GetValue(service)!;

        Assert.Equal(TimeSpan.FromSeconds(15), httpClient.Timeout);
    }

    private static void SetYoutubeChatEnabled(YouTubeChatService service, bool enabled)
    {
        var field = typeof(YouTubeChatService).GetField(
                        "_platform", BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? throw new InvalidOperationException("_platform field moved — update the #63 tests");
        field.SetValue(service, new Platform { Name = "YouTube", YoutubeChatEnabled = enabled });
    }

    // ------------------------------------------------------------------
    // Burst below capacity: serial consumer, arrival order, concurrency 1
    // ------------------------------------------------------------------

    [Fact]
    public async Task YouTubeStoreWrites_AreSerializedInArrivalOrder()
    {
        var store = new SequencedLatencyStore();
        using var service = new YouTubeChatService(
            NullLogger<YouTubeChatService>.Instance,
            new Wave2TestDataService(),
            new NoOpBus(),
            chatMessageStore: store);

        for (var i = 0; i < 10; i++)
        {
            await ProcessOneAsync(service, $"msg{i}", $"seq-{i:D2}");
        }

        await WaitUntilAsync(() => store.CompletionsSnapshot().Length >= 10, timeoutMs: 15000);

        Assert.Equal(Enumerable.Range(0, 10).ToArray(), store.CompletionsSnapshot());
        Assert.Equal(1, store.MaxConcurrent);
    }

    // ------------------------------------------------------------------
    // Sustained overload: oldest pending writes dropped, producers never
    // block while the consumer is stuck in a store write (mirrors #61).
    // ------------------------------------------------------------------

    [Fact]
    public async Task YouTubeStoreWrites_UnderOverload_DropOldestPendingWithoutBlocking()
    {
        const int total = 1100; // capacity (1024) + in-flight (1) + overflow (75 dropped)
        var store = new GatedStore();
        using var service = new YouTubeChatService(
            NullLogger<YouTubeChatService>.Instance,
            new Wave2TestDataService(),
            new NoOpBus(),
            chatMessageStore: store);

        // First write occupies the single consumer and blocks in the store.
        await ProcessOneAsync(service, "msg0", "seq-0000");
        await store.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Flood past capacity: every enqueue must return immediately even
        // though the consumer is blocked.
        for (var i = 1; i < total; i++)
        {
            await ProcessOneAsync(service, $"msg{i}", $"seq-{i:D4}");
        }

        store.Release.TrySetResult();
        await WaitUntilAsync(() => store.CompletionsSnapshot().Length >= 1025, timeoutMs: 15000);

        var completions = store.CompletionsSnapshot();
        Assert.Equal(1025, completions.Length); // 1 in-flight + 1024 queued; 75 dropped
        Assert.Equal(0, completions[0]);
        Assert.Contains(total - 1, completions); // newest retained under DropOldest
        Assert.DoesNotContain(1, completions); // oldest queued dropped first
        Assert.Equal(completions.OrderBy(x => x).ToArray(), completions); // still arrival order
    }

    // ------------------------------------------------------------------
    // Dispose: completes/cancels the consumer promptly even while a store
    // write is stuck — no shutdown hang, no waiting on the consumer.
    // ------------------------------------------------------------------

    [Fact]
    public async Task YouTubeDispose_DoesNotHangWhileStoreWriteGated()
    {
        var store = new GatedStore();
        var service = new YouTubeChatService(
            NullLogger<YouTubeChatService>.Instance,
            new Wave2TestDataService(),
            new NoOpBus(),
            chatMessageStore: store);

        try
        {
            await ProcessOneAsync(service, "msg1", "seq-00");
            await store.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var disposeTask = Task.Run(service.Dispose);
            var winner = await Task.WhenAny(disposeTask, Task.Delay(TimeSpan.FromSeconds(5)));

            Assert.True(winner == disposeTask,
                "Dispose hung (>5s) waiting on the gated store consumer — shutdown must not wait for the store loop (#63).");
            await disposeTask;
        }
        finally
        {
            // Let the stuck write unwind so the discarded consumer can end.
            store.Release.TrySetResult();
            service.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // YoutubeChatEnabled gating preserved: disabled => no store write,
    // enabled => the write is enqueued and lands.
    // ------------------------------------------------------------------

    [Fact]
    public async Task YouTubeChatEnabled_GatesStoreWrites()
    {
        var store = new RecordingStore();
        using var service = new YouTubeChatService(
            NullLogger<YouTubeChatService>.Instance,
            new Wave2TestDataService(),
            new NoOpBus(),
            chatMessageStore: store);

        SetYoutubeChatEnabled(service, enabled: false);
        await ProcessOneAsync(service, "msg-disabled", "seq-00");

        // FIFO sentinel instead of a fixed sleep (#228): the store consumer
        // drains its channel in order, so once the enabled message (seq-01)
        // has landed, every item enqueued before it — including the
        // disabled one, had gating wrongly let it through — has already
        // been processed. Exact-sequence assertion below therefore proves
        // the disabled write never landed.
        SetYoutubeChatEnabled(service, enabled: true);
        await ProcessOneAsync(service, "msg-enabled", "seq-01");
        await WaitUntilAsync(() => store.ReceivedSnapshot().Length >= 1, timeoutMs: 10000);

        Assert.Equal(new[] { 1 }, store.ReceivedSnapshot());
    }

    // ------------------------------------------------------------------
    // Fault logging guard: a faulting write is LogWarning'd (as today) and
    // does not stop later writes. Passes pre-fix inline too — this pins the
    // behaviour the consumer must preserve when the write moves off-path.
    // ------------------------------------------------------------------

    [Fact]
    public async Task YouTubeStoreFault_IsLoggedAsWarningAndLaterWritesContinue()
    {
        var logger = new CapturingLogger63<YouTubeChatService>();
        var store = new FaultOnFirstStore();
        using var service = new YouTubeChatService(
            logger,
            new Wave2TestDataService(),
            new NoOpBus(),
            chatMessageStore: store);

        for (var i = 0; i < 3; i++)
        {
            await ProcessOneAsync(service, $"msg{i}", $"seq-{i:D2}");
        }

        await WaitUntilAsync(
            () => store.CompletionsSnapshot().Length >= 2
                  && logger.HasWarningContaining("chat store exploded"),
            timeoutMs: 10000);

        Assert.Equal(new[] { 1, 2 }, store.CompletionsSnapshot());
        Assert.True(logger.HasWarningContaining("chat store exploded"),
            "store fault was not logged at Warning (current behaviour to preserve)");
        Assert.True(logger.HasWarningContaining("Failed to store YouTube chat message"),
            "store fault log lost the existing 'Failed to store YouTube chat message' template");
    }
}
