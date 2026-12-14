using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using Microsoft.Extensions.Logging;
using VyralBot.Core.Models;
using VyralBot.Core.Services.EventBus;
using VyralBot.Integrations.Discord;
using VyralBot.Integrations.Discord.Events;
using VyralBot.Integrations.Kick;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #56: DiscordService hand-rolled four inline publish try/catch
/// blocks plus a single-use PublishConnectionChangedAsync wrapper, while
/// Twitch (SafePublishAsync(evt, eventName, username)) and Kick
/// (SafePublishAsync(evt, name)) each have one helper. The Discord copies
/// carried identical log-and-swallow semantics but could drift
/// independently, and the ordering guarantee (typed event before generic
/// ChatMessageReceivedEvent, arrival order after #33 removed Task.Run) was
/// covered only by source-pattern scans, not behaviour
/// (held follow-up fu-159355fd-1).
///
/// These tests pin the fixed contract:
///  - DiscordService has ONE private SafePublishAsync(evt, eventName)
///    helper (Kick's shape): a throwing PublishAsync is LogError'd with
///    the event name and swallowed — for every event type the Discord
///    sites publish.
///  - All five Discord sites (chat typed, chat generic, member joined,
///    boost, connection-changed) route through that helper; the four
///    inline blocks and PublishConnectionChangedAsync are gone (source
///    pin — the Socket* gateway handler inputs cannot be faked without a
///    live Discord.Net client/cache, so site routing is pinned in source
///    while the helper every site calls is pinned behaviourally).
///  - The synchronous PublishConnectionChanged site is driven for real:
///    a throwing bus is logged and swallowed there too.
///  - Ordering: with a delaying bus, the awaited Discord typed publish
///    COMPLETES before the generic publish is invoked; Kick's sync
///    callback path enters PublishAsync on the callback thread in
///    typed-before-generic order (the synchronous-entry property its
///    fire-and-forget helper calls rely on, same pin as Twitch in
///    EventBusPublishOrderingTests).
/// </summary>
public class DiscordSafePublishTests
{
    // ------------------------------------------------------------------
    // Fakes
    // ------------------------------------------------------------------

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public bool HasErrorContaining(string text, string? exceptionText = null)
            => _entries.Any(e => e.Level == LogLevel.Error
                                 && e.Message.Contains(text)
                                 && (exceptionText == null
                                     || (e.Exception?.Message.Contains(exceptionText) ?? false)));

        public string Dump()
            => string.Join("\n", _entries.Select(e => $"{e.Level}: {e.Message} [{e.Exception?.Message}]"));

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _entries.Enqueue((logLevel, formatter(state, exception), exception));

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }

    /// <summary>Bus whose PublishAsync always faults (after a yield, so the
    /// exception surfaces through the awaited task, not synchronously).</summary>
    private sealed class ThrowingBus : IEventBus
    {
        private readonly ConcurrentQueue<string> _attempts = new();

        public string[] AttemptsSnapshot() => _attempts.ToArray();

        public async Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent
        {
            _attempts.Enqueue(typeof(TEvent).Name);
            await Task.Yield();
            throw new InvalidOperationException("event bus exploded");
        }

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent
            => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }

        public int SubscriptionCount => 0;
    }

    /// <summary>Bus that records a publish only when it COMPLETES, after a
    /// per-event-type delay (same model as EventBusPublishOrderingTests).</summary>
    private sealed class DelayingCompletionBus : IEventBus
    {
        private readonly object _gate = new();
        private readonly List<string> _completed = new();
        private readonly string _delayedEventName;
        private readonly int _delayMs;

        public DelayingCompletionBus(string delayedEventName, int delayMs)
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

    /// <summary>Bus that records (event type name, entering thread id)
    /// synchronously at entry and returns a completed task — the real
    /// EventBus's synchronous DropOldest channel-write shape.</summary>
    private sealed class EntryRecordingBus : IEventBus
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

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static DiscordService CreateDiscordService(CapturingLogger<DiscordService> logger, IEventBus bus)
        => new(logger, new Wave2TestDataService(), bus);

    /// <summary>Invokes the private SafePublishAsync&lt;TEvent&gt;(evt, eventName)
    /// helper and returns its Task (awaiting it must never throw: publish
    /// faults are swallowed by the helper).</summary>
    private static async Task InvokeSafePublishAsyncAsync(object service, IEvent evt, string eventName)
    {
        var type = service.GetType();
        var method = type
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Instance)
            .FirstOrDefault(m => m.Name == "SafePublishAsync"
                                 && m.IsGenericMethodDefinition
                                 && m.GetParameters().Length == 2
                                 && m.GetParameters()[1].ParameterType == typeof(string))
            ?? throw new InvalidOperationException(
                $"{type.Name}.SafePublishAsync<TEvent>(evt, eventName) is missing — issue #56: " +
                "DiscordService must extract ONE helper matching Kick's shape and route every publish site through it.");

        var closed = method.MakeGenericMethod(evt.GetType());
        var task = (Task)closed.Invoke(service, new object[] { evt, eventName })!;
        await task;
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

    private static int CountOccurrences(string source, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = source.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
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

    // ------------------------------------------------------------------
    // Throwing bus: logged + swallowed for every Discord event type,
    // i.e. at every site that routes through the helper.
    // ------------------------------------------------------------------

    [Fact]
    public async Task DiscordSafePublish_ThrowingBus_LogsAndSwallows_ForEveryEventType()
    {
        var cases = new (IEvent Event, string Name)[]
        {
            (new DiscordChatMessageEvent { Source = "Discord", Channel = "general", Username = "alice", Message = "hello" },
                nameof(DiscordChatMessageEvent)),
            (new ChatMessageReceivedEvent { Source = "Discord", Platform = "Discord", Username = "alice", Message = "hello" },
                nameof(ChatMessageReceivedEvent)),
            (new DiscordMemberJoinedEvent { Source = "Discord", Username = "alice" },
                nameof(DiscordMemberJoinedEvent)),
            (new DiscordBoostEvent { Source = "Discord", Username = "alice", PremiumSince = DateTimeOffset.UtcNow },
                nameof(DiscordBoostEvent)),
            (new PlatformConnectionChangedEvent { Source = "DiscordService", Platform = "Discord", Connected = true },
                nameof(PlatformConnectionChangedEvent)),
        };

        foreach (var (evt, name) in cases)
        {
            var logger = new CapturingLogger<DiscordService>();
            var bus = new ThrowingBus();
            var service = CreateDiscordService(logger, bus);

            // Must complete without throwing (the helper swallows), and
            // the failure must be LogError'd with the event name and the
            // original exception attached.
            await InvokeSafePublishAsyncAsync(service, evt, name);

            Assert.Contains(name, bus.AttemptsSnapshot());
            Assert.True(logger.HasErrorContaining(name, "event bus exploded"),
                $"Throwing PublishAsync for {name} was not logged as an error naming the event. Log so far:\n" + logger.Dump());
        }
    }

    // ------------------------------------------------------------------
    // The connection-changed site, driven for real (sync void entry
    // point): a throwing bus must be logged and swallowed, not escape.
    // ------------------------------------------------------------------

    [Fact]
    public async Task DiscordPublishConnectionChanged_ThrowingBus_LogsAndSwallows()
    {
        var logger = new CapturingLogger<DiscordService>();
        var bus = new ThrowingBus();
        var service = CreateDiscordService(logger, bus);

        var publishConnectionChanged = typeof(DiscordService).GetMethod(
            "PublishConnectionChanged", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("PublishConnectionChanged moved — update the #56 tests");

        // Sync entry point must not throw even though the bus faults.
        publishConnectionChanged.Invoke(service, new object[] { true });

        await WaitUntilAsync(
            () => logger.HasErrorContaining(nameof(PlatformConnectionChangedEvent), "event bus exploded"),
            timeoutMs: 5000);

        Assert.Contains(nameof(PlatformConnectionChangedEvent), bus.AttemptsSnapshot());
        Assert.True(logger.HasErrorContaining(nameof(PlatformConnectionChangedEvent), "event bus exploded"),
            "Connection-changed publish fault was not logged. Log so far:\n" + logger.Dump());
    }

    // ------------------------------------------------------------------
    // Ordering (Discord): the typed publish is awaited, so with a
    // delaying bus it COMPLETES before the generic publish starts —
    // a fire-and-forget/Task.Run regression would invert completion
    // order (generic wins while typed is still delayed).
    // ------------------------------------------------------------------

    [Fact]
    public async Task DiscordSafePublish_DelayingBus_TypedCompletesBeforeGeneric()
    {
        var logger = new CapturingLogger<DiscordService>();
        var bus = new DelayingCompletionBus(nameof(DiscordChatMessageEvent), delayMs: 150);
        var service = CreateDiscordService(logger, bus);

        var typed = new DiscordChatMessageEvent { Source = "Discord", Channel = "general", Username = "alice", Message = "hello" };
        var generic = new ChatMessageReceivedEvent { Source = "Discord", Platform = "Discord", Username = "alice", Message = "hello" };

        // The exact awaited sequence the async Discord chat handler runs.
        await InvokeSafePublishAsyncAsync(service, typed, nameof(DiscordChatMessageEvent));
        await InvokeSafePublishAsyncAsync(service, generic, nameof(ChatMessageReceivedEvent));

        Assert.Equal(
            new[] { nameof(DiscordChatMessageEvent), nameof(ChatMessageReceivedEvent) },
            bus.CompletedSnapshot());
    }

    // ------------------------------------------------------------------
    // Ordering (Kick, fu-159355fd-1): sync callbacks fire-and-forget the
    // helper; the guarantee is synchronous ENTRY into PublishAsync on
    // the callback thread, in typed-before-generic order. Invoking the
    // helper exactly as the callback does (discarded, unawaited) on the
    // caller thread must enter the bus in that order/thread.
    // ------------------------------------------------------------------

    [Fact]
    public void KickSafePublish_EntersBusOnCallerThreadInTypedBeforeGenericOrder()
    {
        var logger = new CapturingLogger<KickLibChatService>();
        var bus = new EntryRecordingBus();
        using var service = new KickLibChatService(logger, new Wave2TestDataService(), bus);

        var callerThreadId = Environment.CurrentManagedThreadId;

        // Fire-and-forget, exactly like the sync Kick callback sites.
        _ = InvokeSafePublishFireAndForget(service,
            new VyralBot.Integrations.Kick.Events.KickChatMessageEvent
            {
                Source = "Kick",
                Channel = "somechannel",
                Username = "alice",
                UserId = "42",
                Message = "hello",
                DisplayName = "Alice"
            },
            nameof(VyralBot.Integrations.Kick.Events.KickChatMessageEvent));
        _ = InvokeSafePublishFireAndForget(service,
            new ChatMessageReceivedEvent { Source = "Kick", Platform = "Kick", Username = "alice", Message = "hello" },
            nameof(ChatMessageReceivedEvent));

        var entries = bus.Snapshot();
        Assert.Equal(2, entries.Length);
        Assert.Equal(nameof(VyralBot.Integrations.Kick.Events.KickChatMessageEvent), entries[0].EventName);
        Assert.Equal(nameof(ChatMessageReceivedEvent), entries[1].EventName);
        Assert.All(entries, e => Assert.Equal(callerThreadId, e.ThreadId));
    }

    private static Task InvokeSafePublishFireAndForget(object service, IEvent evt, string eventName)
    {
        var type = service.GetType();
        var method = type
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Instance)
            .FirstOrDefault(m => m.Name == "SafePublishAsync"
                                 && m.IsGenericMethodDefinition
                                 && m.GetParameters().Length == 2)
            ?? throw new InvalidOperationException($"{type.Name}.SafePublishAsync moved — update the #56 tests");

        var closed = method.MakeGenericMethod(evt.GetType());
        return (Task)closed.Invoke(service, new object[] { evt, eventName })!;
    }

    // ------------------------------------------------------------------
    // Site routing pin: exactly one PublishAsync in DiscordService (the
    // helper's own), five SafePublishAsync call sites (one per event
    // site), PublishConnectionChangedAsync deleted, chat/member/boost
    // sites awaited (ordering) and connection-changed invoked directly.
    // ------------------------------------------------------------------

    [Fact]
    public void DiscordService_AllPublishSites_RouteThroughSafePublishAsync()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root (VyralBot/src) from " + AppContext.BaseDirectory);

        var path = Path.Combine(root, "VyralBot/src/VyralBot.Integrations/Discord/DiscordService.cs");
        Assert.True(File.Exists(path), $"Expected source file at {path}");
        var source = File.ReadAllText(path);

        // Exactly one direct PublishAsync — inside the helper. The four
        // inline try/catch blocks and the PublishConnectionChangedAsync
        // wrapper are gone.
        Assert.Equal(1, CountOccurrences(source, "_eventBus.PublishAsync("));
        Assert.DoesNotContain("PublishConnectionChangedAsync", source);

        // Five routed sites, each naming its event.
        Assert.Equal(5, CountOccurrences(source, "SafePublishAsync("));
        Assert.Contains("await SafePublishAsync(discordEvent, nameof(DiscordChatMessageEvent))", source);
        Assert.Contains("await SafePublishAsync(genericEvent, nameof(ChatMessageReceivedEvent))", source);
        Assert.Contains("await SafePublishAsync(joinedEvent, nameof(DiscordMemberJoinedEvent))", source);
        Assert.Contains("await SafePublishAsync(boostEvent, nameof(DiscordBoostEvent))", source);
        Assert.Contains("_ = SafePublishAsync(connectionEvent, nameof(PlatformConnectionChangedEvent))", source);

        // Typed before generic in source order (supplements the
        // behavioural completion-order pin above).
        var typedAt = source.IndexOf("await SafePublishAsync(discordEvent", StringComparison.Ordinal);
        var genericAt = source.IndexOf("await SafePublishAsync(genericEvent", StringComparison.Ordinal);
        Assert.True(typedAt >= 0 && genericAt > typedAt,
            "Discord chat typed publish must precede the generic publish");
    }
}
