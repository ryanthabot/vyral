using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TwitchLib.EventSub.Websockets;
using TwitchLib.EventSub.Websockets.Extensions;
using VyralBot.Core.Models;
using VyralBot.Core.Services.Chat;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Profiles;
using VyralBot.Integrations.Twitch;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #44: Twitch EventSub handlers were subscribed as async-void lambdas
/// (<c>_eventSubClient.ChannelFollow += async (s, e) => await OnChannelFollow(s, e)</c>),
/// so any fault after an await (e.g. in <c>PublishAsync</c>) escaped to the
/// SynchronizationContext unlogged instead of reaching the logger. The
/// Twitch chat-history writes discarded their tasks
/// (<c>_chatMessageStore?.AddAsync(...)</c> as a bare statement, and the
/// Discord DM-history writes in ChatViewModel the same way), so a failed
/// store faulted a task nobody observed: history failed silently.
///
/// These tests pin the fixed contract:
///  - a faulting EventBus publish inside an EventSub handler is logged and
///    does NOT escape (nothing reaches the SynchronizationContext);
///  - a faulting chat-message store write from the Twitch IRC callback is
///    logged, not silently discarded;
///  - no EventSub subscription is an async lambda, and no chat-history
///    write in TwitchService/ChatViewModel discards its task.
/// </summary>
public class AsyncFaultContainmentTests
{
    // ------------------------------------------------------------------
    // Fakes
    // ------------------------------------------------------------------

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public bool HasErrorContaining(string text)
            => _entries.Any(e => e.Level >= LogLevel.Warning
                                 && ((e.Exception?.Message.Contains(text) ?? false)
                                     || e.Message.Contains(text)));

        public string Dump()
            => string.Join("\n", _entries.Select(e => $"{e.Level}: {e.Message} [{e.Exception?.Message}]"));

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _entries.Enqueue((logLevel, formatter(state, exception), exception));

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }

    private sealed class ThrowingEventBus : IEventBus
    {
        public async Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            await Task.Yield();
            throw new InvalidOperationException("event bus exploded");
        }

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
            => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }

        public int SubscriptionCount => 0;
    }

    private sealed class NoOpEventBus : IEventBus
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

    private sealed class ThrowingChatStore : IChatMessageStore
    {
        public int Attempts;

        public async Task<bool> AddAsync(string platform, string channel, IEvent evt)
        {
            Attempts++;
            await Task.Yield();
            throw new InvalidOperationException("chat store exploded");
        }

        public Task<IReadOnlyList<IEvent>> GetRecentAsync(string platform, string channel, int limit = 200)
            => Task.FromResult<IReadOnlyList<IEvent>>(Array.Empty<IEvent>());

        public Task DeleteAsync(string platform, string channel) => Task.CompletedTask;
    }

    /// <summary>IProfileService stub — presence only; the Twitch path under test never calls it.</summary>
    private sealed class Issue44ProfileStub : IProfileService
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
    /// SynchronizationContext that executes posted callbacks on the thread
    /// pool and records anything that throws out of them — i.e. exactly what
    /// an async-void handler fault does on a real host. Lets the test observe
    /// the escape instead of crashing the test host with it.
    /// </summary>
    private sealed class CapturingSyncContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<Exception> _escaped = new();

        public Exception[] EscapedSnapshot() => _escaped.ToArray();

        public override void Post(SendOrPostCallback d, object? state)
            => ThreadPool.QueueUserWorkItem(_ =>
            {
                try { d(state); }
                catch (Exception ex) { _escaped.Enqueue(ex); }
            });

        public override void Send(SendOrPostCallback d, object? state)
        {
            try { d(state); }
            catch (Exception ex) { _escaped.Enqueue(ex); }
        }
    }

    // ------------------------------------------------------------------
    // Twitch chat-history write: a store fault must be logged
    // ------------------------------------------------------------------

    [Fact]
    public async Task TwitchChatStoreFault_IsLoggedNotSilentlyDiscarded()
    {
        var logger = new CapturingLogger<TwitchService>();
        var store = new ThrowingChatStore();
        var data = new Wave2TestDataService();
        var oauth = new TwitchOAuthService(
            NullLogger<TwitchOAuthService>.Instance, data, new Issue44ProfileStub());
        var service = new TwitchService(
            logger,
            NullLoggerFactory.Instance,
            new NoOpEventBus(),
            oauth,
            chatMessageStore: store);

        var onMessage = typeof(TwitchService).GetMethod(
            "OnMessageReceived", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("OnMessageReceived moved — update the #44 tests");

        // The sync callback must not throw either way; the store fault now
        // has to surface in the log instead of a discarded task.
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

        await WaitUntilAsync(
            () => store.Attempts > 0 && logger.HasErrorContaining("chat store exploded"),
            timeoutMs: 5000);

        Assert.True(store.Attempts > 0, "the chat store was never called");
        Assert.True(logger.HasErrorContaining("chat store exploded"),
            "chat-store fault was discarded silently (no log entry). Log so far:\n" + logger.Dump());
    }

    // ------------------------------------------------------------------
    // EventSub handler: a publish fault must be logged, never escape
    // ------------------------------------------------------------------

    [Fact]
    public async Task EventSubPublishFault_IsLoggedAndDoesNotEscape()
    {
        var logger = new CapturingLogger<TwitchEventSubService>();
        var clientProvider = new ServiceCollection()
            .AddLogging()
            .AddTwitchLibEventSubWebsockets()
            .BuildServiceProvider();
        var client = clientProvider.GetRequiredService<EventSubWebsocketClient>();
        var service = new TwitchEventSubService(
            logger, new ThrowingEventBus(), new Wave2TestDataService(), client);

        // Raise StreamOffline through the client's event delegate: its
        // handler never reads the args, so a default instance is enough.
        var field = typeof(EventSubWebsocketClient).GetField(
            "StreamOffline", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("StreamOffline event moved — update the #44 tests");
        var handler = (Delegate?)field.GetValue(client)
            ?? throw new InvalidOperationException("no StreamOffline subscribers — service did not subscribe");
        var argsType = field.FieldType.GetGenericArguments()[0];
        var args = Activator.CreateInstance(argsType);

        var syncContext = new CapturingSyncContext();
        var previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(syncContext);
            handler.DynamicInvoke(null, args);
            await WaitUntilAsync(
                () => logger.HasErrorContaining("event bus exploded") || syncContext.EscapedSnapshot().Length > 0,
                timeoutMs: 5000);
            // Give a posted async-void continuation a moment to land.
            await Task.Delay(250);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        var escaped = syncContext.EscapedSnapshot();
        Assert.True(escaped.Length == 0,
            "EventSub handler fault escaped to the SynchronizationContext (async-void): "
            + string.Join(" | ", escaped.Select(e => e.Message)));
        Assert.True(logger.HasErrorContaining("event bus exploded"),
            "EventSub handler fault was never logged. Log so far:\n" + logger.Dump());
    }

    // ------------------------------------------------------------------
    // Source pins: no async-void EventSub subscriptions, no discarded
    // chat-history writes (Twitch store + Discord DM history).
    // ------------------------------------------------------------------

    [Fact]
    public void ChatHistoryWrites_AreNotDiscardedInSource()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root (VyralBot/src) from " + AppContext.BaseDirectory);

        var violations = new List<string>();

        // TwitchService: every chat-store AddAsync must be awaited (directly
        // or inside the safe-store helper) — never a bare discarded call.
        var twitchService = ReadSource(root, "VyralBot/src/VyralBot.Integrations/Twitch/TwitchService.cs");
        foreach (var (line, text) in Lines(twitchService))
        {
            if (text.Contains(".AddAsync(") && !text.TrimStart().StartsWith("await"))
            {
                violations.Add($"TwitchService.cs:{line}: discarded chat-store task: {text.Trim()}");
            }
        }

        // ChatViewModel: every Discord DM-history write must be awaited.
        var chatViewModel = ReadSource(root, "VyralBot/src/VyralBot.UI/ViewModels/ChatViewModel.cs");
        foreach (var (line, text) in Lines(chatViewModel))
        {
            if (text.Contains(".SaveDiscordDmMessageAsync(") && !text.TrimStart().StartsWith("await"))
            {
                violations.Add($"ChatViewModel.cs:{line}: discarded DM-history task: {text.Trim()}");
            }
        }

        // TwitchEventSubService: no async-void lambda subscriptions.
        var eventSub = ReadSource(root, "VyralBot/src/VyralBot.Integrations/Twitch/TwitchEventSubService.cs");
        foreach (var (line, text) in Lines(eventSub))
        {
            if (text.Contains("_eventSubClient.") && text.Contains("+=") && text.Contains("async"))
            {
                violations.Add($"TwitchEventSubService.cs:{line}: async-void EventSub subscription: {text.Trim()}");
            }
        }

        Assert.True(violations.Count == 0,
            "async-void / discarded-task faults remain:\n" + string.Join("\n", violations));
    }

    // ------------------------------------------------------------------
    // Helpers (same repo-root walk as EventBusPublishOrderingTests)
    // ------------------------------------------------------------------

    private static IEnumerable<(int Line, string Text)> Lines(string source)
    {
        var parts = source.Split('\n');
        for (var i = 0; i < parts.Length; i++)
        {
            yield return (i + 1, parts[i]);
        }
    }

    private static string ReadSource(string root, string relative)
    {
        var path = Path.Combine(root, relative);
        Assert.True(File.Exists(path), $"Expected source file at {path}");
        return File.ReadAllText(path);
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
