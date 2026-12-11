using System.IO;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Models;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Profiles;
using VyralBot.Integrations.Twitch;
using VyralBot.Integrations.YouTube;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #33: every chat publish was wrapped in <c>Task.Run</c>, so the
/// EventBus enqueue order was lost on the hottest path. EventBus.PublishAsync
/// is a single WriteAsync to a bounded DropOldest channel that completes
/// synchronously in the normal path, so wrapping it in Task.Run buys nothing
/// and lets queued continuations race (specific vs generic event, chat vs
/// follow/reward/status).
///
/// These tests pin the publisher-side contract:
///  - YouTube (async handler): processing a message must not complete until
///    its specific-then-generic publishes have enqueued, in that order — even
///    when the first publish takes longer than the second.
///  - Twitch (sync/void callback): publishes must enter the bus on the
///    callback thread itself (the direct-invoke equivalent of the synchronous
///    channel write), not on a thread-pool continuation queued via Task.Run.
///  - All four chat services: no Task.Run block may wrap a PublishAsync call.
/// </summary>
public class EventBusPublishOrderingTests
{
    // ------------------------------------------------------------------
    // Fakes
    // ------------------------------------------------------------------

    /// <summary>
    /// Bus that records a publish only when it <i>completes</i> enqueueing,
    /// after a configurable per-event-type delay. Models a bus whose
    /// PublishAsync does not complete instantly: an awaited (inline) publish
    /// still preserves order, a fire-and-forget Task.Run publish does not.
    /// </summary>
    private sealed class DelayingRecordingBus : IEventBus
    {
        private readonly object _gate = new();
        private readonly List<string> _completed = new();
        private readonly string _delayedEventName;
        private readonly int _delayMs;

        public DelayingRecordingBus(string delayedEventName, int delayMs)
        {
            _delayedEventName = delayedEventName;
            _delayMs = delayMs;
        }

        public string[] CompletedSnapshot()
        {
            lock (_gate)
            {
                return _completed.ToArray();
            }
        }

        public async Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            if (typeof(TEvent).Name == _delayedEventName)
            {
                await Task.Delay(_delayMs, cancellationToken);
            }

            lock (_gate)
            {
                _completed.Add(typeof(TEvent).Name);
            }
        }

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
            => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }

        public int SubscriptionCount => 0;
    }

    /// <summary>
    /// Bus that records (event type name, entering thread id) synchronously at
    /// entry and returns a completed task — the same synchronous-completion
    /// shape as the real EventBus's DropOldest channel write.
    /// </summary>
    private sealed class ThreadRecordingBus : IEventBus
    {
        private readonly object _gate = new();
        private readonly List<(string EventName, int ThreadId)> _entries = new();

        public (string EventName, int ThreadId)[] Snapshot()
        {
            lock (_gate)
            {
                return _entries.ToArray();
            }
        }

        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            lock (_gate)
            {
                _entries.Add((typeof(TEvent).Name, Environment.CurrentManagedThreadId));
            }

            return Task.CompletedTask;
        }

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
            => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }

        public int SubscriptionCount => 0;
    }

    /// <summary>IProfileService stub — presence only; the Twitch path under test never calls it.</summary>
    private sealed class StubProfileService : IProfileService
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

    // ------------------------------------------------------------------
    // YouTube: async handler publishes inline, in arrival order
    // ------------------------------------------------------------------

    [Fact]
    public async Task YouTube_ProcessChatMessage_PublishesInArrivalOrder()
    {
        // The specific event's publish takes 120ms, the generic's is instant.
        // Inline (awaited) publishes still complete specific-before-generic;
        // Task.Run fire-and-forget lets the generic win the race.
        var bus = new DelayingRecordingBus("YouTubeChatMessageEvent", delayMs: 120);

        var service = new YouTubeChatService(
            NullLogger<YouTubeChatService>.Instance,
            new Wave2TestDataService(),
            bus);

        var process = typeof(YouTubeChatService).GetMethod(
            "ProcessChatMessageAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("ProcessChatMessageAsync moved — update the #33 tests");

        async Task ProcessOneAsync(string id, string text)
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
            var task = (Task)process.Invoke(service, new object[] { item })!;
            await task;
        }

        await ProcessOneAsync("msg1", "hello one");
        await ProcessOneAsync("msg2", "hello two");

        // Give any (buggy) fire-and-forget publishes time to land so the
        // assertion below reports the order they actually enqueued in.
        await WaitUntilAsync(() => bus.CompletedSnapshot().Length >= 4, timeoutMs: 5000);

        Assert.Equal(
            new[]
            {
                "YouTubeChatMessageEvent",
                "ChatMessageReceivedEvent",
                "YouTubeChatMessageEvent",
                "ChatMessageReceivedEvent"
            },
            bus.CompletedSnapshot());
    }

    // ------------------------------------------------------------------
    // Twitch: sync/void callback publishes on the callback thread
    // ------------------------------------------------------------------

    [Fact]
    public async Task Twitch_OnMessageReceived_PublishesOnCallbackThreadInOrder()
    {
        var bus = new ThreadRecordingBus();
        var data = new Wave2TestDataService();
        var oauth = new TwitchOAuthService(
            NullLogger<TwitchOAuthService>.Instance, data, new StubProfileService());
        var service = new TwitchService(
            NullLogger<TwitchService>.Instance,
            NullLoggerFactory.Instance,
            bus,
            oauth);

        var onMessage = typeof(TwitchService).GetMethod(
            "OnMessageReceived", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("OnMessageReceived moved — update the #33 tests");

        var callerThreadId = Environment.CurrentManagedThreadId;
        onMessage.Invoke(service, new object?[]
        {
            null,
            new TwitchMessageEventArgs
            {
                Username = "alice",
                DisplayName = "Alice",
                UserId = "42",
                Message = "hello",
                Channel = "somechannel"
            }
        });

        await WaitUntilAsync(() => bus.Snapshot().Length >= 2, timeoutMs: 5000);
        var entries = bus.Snapshot();

        Assert.Equal(2, entries.Length);
        Assert.Equal("TwitchChatMessageEvent", entries[0].EventName);
        Assert.Equal("ChatMessageReceivedEvent", entries[1].EventName);

        // A Task.Run wrapper enters PublishAsync on a thread-pool thread that
        // necessarily differs from this (busy) callback thread. Direct
        // invocation enters on the callback thread itself, synchronously,
        // which is what preserves enqueue order for a sync/void callback.
        Assert.All(entries, e => Assert.Equal(callerThreadId, e.ThreadId));
    }

    // ------------------------------------------------------------------
    // All four chat services: no Task.Run block wraps a publish
    // ------------------------------------------------------------------

    [Fact]
    public void ChatServices_DoNotWrapPublishAsyncInTaskRun()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root (VyralBot/src) from " + AppContext.BaseDirectory);

        var files = new[]
        {
            "VyralBot/src/VyralBot.Integrations/Discord/DiscordService.cs",
            "VyralBot/src/VyralBot.Integrations/Twitch/TwitchService.cs",
            "VyralBot/src/VyralBot.Integrations/Kick/KickLibChatService.cs",
            "VyralBot/src/VyralBot.Integrations/YouTube/YouTubeChatService.cs"
        };

        var violations = new List<string>();
        foreach (var relative in files)
        {
            var path = Path.Combine(root, relative);
            Assert.True(File.Exists(path), $"Expected source file at {path}");
            var source = File.ReadAllText(path);
            foreach (var line in TaskRunPublishLines(source))
            {
                violations.Add($"{relative}:{line}");
            }
        }

        Assert.True(violations.Count == 0,
            "Task.Run still wraps PublishAsync (enqueue order lost) at: " + string.Join(", ", violations));
    }

    /// <summary>
    /// Returns 1-based line numbers of Task.Run lambdas whose braced block
    /// contains a PublishAsync call. Brace matching is heuristic (string
    /// literals with balanced {placeholders} are fine) and sufficient here:
    /// every publish site in these files is a Task.Run(async () => { ... }).
    /// </summary>
    private static List<int> TaskRunPublishLines(string source)
    {
        var lines = new List<int>();
        var index = 0;
        while (true)
        {
            var at = source.IndexOf("Task.Run(", index, StringComparison.Ordinal);
            if (at < 0)
            {
                break;
            }

            var openBrace = source.IndexOf('{', at);
            if (openBrace < 0)
            {
                break;
            }

            var depth = 0;
            var end = -1;
            for (var i = openBrace; i < source.Length; i++)
            {
                if (source[i] == '{') depth++;
                else if (source[i] == '}' && --depth == 0)
                {
                    end = i;
                    break;
                }
            }

            if (end > openBrace)
            {
                var block = source[openBrace..end];
                // SafePublishAsync(...) call sites invoke the helper; the
                // wrapper being hunted is the PublishAsync inside the helper's
                // own Task.Run block (KickLibChatService), not those calls.
                if (block.Contains("PublishAsync(") && !block.Contains("SafePublishAsync("))
                {
                    lines.Add(source[..at].Count(c => c == '\n') + 1);
                }
            }

            index = at + "Task.Run(".Length;
        }

        return lines;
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
