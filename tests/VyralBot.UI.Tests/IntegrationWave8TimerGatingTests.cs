using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using VyralBot.Core.Models;
using VyralBot.Core.Services.EventBus;
using VyralBot.Data.Entities;
using VyralBot.UI.Services;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// WAVE-8 INTEGRATION: CommandTimerService's streamer.bot-style chat-activity
/// gate (MinimumMessages) end to end — real EventBus delivery of
/// <see cref="ChatMessageReceivedEvent"/> into the per-platform counters, the
/// gated fire, the Twitch send and the LastRunAt stamp.
///
/// SEAM NOTE (why reflection): CommandTimerService ticks on an INTERNAL
/// hardcoded 30s <c>System.Threading.Timer</c>; <c>TickAsync</c> is private
/// and there is no injectable clock or public tick. Rather than sleeping 30+
/// seconds per tick, the test drives the REAL private TickAsync via reflection
/// — the production code path. Just after StartAsync the harness swaps the
/// 30s timer for a never-firing one (the swap happens immediately, long
/// before the 30s due time; StopAsync still disposes whatever timer is
/// installed), because a slow full-suite run must not let the real timer
/// fire a background tick that collides with the manual tick's reentrancy
/// guard. The EventBus handoff (publish → background dispatcher →
/// subscription handler) is awaited on a SIGNAL, not a wall clock: a harness
/// barrier handler completes a TaskCompletionSource only after observing —
/// under the service's own counter lock — that the message was counted. The
/// only timeout is a 60s diagnostic backstop so a genuinely broken dispatch
/// fails loudly instead of hanging the suite; correctness never depends on
/// it (see the Dispatch_Delayed_Beyond_OldDeadline regression test, which
/// holds dispatch ~6s — past the old 5s harness deadline that flaked under
/// parallel load, issue #151). All counter reads take the service's
/// _counterLock; the previous unlocked Dictionary reads raced the handler's
/// locked writes. If TickAsync is ever renamed, these tests fail loudly and
/// should be replaced by a public tick seam, not by sleeps.
/// </summary>
public class IntegrationWave8TimerGatingTests
{
    private static readonly MethodInfo TickMethod =
        typeof(CommandTimerService).GetMethod("TickAsync", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("CommandTimerService.TickAsync seam not found — replace these tests with a public tick seam");

    private static readonly FieldInfo TickTimerField =
        typeof(CommandTimerService).GetField("_tickTimer", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("CommandTimerService._tickTimer seam not found");

    private static readonly FieldInfo CountersField =
        typeof(CommandTimerService).GetField("_messagesSinceFire", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("CommandTimerService._messagesSinceFire seam not found");

    private static readonly FieldInfo CounterLockField =
        typeof(CommandTimerService).GetField("_counterLock", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("CommandTimerService._counterLock seam not found");

    [Fact]
    public async Task MinimumMessages_Two_OneMessage_NoFire_TwoMessages_Fire()
    {
        var h = new TimerHarness(minimumMessages: 2);
        await h.StartAsync();
        try
        {
            // 1st chat message arrives → gate still closed on the first tick.
            await h.PublishChatAsync("viewer_one", "hello");
            await TickAsync(h.Service);
            Assert.Empty(h.Twitch.SentMessages);
            Assert.Null(h.Timer.LastRunAt); // gate does NOT consume the slot

            // 2nd chat message → gate open → timer fires, sends the command's
            // response to Twitch and stamps LastRunAt (and zeroes the counter,
            // re-arming the chat gate).
            await h.PublishChatAsync("viewer_two", "world");
            await TickAsync(h.Service);
            Assert.Equal("Follow us everywhere!", Assert.Single(h.Twitch.SentMessages));
            Assert.NotNull(h.Timer.LastRunAt);

            // Re-arm the chat gate with two fresh messages, then tick: the
            // gate is open but the INTERVAL guard (LastRunAt just stamped,
            // IntervalMinutes not elapsed) still holds — no second send.
            await h.PublishChatAsync("viewer_three", "chat");
            await h.PublishChatAsync("viewer_four", "chat chat");
            await TickAsync(h.Service);
            Assert.Single(h.Twitch.SentMessages);
        }
        finally
        {
            await h.StopAsync();
        }
    }

    [Fact]
    public async Task Chat_Counter_Is_PerPlatform_Kick_Chatter_Never_Arms_A_Twitch_Timer()
    {
        var h = new TimerHarness(minimumMessages: 2);
        await h.StartAsync();
        try
        {
            // Plenty of KICK activity — the Twitch-targeted timer stays gated.
            await h.PublishChatAsync("kick_viewer_1", "hey", platform: "Kick");
            await h.PublishChatAsync("kick_viewer_2", "ho", platform: "Kick");
            await TickAsync(h.Service);
            Assert.Empty(h.Twitch.SentMessages);
            Assert.Null(h.Timer.LastRunAt);

            // One Twitch message is still below the threshold of two.
            await h.PublishChatAsync("twitch_viewer_1", "hi");
            await TickAsync(h.Service);
            Assert.Empty(h.Twitch.SentMessages);
            Assert.Null(h.Timer.LastRunAt);

            // Reaching two TWITCH messages opens the gate; the send goes to
            // the timer's target platform (Twitch), never Kick.
            await h.PublishChatAsync("twitch_viewer_2", "hi again");
            await TickAsync(h.Service);
            Assert.Equal("Follow us everywhere!", Assert.Single(h.Twitch.SentMessages));
            Assert.Empty(h.Kick.SentMessages);
        }
        finally
        {
            await h.StopAsync();
        }
    }

    [Fact]
    public async Task Start_Subscribes_To_Chat_Stop_Unsubscribes_And_Clears_Counters()
    {
        var h = new TimerHarness(minimumMessages: 1);
        var baseline = h.Bus.SubscriptionCount;

        await h.StartAsync();
        Assert.True(h.Service.IsRunning);
        Assert.Equal(baseline + 1, h.Bus.SubscriptionCount); // exactly one service chat subscription above the harness baseline

        // Arm the gate with one message, then stop: the counters and the
        // subscription are dropped, so a post-stop message re-subscribes to
        // nothing and a (reflection-driven) tick stays quiet even though the
        // gate had been armed before the stop.
        await h.PublishChatAsync("viewer_one", "hello");
        await h.StopAsync();

        Assert.False(h.Service.IsRunning);
        Assert.Equal(baseline, h.Bus.SubscriptionCount);

        // Post-stop chat reaches no subscriber (nothing to wait for — publish
        // directly, do NOT use the counting helper) and a driven tick is a
        // no-op because the scheduler is stopped.
        await h.Bus.PublishAsync(new ChatMessageReceivedEvent
        {
            Source = "Wave8Test",
            Platform = "Twitch",
            Channel = "vyralhq",
            Username = "viewer_two",
            Message = "ghost message"
        });
        await TickAsync(h.Service); // _tickTimer == null → immediate return
        Assert.Empty(h.Twitch.SentMessages);
        Assert.Null(h.Timer.LastRunAt);
    }

    /// <summary>
    /// Regression for issue #151: the previous harness waited for the chat
    /// counter with a 5s wall-clock deadline, so any load-delayed EventBus
    /// dispatch (full-suite parallel runs) flaked with a TimeoutException
    /// even though the message was counted moments later. Here dispatch is
    /// DELIBERATELY held ~6s (past the old deadline) by occupying all four
    /// EventBus handler slots with gated handlers for an unrelated event
    /// type; the signal-gated publish must still complete the moment the
    /// gate is released and the timer must then fire normally.
    /// </summary>
    [Fact]
    public async Task Dispatch_Delayed_Beyond_OldDeadline_StillGatesCorrectly_AfterRelease()
    {
        var h = new TimerHarness(minimumMessages: 1);
        await h.StartAsync();
        // Async gate: handlers await the release signal instead of blocking
        // their EventBus threadpool threads on it. The EventBus still holds
        // each handler's semaphore slot across the await, so all four slots
        // stay occupied (the chat handler queues behind them) while no
        // thread is blocked waiting.
        var gateRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var gateSubscriptionIds = new List<Guid>();
        try
        {
            for (var i = 0; i < 4; i++)
            {
                gateSubscriptionIds.Add(await h.Bus.SubscribeAsync<GateHolderEvent>(async _ =>
                {
                    if (Interlocked.Increment(ref entered) >= 4)
                    {
                        allEntered.TrySetResult();
                    }

                    await gateRelease.Task;
                }));
            }

            await h.Bus.PublishAsync(new GateHolderEvent { Source = "TimerGatingRegression" });
            try
            {
                await allEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                Assert.Fail("gated handlers never entered");
            }

            // The service handler for this message queues behind the held
            // semaphore slots, so the publish signal cannot complete until
            // the release below — ~6s later, past the old 5s deadline.
            var publishTask = h.PublishChatAsync("viewer_one", "hello");
            await Task.Delay(TimeSpan.FromSeconds(6));
            gateRelease.TrySetResult();
            await publishTask;

            await TickAsync(h.Service);
            Assert.Equal("Follow us everywhere!", Assert.Single(h.Twitch.SentMessages));
            Assert.NotNull(h.Timer.LastRunAt);
        }
        finally
        {
            gateRelease.TrySetResult();
            foreach (var subscriptionId in gateSubscriptionIds)
            {
                h.Bus.Unsubscribe(subscriptionId);
            }

            await h.StopAsync();
        }
    }

    /// <summary>Event type only the regression test's gated handlers subscribe to.</summary>
    private sealed record GateHolderEvent : EventBase;

    // ------------------------------------------------------------------
    // helpers
    // ------------------------------------------------------------------

    private sealed class TimerHarness
    {
        public IntegrationWave8DataService Data { get; } = new();
        public IntegrationWave8TwitchService Twitch { get; } = new();
        public IntegrationWave8KickService Kick { get; } = new();
        public EventBus Bus { get; } = new(NullLogger<EventBus>.Instance);
        public CommandTimerService Service { get; }
        public CommandTimer Timer { get; }

        private readonly Dictionary<string, int> _counters;
        private readonly object _counterLock;
        private readonly CancellationTokenSource _barrierCts = new();
        private string? _awaitedUsername;
        private string? _awaitedPlatform;
        private int _awaitedTarget;
        private TaskCompletionSource? _awaitedSignal;

        public TimerHarness(int minimumMessages)
        {
            Data.CommandsByName["!socials"] = new Command
            {
                Id = "cmd-socials",
                Name = "!socials",
                Response = "Follow us everywhere!",
                Permission = "Everyone"
            };
            Timer = new CommandTimer
            {
                Id = "timer-socials",
                Name = "Socials",
                CommandName = "!socials",
                IntervalMinutes = 30,
                MinimumMessages = minimumMessages,
                TargetPlatform = "Twitch",
                IsEnabled = true,
                LastRunAt = null
            };
            Data.CommandTimers[Timer.Id] = Timer;

            Service = new CommandTimerService(
                NullLogger<CommandTimerService>.Instance,
                Data,
                Twitch,
                Kick,
                new IntegrationWave8DiscordBotManager(),
                new IntegrationWave8YouTubeService(),
                new IntegrationWave8VariableReplacement(),
                Bus);

            _counters = (Dictionary<string, int>)(CountersField.GetValue(Service)
                ?? throw new InvalidOperationException("_messagesSinceFire field not found"));
            _counterLock = CounterLockField.GetValue(Service)
                ?? throw new InvalidOperationException("_counterLock field not found");

            // Barrier subscription (present from construction, so the
            // subscription-count assertions in the lifecycle test stay
            // relative to a baseline that includes it). It completes the
            // awaited publish's signal once the service has counted the
            // message — see OnBarrierChatAsync.
            Bus.Subscribe<ChatMessageReceivedEvent>(OnBarrierChatAsync);
        }

        /// <summary>
        /// Starts the service, then swaps its real 30s tick timer for a
        /// never-firing one so no background tick can fire during the test
        /// and collide with the reflection-driven manual ticks. The swap is
        /// immediate (far inside the 30s due time); only the installed timer
        /// object differs — TickAsync, IsRunning and StopAsync disposal all
        /// behave exactly as production.
        /// </summary>
        public async Task StartAsync()
        {
            await Service.StartAsync();

            var original = (Timer?)TickTimerField.GetValue(Service);
            TickTimerField.SetValue(
                Service,
                new Timer(_ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan));
            original?.Dispose();
        }

        /// <summary>
        /// Cancels any pending barrier wait (so its polling handler exits
        /// instead of spinning on an abandoned bus) and stops the service.
        /// Safe to call more than once, mirroring Service.StopAsync.
        /// </summary>
        public async Task StopAsync()
        {
            _barrierCts.Cancel();
            await Service.StopAsync();
        }

        /// <summary>
        /// Publishes a chat message through the REAL EventBus and completes
        /// only when the service's subscription has counted it. Completion is
        /// gated on the barrier handler's signal (see OnBarrierChatAsync),
        /// not on elapsed time: the 60s bound below is purely a diagnostic
        /// backstop so a genuinely broken dispatch fails loudly instead of
        /// hanging the suite. It is deliberately far beyond any plausible
        /// load delay — under full-suite parallel load correctness must not
        /// depend on wall-clock dispatch latency (issue #151).
        /// </summary>
        public async Task PublishChatAsync(string username, string message, string platform = "Twitch")
        {
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _awaitedUsername = username;
            _awaitedPlatform = platform;
            _awaitedTarget = GetLockedCount(platform) + 1;
            _awaitedSignal = signal;

            await Bus.PublishAsync(new ChatMessageReceivedEvent
            {
                Source = "Wave8Test",
                Platform = platform,
                Channel = "vyralhq",
                Username = username,
                Message = message
            });

            try
            {
                await signal.Task.WaitAsync(TimeSpan.FromSeconds(60), _barrierCts.Token);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException(
                    $"CommandTimerService did not count the {platform} chat message within 60s "
                    + $"(expected {platform} >= {_awaitedTarget}; observed counters: {SnapshotLockedCounters()}) — "
                    + "the EventBus background dispatch never reached the subscription handler");
            }
        }

        /// <summary>
        /// Harness barrier handler: for the currently awaited publish (matched
        /// by its unique username), completes the publish signal only after
        /// observing — under the service's own counter lock — that the
        /// counter reached the expected value. EventBus dispatches handlers
        /// concurrently, so this handler cannot assume it runs after the
        /// service's handler; the locked observation is what makes the
        /// signal sound. Occupies one of the bus's four handler slots while
        /// polling asynchronously, leaving slots for the service handler.
        /// </summary>
        private async Task OnBarrierChatAsync(ChatMessageReceivedEvent evt)
        {
            var username = _awaitedUsername;
            var platform = _awaitedPlatform;
            var target = _awaitedTarget;
            var signal = _awaitedSignal;
            if (signal is null || platform is null
                || !string.Equals(evt.Username, username, StringComparison.Ordinal))
            {
                return;
            }

            while (!_barrierCts.IsCancellationRequested)
            {
                if (GetLockedCount(platform) >= target)
                {
                    signal.TrySetResult();
                    return;
                }

                try
                {
                    await Task.Delay(10, _barrierCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        /// <summary>Counter read under the service's own lock (the handler writes under it).</summary>
        private int GetLockedCount(string platform)
        {
            lock (_counterLock)
            {
                return _counters.TryGetValue(platform, out var count) ? count : 0;
            }
        }

        private string SnapshotLockedCounters()
        {
            lock (_counterLock)
            {
                return _counters.Count == 0
                    ? "(no counters at all)"
                    : string.Join(", ", _counters.Select(kv => $"{kv.Key}={kv.Value}"));
            }
        }
    }

    /// <summary>Drives the service's private tick (see the class doc for why).</summary>
    private static Task TickAsync(CommandTimerService service)
        => (Task)(TickMethod.Invoke(service, null) ?? throw new InvalidOperationException("TickAsync returned null"));
}
