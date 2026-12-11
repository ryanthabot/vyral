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
    private bool _disposed;
    private const int MaxConcurrentHandlers = 4;
    private const int ChannelCapacity = 500;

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
    /// </summary>
    private async Task ProcessEventsAsync()
    {
        _logger.LogDebug("EventBus processing started");

        try
        {
            await foreach (var (eventInstance, eventType) in _eventChannel.Reader.ReadAllAsync(_cts.Token))
            {
                try
                {
                    await ProcessEventAsync(eventInstance, eventType);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error processing event {EventType} ({EventId})",
                        eventType.Name, eventInstance.EventId);
                }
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

        _metrics?.Increment("EventBus", "processed");

        // Snapshot subscriptions to avoid long lock
        var handlers = typeSubscriptions.ToArray();
        var tasks = new List<Task>(handlers.Length);

        foreach (var (subscriptionId, handler) in handlers)
        {
            // Throttle handler execution to max 4 concurrent
            await _handlerSemaphore.WaitAsync(_cts.Token);
            
            var task = Task.Run(async () =>
            {
                try
                {
                    // Invoke handler asynchronously
                    var handlerTask = (Task)handler.DynamicInvoke(eventInstance)!;
                    await handlerTask;
                }
                catch (Exception ex)
                {
                    _metrics?.Increment("EventBus", "handler_errors");
                    _logger.LogError(ex, "Error invoking handler for {EventType} (Subscription: {SubscriptionId})",
                        eventType.Name, subscriptionId);
                }
                finally
                {
                    _handlerSemaphore.Release();
                }
            }, _cts.Token);
            
            tasks.Add(task);
        }

        // Wait for all handlers to complete
        if (tasks.Count > 0)
        {
            await Task.WhenAll(tasks);
            _logger.LogTrace("Processed {EventType} with {HandlerCount} handlers", eventType.Name, tasks.Count);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;

        _logger.LogInformation("EventBus stopping...");

        _cts.Cancel();
        _eventChannel.Writer.Complete();
        
        try
        {
            _processingTask.Wait(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error waiting for EventBus processing to complete");
        }

        _handlerSemaphore?.Dispose();
        _cts.Dispose();
        _disposed = true;

        _logger.LogInformation("EventBus stopped");
    }
}
