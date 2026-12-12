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
    /// caller holds no ID for (issue #113). The handler is also gated
    /// (issue #147): <see cref="SubscribeAsync{TEvent}"/> receives a wrapper
    /// that forwards to <paramref name="handler"/> only once the call has
    /// completed synchronously and successfully, just before this method
    /// returns its ID — so a speculative registration cannot fire between
    /// the fake registering and the roll-back running, nor ever on the
    /// faulted/cancelled/null-task paths where no ID exists to roll back
    /// with. Implementors that must never register speculatively should
    /// still override <c>Subscribe</c> with a synchronous core instead of
    /// relying on this.
    /// </remarks>
    /// <typeparam name="TEvent">The event type to subscribe to.</typeparam>
    /// <param name="handler">Handler function to process events.</param>
    /// <returns>Subscription ID that can be used to unsubscribe.</returns>
    Guid Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : IEvent
    {
        ArgumentNullException.ThrowIfNull(handler);

        // Gate the speculative registration (issue #147): SubscribeAsync is
        // handed a wrapper that stays muted until the flag below is set,
        // which happens only after a synchronously-completed success, just
        // before the ID is returned. Every other path — still in flight
        // (rolled back below), faulted/cancelled (synchronously or after an
        // await), a null task, or a synchronous throw out of SubscribeAsync
        // itself — leaves the flag clear, so a handler the implementor
        // registered speculatively can never fire for a subscription the
        // caller was never given. A one-element array boxes the flag so the
        // wrapper lambda can take its address for Volatile.Read.
        var handlerEnabled = new int[1];
        Func<TEvent, Task> gatedHandler = e =>
            Volatile.Read(ref handlerEnabled[0]) != 0
                ? handler(e)
                : Task.CompletedTask;

        var task = SubscribeAsync(gatedHandler);
        if (task?.IsCompleted == true)
        {
            // Already completed (successfully, faulted, or cancelled):
            // GetResult cannot block here, and it rethrows the original
            // exception rather than wrapping it. Only success reaches the
            // enable below; a fault/cancel rethrow leaves the gate muted,
            // so a handler registered before the fault never fires.
            var subscriptionId = task.GetAwaiter().GetResult();
            Volatile.Write(ref handlerEnabled[0], 1);
            return subscriptionId;
        }

        // Fail fast — but do not orphan. The SubscribeAsync call above is
        // already running, so if it registers after an await (or already
        // registered before awaiting) its handler would outlive this throw
        // with an ID the caller never received: an un-unsubscribable,
        // silently-firing subscription (issue #113). Attach the roll-back
        // BEFORE throwing: when the in-flight task completes successfully,
        // unsubscribe its ID. ExecuteSynchronously runs the roll-back inline
        // on the completing thread, minimising the window in which the
        // speculative registration is present in the implementor's registry
        // (the gate above already keeps it from firing during that window).
        // A faulted/cancelled task owns no ID to roll back with; observe its
        // exception so it cannot surface as unobserved — the gate keeps any
        // handler it registered muted forever. The caller has already been told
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
                else if (completed.IsFaulted || completed.IsCanceled)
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
