namespace VyralBot.Core.Services.EventBus;

/// <summary>
/// Event bus for publishing and subscribing to events.
/// Provides type-safe, async pub/sub messaging.
/// </summary>
public interface IEventBus
{
    /// <summary>
    /// Publishes an event to all registered subscribers.
    /// </summary>
    /// <typeparam name="TEvent">The event type.</typeparam>
    /// <param name="event">The event to publish.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Task representing the async operation.</returns>
    Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default) where TEvent : IEvent;

    /// <summary>
    /// Subscribes to events of a specific type.
    /// </summary>
    /// <typeparam name="TEvent">The event type to subscribe to.</typeparam>
    /// <param name="handler">Handler function to process events.</param>
    /// <param name="cancellationToken">Cancellation token for the subscription.</param>
    /// <returns>Subscription ID that can be used to unsubscribe.</returns>
    Task<Guid> SubscribeAsync<TEvent>(Func<TEvent, Task> handler, CancellationToken cancellationToken = default) where TEvent : IEvent;

    /// <summary>
    /// Synchronously subscribes to events of a specific type and returns the
    /// subscription ID immediately. Use this from synchronous contexts (e.g.
    /// constructors) instead of blocking on <see cref="SubscribeAsync{TEvent}"/>
    /// with <c>.GetAwaiter().GetResult()</c> — sync-over-async is banned by
    /// repo rules and can deadlock/stall the UI thread if the async
    /// registration ever stops completing synchronously. Registration shares
    /// the same core as <see cref="SubscribeAsync{TEvent}"/>; the returned ID
    /// is removed with <see cref="Unsubscribe(Guid)"/> either way.
    /// </summary>
    /// <remarks>
    /// Default implementation for hand-written implementors/fakes that predate
    /// this member: it delegates to <see cref="SubscribeAsync{TEvent}"/> only
    /// when that call has <i>already</i> completed (the shape of every legacy
    /// fake, which returns <c>Task.FromResult</c>), so it never blocks. If the
    /// task is still in flight it fails fast with
    /// <see cref="NotSupportedException"/> instead of blocking — implement
    /// <c>Subscribe</c> directly (synchronous registration) to support it.
    /// The production <c>EventBus</c> overrides this with its synchronous core.
    /// </remarks>
    /// <typeparam name="TEvent">The event type to subscribe to.</typeparam>
    /// <param name="handler">Handler function to process events.</param>
    /// <returns>Subscription ID that can be used to unsubscribe.</returns>
    Guid Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : IEvent
    {
        ArgumentNullException.ThrowIfNull(handler);

        var task = SubscribeAsync(handler);
        if (task?.IsCompleted == true)
        {
            // Already completed (successfully, faulted, or cancelled):
            // GetResult cannot block here, and it rethrows the original
            // exception rather than wrapping it.
            return task.GetAwaiter().GetResult();
        }

        throw new NotSupportedException(
            $"{GetType().Name} does not implement synchronous Subscribe and its SubscribeAsync did not complete synchronously. Override Subscribe to register synchronously instead of blocking on SubscribeAsync.");
    }

    /// <summary>
    /// Unsubscribes from events.
    /// </summary>
    /// <param name="subscriptionId">The subscription ID returned from Subscribe or SubscribeAsync.</param>
    void Unsubscribe(Guid subscriptionId);

    /// <summary>
    /// Gets the count of active subscriptions.
    /// </summary>
    int SubscriptionCount { get; }
}
