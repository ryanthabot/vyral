using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Services.Audio;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.Security;
using VyralBot.Data;
using VyralBot.Data.Entities;
using VyralBot.Integrations.Lights;
using VyralBot.UI.Services;
using VyralBot.UI.ViewModels;
using VyralBot.Workflows.Models;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #372 (round-18 late reviewer residuals), reproduction probes written
/// before any fix:
/// 1. WebServer: a host disposal that times out its 5s bound (#347) is
///    abandoned untracked — a later Stop/Dispose never reaps it and the log
///    still claims a clean "Web server stopped".
/// 2. FlowEditor: (a) SaveAsync clears dirty/drafts even when a sub-persist
///    (component sync / per-platform replies) failed; (b) BuildRow mints a
///    fresh GUID per call, so a re-save that rebuilds the row duplicates it.
/// 3. Lights: a drip-fed webhook error body blocks the error-body read
///    (caller token often None from deck/chat) while LightsManager holds the
///    shared effect lock across the call.
/// 4. Scrubber: the #345 re-arm drops the benign word after a consumed
///    credential token that does not end in a separator run / wrapped scheme.
/// </summary>
public class Issue372ScrubberTests
{
    [Theory]
    // Benign following word must survive a trailing-delimiter consumed
    // token ("token;"): it is not a run-end or wrapped-scheme shape, so
    // it must not re-arm the skip onto "expired" (#372, preserved by
    // #432). Issue #432 supersedes the #372 bare-tail pin: a consumed
    // token whose tail is a bare sensitive key name ("foo:access_token")
    // itself expects its spaced value, so the following word is dropped
    // at all three re-arm sites (see ReasonPhraseScrubbing432Tests for
    // the credential forms).
    [InlineData("Oops Authorization: token; expired", "Oops expired")]
    [InlineData("Oops Authorization: foo:access_token expired", "Oops")]
    // Same narrowing at the spaced-key glued-value re-arm site (#372):
    // "token :<glued>" consumes the glued token; a trailing-delimiter
    // glued value must not re-arm onto "expired", while a bare-tail
    // glued value re-arms per #432.
    [InlineData("Oops token :foo:access_token expired", "Oops")]
    [InlineData("Oops token :token; expired", "Oops expired")]
    // Third re-arm site (#372 review round): a \uXXXX-escaped bare key
    // ("tok\u0065n") consumes the following spaced token as its value;
    // a trailing-delimiter consumed token must not re-arm onto
    // "expired" there either, while a bare-tail token re-arms per #432.
    [InlineData("Oops tok\\u0065n foo:access_token expired", "Oops")]
    [InlineData("Oops tok\\u0065n token; expired", "Oops expired")]
    public void Scrub_ConsumedCredentialToken_NotEndingInRunOrScheme_KeepsBenignWord(string reason, string expected)
    {
        Assert.Equal(expected, ReasonPhraseScrubber.Scrub(reason));
    }

    [Theory]
    // Run-end / wrapped-scheme continuations (#339/#362) must still
    // re-arm: the real credential after them is dropped, trailing word kept.
    [InlineData("Oops Authorization: token;== SECRET_REASON_372 trailing")]
    [InlineData("Oops Authorization: token;==Bearer SECRET_REASON_372 trailing")]
    [InlineData("Oops Authorization: token;Bearer== SECRET_REASON_372 trailing")]
    [InlineData("Oops Authorization: foo==access_token SECRET_REASON_372 trailing")]
    [InlineData("Oops Authorization: Bearer SECRET_REASON_372 trailing")]
    [InlineData("Oops token :token;== SECRET_REASON_372 trailing")]
    [InlineData("Oops token :foo==access_token SECRET_REASON_372 trailing")]
    // Third-site controls (#372 review round): run continuation after a
    // \u-escaped bare key still re-arms to the real credential, and
    // \u-escaped scheme tails re-arm at the empty-assignment /
    // spaced-key sites via the bounded-decode tail check.
    [InlineData("Oops tok\\u0065n token;== SECRET_REASON_372 trailing")]
    [InlineData("Oops Authorization: a:b:\\u0042earer SECRET_REASON_372 trailing")]
    [InlineData("Oops token :a:b:\\u0042earer SECRET_REASON_372 trailing")]
    public void Scrub_RunOrWrappedSchemeContinuation_StillRedactsSecretKeepsTrailing(string reason)
    {
        var result = ReasonPhraseScrubber.Scrub(reason);
        Assert.DoesNotContain("SECRET_REASON_372", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trailing", result);
    }
}

public class Issue372FlowCommandRowIdentityTests
{
    private static Workflow CommandFlow(string workflowId = "flow-372-1") => new()
    {
        Id = workflowId,
        Name = "Say No",
        Trigger = new WorkflowTrigger
        {
            Type = WorkflowTriggerTypes.Command,
            CommandName = "sayno372",
            CommandPrefix = "!"
        },
        Nodes =
        {
            new WorkflowNode
            {
                Id = "n1",
                Type = "send_message",
                Config = new Dictionary<string, string> { ["text"] = "no" }
            }
        }
    };

    [Fact]
    public void BuildRow_SameWorkflowTwice_StableRowIdentity()
    {
        var first = FlowCommandRowBuilder.BuildRow(CommandFlow());
        var second = FlowCommandRowBuilder.BuildRow(CommandFlow());

        Assert.Equal(first.Id, second.Id);
    }

    [Fact]
    public void BuildRow_DifferentWorkflows_DifferentRowIdentity()
    {
        var first = FlowCommandRowBuilder.BuildRow(CommandFlow("flow-372-1"));
        var second = FlowCommandRowBuilder.BuildRow(CommandFlow("flow-372-2"));

        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact]
    public async Task RebuiltRow_SavedTwice_UpsertsSingleRowByName()
    {
        // The re-save duplicate shape (#372 item 2b): the row is rebuilt
        // (fresh object, same workflow) and saved again; stable identity
        // makes SaveCommandAsync's upsert-by-id update the one row
        // instead of inserting a second same-name row.
        var path = Path.Combine(Path.GetTempPath(), $"vyral-issue372-row-{Guid.NewGuid():N}.db");
        var svc = new DapperDataService($"Data Source={path}", NullLogger<DapperDataService>.Instance);
        await svc.EnsureDatabaseCreatedAsync();

        await svc.SaveCommandAsync(FlowCommandRowBuilder.BuildRow(CommandFlow(), "bot-372"));
        await svc.SaveCommandAsync(FlowCommandRowBuilder.BuildRow(CommandFlow(), "bot-372"));

        var rows = (await svc.GetCommandsAsync()).Where(c => c.Name == "sayno372").ToList();
        Assert.Single(rows);
    }
}

public class Issue372WebhookDripLockTests
{
    /// <summary>Yields one byte, then drips forever (until its read token fires).</summary>
    private sealed class DripStream : Stream
    {
        private bool _first = true;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_first)
            {
                _first = false;
                buffer.Span[0] = (byte)'x';
                return 1;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    [Fact]
    public async Task SetPower_DripFedErrorBody_CompletesWithinBoundAndReleasesEffectLock()
    {
        var calls = 0;
        var handler = new RecordingHandler((_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StreamContent(new DripStream())
                };
            }

            return RecordingHandler.Ok();
        });
        var manager = new LightsManager(
            () => Task.FromResult(new LightsConfig(
                "Webhook",
                WebhookUrl: "https://example.com/lights",
                RequireLive: false,
                PowerDebounceMs: 0)),
            handler);

        // Deck/chat pass CancellationToken.None: nothing cancels this call
        // except the client's own error-body bound.
        var first = manager.SetPowerAsync(on: true);
        var winner = await Task.WhenAny(first, Task.Delay(TimeSpan.FromSeconds(12)));
        Assert.True(winner == first,
            "SetPowerAsync hung >12s on a drip-fed webhook error body while holding the shared effect lock");

        var firstResult = await first;
        Assert.Contains("500", firstResult, StringComparison.Ordinal);

        // The effect lock was released: a following power change runs
        // (handler now answers 200) instead of AlreadyRunning forever.
        var second = await manager.SetPowerAsync(on: false);
        Assert.Contains("off", second, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(LightsManager.AlreadyRunningMessage, second, StringComparison.Ordinal);
    }
}

/// <summary>
/// FlowEditor sub-persist dirty probe (#372 item 2a): fault the component
/// sync step's workflow read so the component sub-flows cannot sync; the
/// main flow saves, but the editor must stay dirty (and keep its draft)
/// instead of clearing dirty/drafts as if everything persisted.
/// </summary>
public class Issue372FlowEditorDirtyTests
{
    private sealed class NoOpBus : IEventBus
    {
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
            where TEvent : IEvent => Task.CompletedTask;

        public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default)
            where TEvent : IEvent => Task.FromResult(Guid.NewGuid());

        public void Unsubscribe(Guid subscriptionId) { }

        public int SubscriptionCount => 0;
    }

    private class FaultingDataHandler : DispatchProxy
    {
        public IDataService Inner { get; set; } = null!;
        public int GetWorkflowsFailuresRemaining { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod == null)
            {
                return null;
            }

            if (targetMethod.Name == nameof(IDataService.GetWorkflowsAsync) && GetWorkflowsFailuresRemaining > 0)
            {
                GetWorkflowsFailuresRemaining--;
                throw new InvalidOperationException("simulated GetWorkflowsAsync failure (issue #372 probe)");
            }

            try
            {
                return targetMethod.Invoke(Inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                throw ex.InnerException;
            }
        }
    }

    private static string DraftPathFor(string workflowId) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Vyral", "FlowDrafts", $"{workflowId}.json");

    private static FlowEditorViewModel CreateViewModel(IDataService svc)
    {
        var twitch = new IntegrationWave8TwitchService();
        var kick = new IntegrationWave8KickService();
        var botManager = new IntegrationWave8DiscordBotManager();
        var sender = new WorkflowMessageSender(
            NullLogger<WorkflowMessageSender>.Instance,
            twitch,
            kick,
            botManager,
            new IntegrationWave8DiscordService());

        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();

        var triggers = new WorkflowTriggerService(
            NullLogger<WorkflowTriggerService>.Instance,
            svc,
            new NoOpBus(),
            provider,
            sender,
            twitch,
            kick);

        var bridge = new WorkflowDiscordBridge(botManager, NullLogger<WorkflowDiscordBridge>.Instance);
        var marketplace = new MarketplaceService(svc, NullLogger<MarketplaceService>.Instance);

        return new FlowEditorViewModel(
            svc,
            triggers,
            bridge,
            marketplace,
            NullLogger<FlowEditorViewModel>.Instance);
    }

    [Fact]
    public async Task SaveAsync_ComponentSyncFails_StaysDirtyAndKeepsDraft()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vyral-issue372-{Guid.NewGuid():N}.db");
        var inner = new DapperDataService($"Data Source={path}", NullLogger<DapperDataService>.Instance);
        await inner.EnsureDatabaseCreatedAsync();

        var proxy = DispatchProxy.Create<IDataService, FaultingDataHandler>();
        var handler = (FaultingDataHandler)(object)proxy;
        handler.Inner = inner;

        var workflowId = Guid.NewGuid().ToString("N");
        var draftPath = DraftPathFor(workflowId);
        Directory.CreateDirectory(Path.GetDirectoryName(draftPath)!);
        if (File.Exists(draftPath))
        {
            File.Delete(draftPath);
        }

        FlowEditorViewModel? vm = null;
        try
        {
            vm = CreateViewModel(proxy);
            var workflow = new Workflow
            {
                Id = workflowId,
                Name = "Links flow 372",
                Enabled = true,
                Trigger = new WorkflowTrigger
                {
                    Type = WorkflowTriggerTypes.Manual
                },
                Nodes =
                {
                    new WorkflowNode
                    {
                        Id = "n1",
                        Type = "send_message",
                        Config = new Dictionary<string, string> { ["text"] = "hi" }
                    }
                }
            };
            await vm.InitializeAsync(workflow, null);
            vm.FlowName = "Links flow 372 edited";

            // A pre-save draft exists (written after Initialize, mirroring
            // the #349 harness, so restore-on-open cannot consume it).
            await File.WriteAllTextAsync(draftPath, "{}");

            // Fault only the component-sync read. (A manual trigger's
            // availability check never reads workflows, so one failure
            // lands exactly on the sync step and the reload after it is
            // clean — the #349 harness's count of two is for command
            // triggers, whose availability check reads first.)
            handler.GetWorkflowsFailuresRemaining = 1;

            await vm.SaveAsync();

            Assert.Contains("component sub-flows could not be fully synced", vm.StatusText);
            Assert.True(vm.IsDirty,
                "Component sub-flow sync failed but SaveAsync cleared dirty: the unsynced sub-flows look saved");
            Assert.True(File.Exists(draftPath),
                "Draft was deleted although the component sub-flows did not persist");
        }
        finally
        {
            if (vm != null)
            {
                try { await vm.ShutdownAsync(); } catch { /* cleanup only */ }
            }
            if (File.Exists(draftPath))
            {
                File.Delete(draftPath);
            }
        }
    }
}

/// <summary>
/// WebServer pending-disposal probe (#372 item 1): stage a host whose
/// disposal is releasable on demand, time out the 5s bound in StopAsync,
/// then release it and require the NEXT lifecycle call to reap the tracked
/// pending disposal (and the timeout stop to not log a clean stop).
/// Runs in the broadcaster collection: owns the static audio slot.
/// </summary>
[Collection(SoundServiceBroadcasterCollectionDefinition.Name)]
public class Issue372WebServerPendingDisposalTests
{
    private sealed class ListLogger : ILogger<WebServerService>
    {
        public List<string> Messages { get; } = new();
        private readonly object _gate = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
            {
                Messages.Add(formatter(state, exception));
            }
        }

        public bool ContainsExact(string message)
        {
            lock (_gate)
            {
                return Messages.Contains(message);
            }
        }
    }

    private sealed class ControllableDisposable : IAsyncDisposable
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim DisposeStarted { get; } = new(false);

        public ValueTask DisposeAsync()
        {
            DisposeStarted.Set();
            return new ValueTask(_release.Task);
        }

        public void Release() => _release.TrySetResult();
    }

    private static FieldInfo RequiredField(string name) =>
        typeof(WebServerService).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException($"WebServerService.{name} moved — update the #372 tests");

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"Timed out waiting for {what}.");
            }
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task StopWithTimedOutDisposal_NextLifecycleCallReapsPendingDisposal()
    {
        var previousBroadcaster = AudioWebSocketBroadcaster.BroadcastAsync;
        AudioWebSocketBroadcaster.BroadcastAsync = null;
        AudioWebSocketBroadcaster.ResetClientCount();

        var logger = new ListLogger();
        var eventBus = new EventBus(NullLogger<EventBus>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        var provider = services.BuildServiceProvider();
        var server = new WebServerService(logger, provider);

        WebApplication? stagedApp = null;
        ControllableDisposable? hanging = null;
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddSingleton<ControllableDisposable>();
            stagedApp = builder.Build();
            hanging = stagedApp.Services.GetRequiredService<ControllableDisposable>();

            RequiredField("_generation").SetValue(server, 1);
            RequiredField("_cts").SetValue(server, new CancellationTokenSource());
            RequiredField("_runTask").SetValue(server, Task.CompletedTask);
            RequiredField("_app").SetValue(server, stagedApp);

            var stopTask = Task.Run(() => server.StopAsync());
            await WaitUntilAsync(() => hanging.DisposeStarted.IsSet, "the staged stop to reach host disposal");
            await stopTask.WaitAsync(TimeSpan.FromSeconds(15));

            // The timed-out disposal must be tracked, not abandoned, and
            // the stop must not claim a clean unconditional stopped state.
            // (Rebased onto #377's per-port tracking: the slot is the
            // _pendingDisposals dictionary keyed by bound port.)
            var pendingField = typeof(WebServerService).GetField(
                "_pendingDisposals", BindingFlags.NonPublic | BindingFlags.Instance);
            var pendingAfterTimeout = pendingField?.GetValue(server) as IDictionary;
            Assert.True(pendingAfterTimeout is { Count: > 0 },
                "Timed-out host disposal was not tracked as pending (_pendingDisposals): a later Stop/Dispose cannot retry/reap it");
            Assert.False(logger.ContainsExact("Web server stopped"),
                "StopAsync claimed a clean 'Web server stopped' while the host disposal was still pending");

            // Let the abandoned disposal finish, then the next lifecycle
            // call (Stop again) must reap the tracked pending disposal.
            hanging.Release();
            await Task.Run(() => server.StopAsync()).WaitAsync(TimeSpan.FromSeconds(15));

            var pendingAfterReap = pendingField!.GetValue(server) as IDictionary;
            Assert.True(pendingAfterReap is { Count: 0 },
                "Second StopAsync did not reap the tracked pending disposal");
        }
        finally
        {
            hanging?.Release();
            try { await Task.Run(() => server.Dispose()).WaitAsync(TimeSpan.FromSeconds(15)); } catch { }
            eventBus.Dispose();
            provider.Dispose();
            AudioWebSocketBroadcaster.BroadcastAsync = previousBroadcaster;
            AudioWebSocketBroadcaster.ResetClientCount();
        }
    }
}
