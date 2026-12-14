using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using VyralBot.Core.Services.Performance;

namespace VyralBot.Core.Services.EventBus;

/// <summary>
/// High-performance event bus using System.Threading.Channels.
/// Provides concurrent, async pub/sub messaging with bounded capacity and concurrency limiting.
/// Compliant with CONTEXT_MASTER.md requirements: 500 capacity, max 4 concurrent handlers.
/// </summary>
public class EventBus : IEventBus, IDisposable
{
    private readonly ILogger<EventBus> _logger;
    private readonly ConcurrentDictionary<Type, ConcurrentDictionary<Guid, Delegate>> _subscriptions = new();
    private readonly Channel<(IEvent Event, Type EventType)> _eventChannel;
    private readonly SemaphoreSlim _handlerSemaphore;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _processingTask;
    private readonly IMetricsRegistry? _metrics;
    // Dispatch tasks launched by the reader loop and not yet finished.
    // Accessed only by ProcessEventsAsync (single reader), so a plain
    // HashSet needs no lock. Bounded by MaxInFlightEvents (see reader).
    private readonly HashSet<Task> _inFlightDispatches = new();
    private bool _disposed;
    private const int MaxConcurrentHandlers = 4;
    private const int ChannelCapacity = 500;
    // How many events the reader may dispatch ahead of handler completion.
    // The global 4-handler semaphore still caps executing handlers; this
    // bound stops the reader draining the channel into an unbounded pile
    // of waiting dispatch tasks during a flood, leaving burst buffering
    // (and DropOldest) to the bounded channel where it belongs.
    private const int MaxInFlightEvents = MaxConcurrentHandlers * 4;

    public int SubscriptionCount => _subscriptions.Sum(kvp => kvp.Value.Count);

    public EventBus(ILogger<EventBus> logger, IMetricsRegistry? metrics = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _metrics = metrics;

        // Create BOUNDED channel with DropOldest policy for backpressure
        _eventChannel = Channel.CreateBounded<(IEvent, Type)>(new BoundedChannelOptions(ChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        // Limit concurrent handler execution to 4
        _handlerSemaphore = new SemaphoreSlim(MaxConcurrentHandlers, MaxConcurrentHandlers);

        // Start background processing task
        _processingTask = Task.Run(ProcessEventsAsync);

        _logger.LogInformation("EventBus started (Capacity: {Capacity}, MaxConcurrent: {MaxConcurrent})",
            ChannelCapacity, MaxConcurrentHandlers);
    }

    /// <summary>
    /// Publishes an event to all registered subscribers.
    /// </summary>
    public async Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        if (@event == null) throw new ArgumentNullException(nameof(@event));

        // NOTE: no per-event debug logging here — PublishAsync is the hottest
        // path in the app (every chat message on every platform) and INFO-only
        // logging is the repo rule.
        _metrics?.Increment("EventBus", "published");
        _metrics?.Increment(@event.Source, "events");
        _metrics?.Increment(@event.Source, "events:" + typeof(TEvent).Name);

        // Write to channel (non-blocking)
        await _eventChannel.Writer.WriteAsync((@event, typeof(TEvent)), cancellationToken);
    }

    /// <summary>
    /// Subscribes to events of a specific type.
    /// </summary>
    public Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        // Behaviour unchanged for existing async callers (including the
        // cancellation token being ignored, as before): registration itself
        // is synchronous, so this completes synchronously via the shared core.
        return Task.FromResult(SubscribeCore(handler));
    }

    /// <summary>
    /// Synchronously subscribes to events of a specific type. Shares the one
    /// registration core (<see cref="SubscribeCore{TEvent}"/>) with
    /// <see cref="SubscribeAsync{TEvent}"/> — no duplicated dictionary logic.
    /// </summary>
    public Guid Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : IEvent
        => SubscribeCore(handler);

    /// <summary>
    /// The single registration core behind Subscribe and SubscribeAsync:
    /// generates a subscription ID and stores the handler in the
    /// per-event-type dictionary.
    /// </summary>
    private Guid SubscribeCore<TEvent>(Func<TEvent, Task> handler) where TEvent : IEvent
    {
        if (handler == null) throw new ArgumentNullException(nameof(handler));

        var subscriptionId = Guid.NewGuid();
        var eventType = typeof(TEvent);

        var typeSubscriptions = _subscriptions.GetOrAdd(eventType, _ => new ConcurrentDictionary<Guid, Delegate>());
        typeSubscriptions.TryAdd(subscriptionId, handler);

        _logger.LogDebug("Subscribed to {EventType} (Subscription: {SubscriptionId})", eventType.Name, subscriptionId);

        return subscriptionId;
    }

    /// <summary>
    /// Unsubscribes from events.
    /// </summary>
    public void Unsubscribe(Guid subscriptionId)
    {
        foreach (var typeSubscriptions in _subscriptions.Values)
        {
            if (typeSubscriptions.TryRemove(subscriptionId, out _))
            {
                _logger.LogDebug("Unsubscribed (Subscription: {SubscriptionId})", subscriptionId);
                return;
            }
        }

        _logger.LogWarning("Subscription {SubscriptionId} not found", subscriptionId);
    }

    /// <summary>
    /// Background task that processes events from the channel.
    /// Dispatches each event without awaiting it, so a slow handler for one
    /// event cannot head-of-line block later events; the handler semaphore
    /// (see RunHandlerAsync) still caps concurrent handler execution at 4.
    /// In-flight dispatches are tracked so shutdown can drain them (bounded
    /// by the existing wait in Dispose) instead of abandoning them.
    /// </summary>
    private async Task ProcessEventsAsync()
    {
        _logger.LogDebug("EventBus processing started");

        try
        {
            await foreach (var (eventInstance, eventType) in _eventChannel.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                await WaitForDispatchSlotAsync().ConfigureAwait(false);
                if (_cts.IsCancellationRequested)
                {
                    break;
                }

                var dispatch = ProcessEventSafelyAsync(eventInstance, eventType);
                _inFlightDispatches.Add(dispatch);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("EventBus processing stopped");
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "EventBus processing failed");
        }
        finally
        {
            // Drain dispatches already launched. ProcessEventSafelyAsync
            // never faults (it logs and swallows), so this await completes
            // when the handlers do — or, if a handler ignores shutdown and
            // hangs, Dispose's bounded Wait(5s) gives up first without
            // disposing the semaphore/CTS underneath it (see Dispose).
            try
            {
                if (_inFlightDispatches.Count > 0)
                {
                    await Task.WhenAll(_inFlightDispatches.ToArray()).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error draining in-flight EventBus dispatches");
            }
            finally
            {
                _inFlightDispatches.Clear();
            }
        }
    }

    /// <summary>
    /// Runs one event's dispatch, converting any failure into the same
    /// error log the serial reader used to emit, so a faulting dispatch
    /// can never fault the tracked task or escape as unobserved.
    /// </summary>
    private async Task ProcessEventSafelyAsync(IEvent eventInstance, Type eventType)
    {
        try
        {
            await ProcessEventAsync(eventInstance, eventType).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing event {EventType} ({EventId})",
                eventType.Name, eventInstance.EventId);
        }
    }

    /// <summary>
    /// Waits until fewer than MaxInFlightEvents dispatches are in flight
    /// (or shutdown begins). At the bound the reader stops draining the
    /// channel, so surplus events stay in the bounded DropOldest channel
    /// instead of accumulating as waiting tasks.
    /// </summary>
    private async Task WaitForDispatchSlotAsync()
    {
        while (true)
        {
            _inFlightDispatches.RemoveWhere(t => t.IsCompleted);
            if (_inFlightDispatches.Count < MaxInFlightEvents)
            {
                return;
            }

            var snapshot = _inFlightDispatches.ToArray();
            if (snapshot.Length == 0)
            {
                return;
            }

            try
            {
                await Task.WhenAny(snapshot).WaitAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Shutdown: caller re-checks the token and stops reading.
                return;
            }
        }
    }

    /// <summary>
    /// Processes a single event by invoking all registered handlers with concurrency limiting.
    /// Maximum 4 handlers execute concurrently as per CONTEXT_MASTER.md requirements.
    /// </summary>
    private async Task ProcessEventAsync(IEvent eventInstance, Type eventType)
    {
        if (!_subscriptions.TryGetValue(eventType, out var typeSubscriptions) || typeSubscriptions.IsEmpty)
        {
            _logger.LogTrace("No subscribers for {EventType}", eventType.Name);
            return;
        }

        // Snapshot subscriptions to avoid long lock
        var handlers = typeSubscriptions.ToArray();
        if (handlers.Length == 0)
        {
            return;
        }

        _metrics?.Increment("EventBus", "processed");

        // Launch every handler now; each one acquires the shared semaphore
        // itself (RunHandlerAsync), so this loop never blocks waiting for a
        // handler slot and semaphore acquire/release stay paired inside one
        // method. CancellationToken.None on Task.Run: a queued handler task
        // must still run so it can observe shutdown at its semaphore wait
        // and exit cleanly, instead of being cancelled before it starts
        // (which, in the old acquire-then-Task.Run shape, leaked the slot).
        var tasks = new Task[handlers.Length];
        for (var i = 0; i < handlers.Length; i++)
        {
            var (subscriptionId, handler) = handlers[i];
            tasks[i] = Task.Run(
                () => RunHandlerAsync(handler, eventInstance, eventType, subscriptionId),
                CancellationToken.None);
        }

        // Wait for all handlers of this one event to complete. RunHandlerAsync
        // never throws, so WhenAll cannot fault this dispatch.
        await Task.WhenAll(tasks).ConfigureAwait(false);
        _logger.LogTrace("Processed {EventType} with {HandlerCount} handlers", eventType.Name, tasks.Length);
    }

    /// <summary>
    /// Executes a single handler under the global 4-handler cap and
    /// contains every failure: a throwing (or synchronously throwing)
    /// handler is logged and counted exactly as before and never faults
    /// the returned task, so neither sibling handlers nor the reader loop
    /// are affected. The semaphore slot is released in the same method
    /// that acquired it, even when the handler faults.
    /// </summary>
    private async Task RunHandlerAsync(Delegate handler, IEvent eventInstance, Type eventType, Guid subscriptionId)
    {
        var acquired = false;
        try
        {
            await _handlerSemaphore.WaitAsync(_cts.Token).ConfigureAwait(false);
            acquired = true;

            var handlerTask = (Task)handler.DynamicInvoke(eventInstance)!;
            await handlerTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // Shutdown cancelled the semaphore wait. Handlers already
            // executing are not force-cancelled (they receive no token);
            // their own completion takes the normal path below.
        }
        catch (Exception ex)
        {
            _metrics?.Increment("EventBus", "handler_errors");
            _logger.LogError(ex, "Error invoking handler for {EventType} (Subscription: {SubscriptionId})",
                eventType.Name, subscriptionId);
        }
        finally
        {
            if (acquired)
            {
                try
                {
                    _handlerSemaphore.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Defensive: Dispose only disposes the semaphore after
                    // the processing loop (and therefore this handler) has
                    // completed, so this should be unreachable.
                }
                catch (SemaphoreFullException)
                {
                    // Defensive: Release is only called when acquired above.
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _logger.LogInformation("EventBus stopping...");

        _cts.Cancel();
        _eventChannel.Writer.Complete();

        var completed = false;
        try
        {
            // Existing bounded wait (preserved): gives in-flight handlers
            // up to 5s to drain on shutdown, then returns either way.
            completed = _processingTask.Wait(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error waiting for EventBus processing to complete");
            completed = _processingTask.IsCompleted;
        }

        if (completed)
        {
            // Processing loop finished, which (via its finally drain) means
            // every dispatch and handler task has finished: nothing can
            // still touch the semaphore or the token source.
            _handlerSemaphore?.Dispose();
            _cts.Dispose();
        }
        else
        {
            // A handler ignored shutdown and is still running. Do not
            // dispose the semaphore/CTS underneath it (its Release would
            // throw and its token access would fault); the pair is left
            // for the GC at process exit instead. Dispose itself still
            // returns within the bounded wait above, without throwing.
            _logger.LogWarning(
                "EventBus processing did not stop within 5s; in-flight handlers may still finish");
        }

        _logger.LogInformation("EventBus stopped");
    }
}
