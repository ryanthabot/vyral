using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace VyralBot.Core.Services.Profiles;

/// <summary>
/// Synchronous profile-switch cache-invalidation seam (issue #389).
/// </summary>
/// <remarks>
/// Profile-scoped TTL caches (StreamEffectsConfigService's 250ms provider
/// probe, CurrencyService's settings/unified caches, WatchtimeService's
/// activity stamps, ChatEventSettingsService's settings dictionary) and
/// per-profile pointers (SoundService's sounds directory, issue #395) are
/// keyed to the active profile, so they must drop the moment
/// the profile switches — <c>ProfileAwareDataService</c> re-points every
/// data read at the new profile as soon as <c>current_profile.txt</c> is
/// rewritten, long before a queued bus handler could run. The previous
/// invalidation path (a <see cref="VyralBot.Core.Services.EventBus.ProfileSwitchedEvent"/>
/// subscription on the shared bus) is only enqueue-then-dispatch: under
/// bus saturation the handler can lag arbitrarily, and a DropOldest
/// eviction can drop the event entirely.
///
/// <see cref="ProfileService.SwitchProfileAsync"/> therefore calls
/// <see cref="InvalidateAll"/> synchronously — after the
/// <c>current_profile.txt</c> rewrite, before publishing the event. The
/// EventBus subscription is retained on each consumer as belt-and-braces
/// (a second drop is harmless: every registered callback is a pure
/// clear).
///
/// Callback contract: cheap, synchronous, non-blocking clears only (the
/// switch thread must never wait on a handler queue or a lock held across
/// I/O for long — a clear that cannot take its lock immediately defers
/// it and bumps a generation instead, issue #395). <see cref="InvalidateAll"/> isolates failures — a
/// throwing callback is logged and skipped, never propagated, and never
/// prevents the remaining callbacks or the switch itself; the failure log
/// itself is guarded too (issue #435), so even a throwing logger cannot
/// break that contract. Registration
/// is process-lifetime (there is no unregister): every registrant in
/// production is a DI singleton, and tests construct a fresh registry
/// per test.
/// </remarks>
public interface IProfileSwitchCacheRegistry
{
    /// <summary>
    /// Registers a synchronous cache-clear invoked on every profile
    /// switch. Registering the same delegate twice is a no-op.
    /// </summary>
    void Register(Action onProfileSwitched);

    /// <summary>
    /// Runs every registered callback now, on the caller's thread.
    /// Never throws.
    /// </summary>
    void InvalidateAll();
}

/// <inheritdoc />
public sealed class ProfileSwitchCacheRegistry : IProfileSwitchCacheRegistry
{
    private readonly ILogger<ProfileSwitchCacheRegistry> _logger;
    private readonly object _lock = new();
    private readonly List<Action> _callbacks = new();

    public ProfileSwitchCacheRegistry(ILogger<ProfileSwitchCacheRegistry>? logger = null)
    {
        _logger = logger ?? NullLogger<ProfileSwitchCacheRegistry>.Instance;
    }

    public void Register(Action onProfileSwitched)
    {
        ArgumentNullException.ThrowIfNull(onProfileSwitched);
        lock (_lock)
        {
            // Delegate equality (same target + method) dedupes a double
            // registration of e.g. a method-group clear, so a service
            // constructed twice against one registry still clears once.
            if (!_callbacks.Contains(onProfileSwitched))
                _callbacks.Add(onProfileSwitched);
        }
    }

    public void InvalidateAll()
    {
        Action[] snapshot;
        lock (_lock)
        {
            snapshot = _callbacks.ToArray();
        }

        foreach (var callback in snapshot)
        {
            try
            {
                callback();
            }
            catch (Exception ex)
            {
                // Guarded (issue #435, same class as WebServer #377 / Deck
                // #414): a throwing logger must never escape this catch —
                // it would abort the loop (remaining callbacks stale under
                // the new profile) and propagate into SwitchProfileAsync,
                // skipping the ProfileSwitchedEvent publish.
                try
                {
                    _logger.LogWarning(ex,
                        "Profile-switch cache callback failed; continuing with the remaining callbacks");
                }
                catch
                {
                    // A logging fault must not break the "Never throws" contract.
                }
            }
        }
    }
}
