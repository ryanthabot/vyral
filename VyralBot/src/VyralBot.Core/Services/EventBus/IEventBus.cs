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
    /// <c>Subscribe</c> directly (synchronous registration, e.g. via a shared
    /// synchronous registration core like production <c>EventBus</c>) to
    /// support it, or await <see cref="SubscribeAsync{TEvent}"/> instead.
    /// The fail-fast path also rolls back: when the in-flight
    /// <see cref="SubscribeAsync{TEvent}"/> eventually completes successfully,
    /// its subscription is unsubscribed automatically, so a fake that
    /// registers after an await cannot leave an orphaned subscription the
    /// caller holds no ID for (issue #113). The registration can still be
    /// live briefly between the fake registering and that roll-back running;
    /// implementors that must never register speculatively should override
    /// <c>Subscribe</c> with a synchronous core instead of relying on this.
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

        // Fail fast — but do not orphan. The SubscribeAsync call above is
        // already running, so if it registers after an await (or already
        // registered before awaiting) its handler would outlive this throw
        // with an ID the caller never received: an un-unsubscribable,
        // silently-firing subscription (issue #113). Attach the roll-back
        // BEFORE throwing: when the in-flight task completes successfully,
        // unsubscribe its ID. ExecuteSynchronously runs the roll-back inline
        // on the completing thread, minimising the window in which the
        // speculative registration is live. A faulted/cancelled task
        // registered nothing we own an ID for; observe its exception so it
        // cannot surface as unobserved. The caller has already been told
        // (by the throw below) that this subscription does not exist, so a
        // failing roll-back Unsubscribe is swallowed here rather than
        // escaping on some unrelated thread.
        if (task is not null)
        {
            _ = task.ContinueWith(completed =>
            {
                if (completed.IsCompletedSuccessfully)
                {
                    try
                    {
                        Unsubscribe(completed.Result);
                    }
                    catch (Exception)
                    {
                        // Best-effort roll-back; see above.
                    }
                }
                else if (completed.IsFaulted)
                {
                    _ = completed.Exception;
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        throw new NotSupportedException(
            $"{GetType().Name} does not implement synchronous Subscribe and its SubscribeAsync did not complete synchronously, so Subscribe cannot return a subscription ID without blocking. Any registration from the in-flight SubscribeAsync call will be rolled back (unsubscribed) automatically when it completes and must not be relied on. Implement Subscribe to register synchronously via a shared synchronous registration core (as production EventBus.SubscribeCore does), or await SubscribeAsync instead.");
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
