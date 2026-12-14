using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using KickLib.Client.Models.Args;
using KickLib.Client.Models.Events.Chatroom;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Models;
using VyralBot.Core.Services.Chat;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Profiles;
using VyralBot.Integrations.Kick;
using VyralBot.Integrations.Twitch;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #54: Twitch/Kick <c>SafeStoreAsync</c> launched a raw
/// <c>Task.Run</c> per chat message, so under chat flood the SQLite store
/// writes queued unboundedly on the thread pool and raced each other —
/// history rows landed out of order and memory/threads grew without bound
/// exactly when chat was busiest. The fix contract:
///  - each service enqueues to a bounded DropOldest channel drained by ONE
///    background consumer, so store writes run serially in arrival order
///    (max store concurrency == 1, completion order == arrival order);
///  - <c>SafeStoreAsync</c> is a non-blocking TryWrite enqueue (no Task.Run).
/// These tests fail on the pre-fix code: the latency store completes
/// later messages first and observes many concurrent writes.
/// </summary>
public class ChatStoreBoundedChannelTests
{
    private const int MessageCount = 10;

    // ------------------------------------------------------------------
    // Fakes
    // ------------------------------------------------------------------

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

        internal static int ExtractSeqForTests(IEvent evt)
        {
            var message = evt.GetType().GetProperty("Message")?.GetValue(evt) as string
                ?? throw new InvalidOperationException($"No Message on {evt.GetType().Name}");
            // Format: "seq-07" / "seq-0007"
            return int.Parse(message.AsSpan(4));
        }

        private static int ExtractSeq(IEvent evt) => ExtractSeqForTests(evt);

        public Task<IReadOnlyList<IEvent>> GetRecentAsync(string platform, string channel, int limit = 200)
            => Task.FromResult<IReadOnlyList<IEvent>>(Array.Empty<IEvent>());

        public Task DeleteAsync(string platform, string channel) => Task.CompletedTask;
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

    /// <summary>IProfileService stub — presence only; the Twitch path under test never calls it.</summary>
    private sealed class StubProfileService54 : IProfileService
    {
        public string? GetCurrentProfileName() => "default";
        public Task<Profile> GetCurrentProfileAsync() => throw new NotImplementedException();
        public Task<IEnumerable<Profile>> GetProfilesAsync() => throw new NotImplementedException();
        public Task<Profile> CreateProfileAsync(string name, string? displayName = null, string? pinCode = null) => throw new NotImplementedException();
        public Task SwitchProfileAsync(string name, string? pinCode = null) => throw new NotImplementedException();
        public Task DeleteProfileAsync(string name) => throw new NotImplementedException();
        public string GetProfileDataPath(string profileName) => throw new NotImplementedException();
        public string GetProfileCredentialsPath(string profileName) => throw new NotImplementedException();
        public Task<bool> ValidatePinAsync(string profileName, string pinCode) => throw new NotImplementedException();
        public Task UpdateProfilePinAsync(string profileName, string? currentPin, string? newPin) => throw new NotImplementedException();
        public Task UpdateProfileAsync(Profile profile) => throw new NotImplementedException();
        public Task<string> ExportProfileAsync(string profileName, string destinationPath) => throw new NotImplementedException();
        public Task<Profile> ImportProfileAsync(string zipPath) => throw new NotImplementedException();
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

    private sealed class CapturingLogger54<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public bool HasErrorContaining(string text)
            => _entries.Any(e => e.Level >= LogLevel.Warning
                                 && ((e.Exception?.Message.Contains(text) ?? false)
                                     || e.Message.Contains(text)));

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _entries.Enqueue((logLevel, formatter(state, exception), exception));

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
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
            var seq = SequencedLatencyStore.ExtractSeqForTests(evt);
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

    private static int ExtractSeq(IEvent evt)
        => SequencedLatencyStore.ExtractSeqForTests(evt);

    // ------------------------------------------------------------------
    // Behavioural: Twitch writes are serialized in arrival order
    // ------------------------------------------------------------------

    [Fact]
    public async Task TwitchStoreWrites_AreSerializedInArrivalOrder()
    {
        var store = new SequencedLatencyStore();
        var oauth = new TwitchOAuthService(
            NullLogger<TwitchOAuthService>.Instance, new Wave2TestDataService(), new StubProfileService54());
        using var service = new TwitchService(
            NullLogger<TwitchService>.Instance,
            NullLoggerFactory.Instance,
            new NoOpBus(),
            oauth,
            chatMessageStore: store);

        var onMessage = typeof(TwitchService).GetMethod(
            "OnMessageReceived", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("OnMessageReceived moved — update the #54 tests");

        for (var i = 0; i < MessageCount; i++)
        {
            onMessage.Invoke(service, new object?[]
            {
                null,
                new TwitchMessageEventArgs
                {
                    Username = "alice",
                    DisplayName = "Alice",
                    UserId = "42",
                    Message = $"seq-{i:D2}",
                    Channel = "somechannel"
                }
            });
        }

        await WaitUntilAsync(() => store.CompletionsSnapshot().Length >= MessageCount, timeoutMs: 15000);

        Assert.Equal(
            Enumerable.Range(0, MessageCount).ToArray(),
            store.CompletionsSnapshot());
        Assert.Equal(1, store.MaxConcurrent);
    }

    // ------------------------------------------------------------------
    // Behavioural: Kick writes are serialized in arrival order
    // ------------------------------------------------------------------

    [Fact]
    public async Task KickStoreWrites_AreSerializedInArrivalOrder()
    {
        var store = new SequencedLatencyStore();
        using var service = new KickLibChatService(
            NullLogger<KickLibChatService>.Instance,
            new Wave2TestDataService(),
            new NoOpBus(),
            chatMessageStore: store);

        var onChatMessage = typeof(KickLibChatService).GetMethod(
            "OnChatMessage", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("OnChatMessage moved — update the #54 tests");

        for (var i = 0; i < MessageCount; i++)
        {
            var args = new ChatMessageEventArgs
            {
                Data = new ChatMessageEvent
                {
                    Id = $"kick-{i}",
                    Content = $"seq-{i:D2}",
                    Sender = new MessageSender
                    {
                        Id = 42,
                        Username = "alice"
                    }
                }
            };
            onChatMessage.Invoke(service, new object?[] { null, args });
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
    public async Task TwitchStoreWrites_UnderOverload_DropOldestPendingWithoutBlocking()
    {
        const int total = 1100; // capacity (1024) + in-flight (1) + overflow (75 dropped)
        var store = new GatedStore();
        var oauth = new TwitchOAuthService(
            NullLogger<TwitchOAuthService>.Instance, new Wave2TestDataService(), new StubProfileService54());
        using var service = new TwitchService(
            NullLogger<TwitchService>.Instance,
            NullLoggerFactory.Instance,
            new NoOpBus(),
            oauth,
            chatMessageStore: store);

        var onMessage = typeof(TwitchService).GetMethod(
            "OnMessageReceived", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("OnMessageReceived moved — update the #54 tests");

        void Send(int seq) => onMessage.Invoke(service, new object?[]
        {
            null,
            new TwitchMessageEventArgs
            {
                Username = "alice",
                DisplayName = "Alice",
                UserId = "42",
                Message = $"seq-{seq:D4}",
                Channel = "somechannel"
            }
        });

        // First write occupies the single consumer and blocks in the store.
        Send(0);
        await store.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Flood past capacity: every enqueue must return immediately even
        // though the consumer is blocked (DropOldest, never Wait).
        for (var i = 1; i < total; i++)
        {
            Send(i);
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
    // Fault containment: a faulting write is logged and the consumer loop
    // continues with the next message (never faults caller or loop).
    // ------------------------------------------------------------------

    [Fact]
    public async Task TwitchStoreFault_IsLoggedAndConsumerContinues()
    {
        var logger = new CapturingLogger54<TwitchService>();
        var store = new FaultOnFirstStore();
        var oauth = new TwitchOAuthService(
            NullLogger<TwitchOAuthService>.Instance, new Wave2TestDataService(), new StubProfileService54());
        using var service = new TwitchService(
            logger,
            NullLoggerFactory.Instance,
            new NoOpBus(),
            oauth,
            chatMessageStore: store);

        var onMessage = typeof(TwitchService).GetMethod(
            "OnMessageReceived", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("OnMessageReceived moved — update the #54 tests");

        for (var i = 0; i < 3; i++)
        {
            onMessage.Invoke(service, new object?[]
            {
                null,
                new TwitchMessageEventArgs
                {
                    Username = "alice",
                    DisplayName = "Alice",
                    UserId = "42",
                    Message = $"seq-{i:D2}",
                    Channel = "somechannel"
                }
            });
        }

        await WaitUntilAsync(
            () => store.CompletionsSnapshot().Length >= 2 && logger.HasErrorContaining("chat store exploded"),
            timeoutMs: 10000);

        Assert.Equal(new[] { 1, 2 }, store.CompletionsSnapshot());
        Assert.True(logger.HasErrorContaining("chat store exploded"),
            "store fault in the consumer was not logged");
    }

    // ------------------------------------------------------------------
    // Sustained overload (Kick mirror of the Twitch test above, #111):
    // oldest pending writes are dropped, enqueue never blocks the callback
    // while the consumer is stuck in a store write.
    // ------------------------------------------------------------------

    [Fact]
    public async Task KickStoreWrites_UnderOverload_DropOldestPendingWithoutBlocking()
    {
        const int total = 1100; // capacity (1024) + in-flight (1) + overflow (75 dropped)
        var store = new GatedStore();
        using var service = new KickLibChatService(
            NullLogger<KickLibChatService>.Instance,
            new Wave2TestDataService(),
            new NoOpBus(),
            chatMessageStore: store);

        var onChatMessage = typeof(KickLibChatService).GetMethod(
            "OnChatMessage", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("OnChatMessage moved — update the #54 tests");

        void Send(int seq) => onChatMessage.Invoke(service, new object?[]
        {
            null,
            new ChatMessageEventArgs
            {
                Data = new ChatMessageEvent
                {
                    Id = $"kick-{seq}",
                    Content = $"seq-{seq:D4}",
                    Sender = new MessageSender
                    {
                        Id = 42,
                        Username = "alice"
                    }
                }
            }
        });

        // First write occupies the single consumer and blocks in the store.
        Send(0);
        await store.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Flood past capacity: every enqueue must return immediately even
        // though the consumer is blocked (DropOldest, never Wait).
        for (var i = 1; i < total; i++)
        {
            Send(i);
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
    // Fault containment (Kick mirror of the Twitch test above, #111): a
    // faulting write is logged and the consumer loop continues.
    // ------------------------------------------------------------------

    [Fact]
    public async Task KickStoreFault_IsLoggedAndConsumerContinues()
    {
        var logger = new CapturingLogger54<KickLibChatService>();
        var store = new FaultOnFirstStore();
        using var service = new KickLibChatService(
            logger,
            new Wave2TestDataService(),
            new NoOpBus(),
            chatMessageStore: store);

        var onChatMessage = typeof(KickLibChatService).GetMethod(
            "OnChatMessage", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("OnChatMessage moved — update the #54 tests");

        for (var i = 0; i < 3; i++)
        {
            var args = new ChatMessageEventArgs
            {
                Data = new ChatMessageEvent
                {
                    Id = $"kick-{i}",
                    Content = $"seq-{i:D2}",
                    Sender = new MessageSender
                    {
                        Id = 42,
                        Username = "alice"
                    }
                }
            };
            onChatMessage.Invoke(service, new object?[] { null, args });
        }

        await WaitUntilAsync(
            () => store.CompletionsSnapshot().Length >= 2 && logger.HasErrorContaining("chat store exploded"),
            timeoutMs: 10000);

        Assert.Equal(new[] { 1, 2 }, store.CompletionsSnapshot());
        Assert.True(logger.HasErrorContaining("chat store exploded"),
            "Kick chat-store fault in the consumer was not logged");
    }

    // ------------------------------------------------------------------
    // Dispose: completes/cancels the consumer promptly even while a store
    // write is stuck — no shutdown hang (mirrors
    // YouTubeDispose_DoesNotHangWhileStoreWriteGated, #111).
    // ------------------------------------------------------------------

    [Fact]
    public async Task TwitchDispose_DoesNotHangWhileStoreWriteGated()
    {
        var store = new GatedStore();
        var oauth = new TwitchOAuthService(
            NullLogger<TwitchOAuthService>.Instance, new Wave2TestDataService(), new StubProfileService54());
        var service = new TwitchService(
            NullLogger<TwitchService>.Instance,
            NullLoggerFactory.Instance,
            new NoOpBus(),
            oauth,
            chatMessageStore: store);

        try
        {
            var onMessage = typeof(TwitchService).GetMethod(
                "OnMessageReceived", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException("OnMessageReceived moved — update the #54 tests");
            onMessage.Invoke(service, new object?[]
            {
                null,
                new TwitchMessageEventArgs
                {
                    Username = "alice",
                    DisplayName = "Alice",
                    UserId = "42",
                    Message = "seq-00",
                    Channel = "somechannel"
                }
            });
            await store.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var disposeTask = Task.Run(service.Dispose);
            var winner = await Task.WhenAny(disposeTask, Task.Delay(TimeSpan.FromSeconds(5)));

            Assert.True(winner == disposeTask,
                "Twitch Dispose hung (>5s) waiting on the gated store consumer — shutdown must not wait for the store loop (#54).");
            await disposeTask;
        }
        finally
        {
            // Let the stuck write unwind so the discarded consumer can end.
            store.Release.TrySetResult();
            service.Dispose();
        }
    }

    [Fact]
    public async Task KickDispose_DoesNotHangWhileStoreWriteGated()
    {
        var store = new GatedStore();
        var service = new KickLibChatService(
            NullLogger<KickLibChatService>.Instance,
            new Wave2TestDataService(),
            new NoOpBus(),
            chatMessageStore: store);

        try
        {
            var onChatMessage = typeof(KickLibChatService).GetMethod(
                "OnChatMessage", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException("OnChatMessage moved — update the #54 tests");
            var args = new ChatMessageEventArgs
            {
                Data = new ChatMessageEvent
                {
                    Id = "kick-0",
                    Content = "seq-00",
                    Sender = new MessageSender
                    {
                        Id = 42,
                        Username = "alice"
                    }
                }
            };
            onChatMessage.Invoke(service, new object?[] { null, args });
            await store.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var disposeTask = Task.Run(service.Dispose);
            var winner = await Task.WhenAny(disposeTask, Task.Delay(TimeSpan.FromSeconds(5)));

            Assert.True(winner == disposeTask,
                "Kick Dispose hung (>5s) waiting on the gated store consumer — shutdown must not wait for the store loop (#54).");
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
    // Source pin: SafeStoreAsync enqueues to a bounded DropOldest channel
    // instead of launching a Task.Run per message (Twitch + Kick).
    // ------------------------------------------------------------------

    [Fact]
    public void SafeStore_DoesNotLaunchTaskRunPerMessage()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root (VyralBot/src) from " + AppContext.BaseDirectory);

        var violations = new List<string>();
        foreach (var relative in new[]
        {
            "VyralBot/src/VyralBot.Integrations/Twitch/TwitchService.cs",
            "VyralBot/src/VyralBot.Integrations/Kick/KickLibChatService.cs"
        })
        {
            var path = Path.Combine(root, relative);
            Assert.True(File.Exists(path), $"Expected source file at {path}");
            var source = File.ReadAllText(path);

            var block = ExtractSafeStoreBlock(source);
            if (block.Contains("Task.Run("))
            {
                violations.Add($"{relative}: SafeStoreAsync still launches a per-message Task.Run");
            }

            if (!source.Contains("Channel.CreateBounded") || !source.Contains("BoundedChannelFullMode.DropOldest"))
            {
                violations.Add($"{relative}: no bounded DropOldest channel for store writes");
            }

            if (!source.Contains("TryWrite("))
            {
                violations.Add($"{relative}: SafeStoreAsync is not a non-blocking TryWrite enqueue");
            }
        }

        Assert.True(violations.Count == 0,
            "per-message Task.Run store writes remain:\n" + string.Join("\n", violations));
    }

    /// <summary>Extracts the SafeStoreAsync method body via brace matching.</summary>
    private static string ExtractSafeStoreBlock(string source)
    {
        var at = source.IndexOf("void SafeStoreAsync", StringComparison.Ordinal);
        Assert.True(at >= 0, "SafeStoreAsync not found — update the #54 tests");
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
