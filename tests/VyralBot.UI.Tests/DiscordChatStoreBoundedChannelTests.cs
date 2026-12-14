using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Models;
using VyralBot.Core.Services.Chat;
using VyralBot.Core.Services.EventBus;
using VyralBot.Integrations.Discord;
using VyralBot.Integrations.Discord.Events;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #90: Discord is the only platform whose chat persistence still runs
/// inline on the display path. <c>ChatViewModel.OnDiscordChatMessageReceivedAsync</c>
/// awaits <c>_chatStore.AddAsync("Discord", ...)</c> (a SQLite INSERT) before
/// the UI add, so a slow/locked DB delays or stalls the Discord message
/// appearing in chat. Twitch/Kick (#54/#61) and YouTube (#63) instead enqueue
/// to a bounded DropOldest channel drained serially in arrival order by ONE
/// background consumer (<c>StoreWritesLoopAsync</c>); the message callback
/// only does a non-blocking TryWrite.
/// Contract pinned here (mirrors <see cref="ChatStoreBoundedChannelTests"/>
/// and <see cref="YouTubeChatStoreBoundedChannelTests"/>):
///  - writes are serialized in arrival order (max store concurrency == 1);
///  - under sustained overload the oldest PENDING write is dropped and the
///    enqueue never blocks while the consumer is stuck in a store write;
///  - a faulting write is logged (Warning, the template the inline VM write
///    used today) and the consumer continues with the next message;
///  - Dispose completes/cancels the consumer promptly without waiting for a
///    stuck store write (no shutdown hang);
///  - source pins: no inline awaited Discord store write remains in
///    ChatViewModel, and DiscordService owns the bounded DropOldest channel,
///    the TryWrite enqueue (<c>SafeStoreAsync</c>, enqueue-only), and the
///    single <c>StoreWritesLoopAsync</c> consumer, called from the message
///    callback.
/// The SocketMessage gateway handler cannot be faked without a live
/// Discord.Net client (see DiscordSafePublishTests), so the behavioural pins
/// drive the same private SafeStoreAsync(discordEvent) enqueue the callback
/// uses, via reflection — and construct DiscordService through whichever
/// constructor accepts an IChatMessageStore, so these tests compile and fail
/// on the pre-fix code (no such constructor / channel exists yet).
/// </summary>
public class DiscordChatStoreBoundedChannelTests
{
    private const int MessageCount = 10;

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
        // Format: "seq-07" / "seq-0007"
        return int.Parse(message.AsSpan(4));
    }

    /// <summary>
    /// Store whose write latency DEcreases with sequence number: if writes
    /// run concurrently, later messages finish first; if a single consumer
    /// serializes them, completion order equals arrival order regardless.
    /// Also records the max number of simultaneously-executing writes.
    /// </summary>
    private sealed class SequencedLatencyStore : IChatMessageStore
    {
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
                // Earlier messages are slower: concurrency => reversed order.
                await Task.Delay((MessageCount - seq) * 20).ConfigureAwait(false);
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

    /// <summary>
    /// Store that blocks every write on a gate until released, signalling
    /// when the first write is entered. With a single consumer, flooding
    /// past capacity while blocked must drop the oldest QUEUED writes.
    /// </summary>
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

    private sealed class CapturingLogger90<T> : ILogger<T>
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
    // Construction / enqueue helpers (reflection over the #90 surface so
    // the tests compile pre-fix and fail for the missing-feature reason)
    // ------------------------------------------------------------------

    /// <summary>
    /// Builds a DiscordService wired to <paramref name="store"/> through
    /// whichever public constructor accepts an IChatMessageStore (the #90
    /// fix adds one, mirroring Twitch/Kick/YouTube's optional trailing
    /// parameter). Throws — failing the test — when no such constructor
    /// exists, i.e. pre-fix, when DiscordService has no store at all and
    /// ChatViewModel persists inline instead.
    /// </summary>
    private static DiscordService CreateService(ILogger<DiscordService> logger, IChatMessageStore store)
    {
        foreach (var ctor in typeof(DiscordService).GetConstructors())
        {
            var parameters = ctor.GetParameters();
            if (!parameters.Any(p => p.ParameterType == typeof(IChatMessageStore)))
            {
                continue;
            }

            var args = parameters.Select(p =>
            {
                if (p.ParameterType == typeof(ILogger<DiscordService>)) return (object?)logger;
                if (p.ParameterType == typeof(IChatMessageStore)) return (object?)store;
                if (p.ParameterType == typeof(IEventBus)) return (object?)new NoOpBus();
                if (p.ParameterType.Name.EndsWith("DataService")) return (object?)new Wave2TestDataService();
                return p.HasDefaultValue ? p.DefaultValue : null;
            }).ToArray();

            return (DiscordService)ctor.Invoke(args);
        }

        throw new InvalidOperationException(
            "DiscordService has no constructor accepting an IChatMessageStore — " +
            "the bounded DropOldest store consumer (#90, mirroring Twitch/Kick/YouTube) " +
            "has not been ported to the DiscordService/DiscordBotManager path yet; " +
            "ChatViewModel still awaits the SQLite store inline before the UI add.");
    }

    /// <summary>
    /// Invokes the private enqueue the Discord message callback must use:
    /// SafeStoreAsync(DiscordChatMessageEvent) — a void, non-blocking
    /// TryWrite enqueue (Twitch/YouTube shape). Throws — failing the test —
    /// when the method does not exist (pre-fix).
    /// </summary>
    private static void SafeStore(DiscordService service, DiscordChatMessageEvent evt)
    {
        var method = typeof(DiscordService)
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Instance)
            .FirstOrDefault(m => m.Name == "SafeStoreAsync"
                                 && m.GetParameters().Length == 1
                                 && m.GetParameters()[0].ParameterType == typeof(DiscordChatMessageEvent))
            ?? throw new InvalidOperationException(
                "DiscordService.SafeStoreAsync(DiscordChatMessageEvent) is missing — " +
                "the message callback has no enqueue-only store path (#90).");

        method.Invoke(service, new object[] { evt });
    }

    private static DiscordChatMessageEvent SeqEvent(int seq, int width = 2) => new()
    {
        Source = "Discord",
        Channel = "general",
        Username = "alice",
        Message = "seq-" + seq.ToString().PadLeft(width, '0'),
    };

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
    // Behavioural: writes are serialized in arrival order, concurrency 1
    // ------------------------------------------------------------------

    [Fact]
    public async Task DiscordStoreWrites_AreSerializedInArrivalOrder()
    {
        var store = new SequencedLatencyStore();
        using var service = CreateService(NullLogger<DiscordService>.Instance, store);

        for (var i = 0; i < MessageCount; i++)
        {
            SafeStore(service, SeqEvent(i));
        }

        await WaitUntilAsync(() => store.CompletionsSnapshot().Length >= MessageCount, timeoutMs: 15000);

        Assert.Equal(
            Enumerable.Range(0, MessageCount).ToArray(),
            store.CompletionsSnapshot());
        Assert.Equal(1, store.MaxConcurrent);
    }

    // ------------------------------------------------------------------
    // Sustained overload: oldest pending writes are dropped, enqueue never
    // blocks the callback while the consumer is stuck in a store write.
    // ------------------------------------------------------------------

    [Fact]
    public async Task DiscordStoreWrites_UnderOverload_DropOldestPendingWithoutBlocking()
    {
        const int total = 1100; // capacity (1024) + in-flight (1) + overflow (75 dropped)
        var store = new GatedStore();
        using var service = CreateService(NullLogger<DiscordService>.Instance, store);

        // First write occupies the single consumer and blocks in the store.
        SafeStore(service, SeqEvent(0, width: 4));
        await store.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Flood past capacity: every enqueue must return immediately even
        // though the consumer is blocked (DropOldest, never Wait). If the
        // enqueue blocked on the gated write, this loop would hang here.
        for (var i = 1; i < total; i++)
        {
            SafeStore(service, SeqEvent(i, width: 4));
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
    // Fault containment: a faulting write is logged at Warning (the
    // template the inline VM write uses today) and the consumer loop
    // continues with the next message.
    // ------------------------------------------------------------------

    [Fact]
    public async Task DiscordStoreFault_IsLoggedAsWarningAndConsumerContinues()
    {
        var logger = new CapturingLogger90<DiscordService>();
        var store = new FaultOnFirstStore();
        using var service = CreateService(logger, store);

        for (var i = 0; i < 3; i++)
        {
            SafeStore(service, SeqEvent(i));
        }

        await WaitUntilAsync(
            () => store.CompletionsSnapshot().Length >= 2
                  && logger.HasWarningContaining("chat store exploded"),
            timeoutMs: 10000);

        Assert.Equal(new[] { 1, 2 }, store.CompletionsSnapshot());
        Assert.True(logger.HasWarningContaining("chat store exploded"),
            "store fault in the consumer was not logged at Warning");
        Assert.True(logger.HasWarningContaining("Failed to persist Discord chat message"),
            "store fault log lost the existing 'Failed to persist Discord chat message' template");
    }

    // ------------------------------------------------------------------
    // Dispose: completes/cancels the consumer promptly even while a store
    // write is stuck — no shutdown hang, no waiting on the consumer.
    // ------------------------------------------------------------------

    [Fact]
    public async Task DiscordDispose_DoesNotHangWhileStoreWriteGated()
    {
        var store = new GatedStore();
        var service = CreateService(NullLogger<DiscordService>.Instance, store);

        try
        {
            SafeStore(service, SeqEvent(0));
            await store.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var disposeTask = Task.Run(service.Dispose);
            var winner = await Task.WhenAny(disposeTask, Task.Delay(TimeSpan.FromSeconds(5)));

            Assert.True(winner == disposeTask,
                "Dispose hung (>5s) waiting on the gated store consumer — shutdown must not wait for the store loop (#90).");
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
    // Source pins: the inline awaited write is gone from ChatViewModel;
    // DiscordService owns a bounded DropOldest channel + single
    // StoreWritesLoopAsync consumer; SafeStoreAsync is enqueue-only
    // (TryWrite, no Task.Run, no direct AddAsync) and the message callback
    // enqueues through it.
    // ------------------------------------------------------------------

    [Fact]
    public void DiscordStore_IsBoundedConsumerInService_NotInlineAwaitInChatViewModel()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root (VyralBot/src) from " + AppContext.BaseDirectory);

        var discordPath = Path.Combine(root, "VyralBot/src/VyralBot.Integrations/Discord/DiscordService.cs");
        var vmPath = Path.Combine(root, "VyralBot/src/VyralBot.UI/ViewModels/ChatViewModel.cs");
        Assert.True(File.Exists(discordPath), $"Expected source file at {discordPath}");
        Assert.True(File.Exists(vmPath), $"Expected source file at {vmPath}");

        var discordSource = File.ReadAllText(discordPath);
        var vmSource = File.ReadAllText(vmPath);

        var violations = new List<string>();

        // The bug (#90): the VM handler awaits the SQLite INSERT inline,
        // before the UI add. Post-fix the VM must not persist Discord at all.
        if (vmSource.Contains("await _chatStore.AddAsync(\"Discord\""))
        {
            violations.Add(
                "ChatViewModel still awaits _chatStore.AddAsync(\"Discord\", ...) inline " +
                "(SQLite INSERT ahead of the UI add) — persistence must move to the " +
                "DiscordService bounded consumer");
        }

        if (!discordSource.Contains("Channel.CreateBounded")
            || !discordSource.Contains("BoundedChannelFullMode.DropOldest"))
        {
            violations.Add("DiscordService: no bounded DropOldest channel for store writes");
        }

        if (!discordSource.Contains("TryWrite("))
        {
            violations.Add("DiscordService: SafeStoreAsync is not a non-blocking TryWrite enqueue");
        }

        if (!discordSource.Contains("StoreWritesLoopAsync"))
        {
            violations.Add("DiscordService: no single StoreWritesLoopAsync store consumer");
        }

        if (!discordSource.Contains("SafeStoreAsync(discordEvent"))
        {
            violations.Add("DiscordService: the message callback does not enqueue via SafeStoreAsync(discordEvent, ...)");
        }

        if (!discordSource.Contains("void SafeStoreAsync"))
        {
            violations.Add("DiscordService: no SafeStoreAsync enqueue exists (persistence still lives in ChatViewModel)");
        }
        else
        {
            var safeStoreBlock = ExtractSafeStoreBlock(discordSource);
            if (safeStoreBlock.Contains("Task.Run("))
            {
                violations.Add("DiscordService: SafeStoreAsync still launches a per-message Task.Run");
            }

            if (safeStoreBlock.Contains("AddAsync("))
            {
                violations.Add(
                    "DiscordService: SafeStoreAsync calls the store directly instead of " +
                    "enqueue-only TryWrite (the real AddAsync belongs solely in StoreWritesLoopAsync)");
            }
        }

        Assert.True(violations.Count == 0,
            "Discord chat persistence does not follow the bounded-consumer pattern (#90):\n"
            + string.Join("\n", violations));
    }

    /// <summary>Extracts the SafeStoreAsync method body via brace matching.</summary>
    private static string ExtractSafeStoreBlock(string source)
    {
        var at = source.IndexOf("void SafeStoreAsync", StringComparison.Ordinal);
        Assert.True(at >= 0,
            "SafeStoreAsync not found in DiscordService — update the #90 tests");
        var openBrace = source.IndexOf('{', at);
        Assert.True(openBrace >= 0, "SafeStoreAsync has no body opening brace");
        var depth = 0;
        for (var i = openBrace; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}' && --depth == 0)
            {
                return source[openBrace..(i + 1)];
            }
        }

        throw new InvalidOperationException("Unbalanced braces in SafeStoreAsync");
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, "VyralBot/src/VyralBot.Integrations/Discord/DiscordService.cs");
                if (File.Exists(candidate))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        return null;
    }
}
