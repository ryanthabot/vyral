# Profile-Switch Cache Registry

## Overview
Synchronous profile-switch cache invalidation seam (issue #389). Several
services cache values keyed to the active profile's database (provider
probe, currency settings, watchtime stamps, chat-event settings).
`ProfileAwareDataService` re-points every data read at the new profile
the instant `current_profile.txt` is rewritten, so any such cache still
holding the previous profile's values is stale on its face. Dropping
them from a `ProfileSwitchedEvent` bus handler is not prompt enough:
`EventBus.PublishAsync` only enqueues onto the bounded channel (500 cap,
DropOldest, single reader capped at 16 in-flight dispatches behind a
global 4-handler semaphore), so under saturation the handler can lag
arbitrarily past the switch — and a DropOldest eviction can drop the
switch event entirely. The registry lets `ProfileService` drop every
registered cache on the switch thread itself; the bus subscriptions
remain as belt-and-braces (a second clear is harmless).

## Source Files
- `src/VyralBot.Core/Services/Profiles/IProfileSwitchCacheRegistry.cs` — the seam and its implementation: `Register(Action)` (duplicate registrations of the same delegate are a no-op) and `InvalidateAll()` (snapshots the callback list under a lock, then invokes each callback on the caller's thread; a throwing callback is logged at Warning and skipped — `InvalidateAll` never throws and never blocks remaining callbacks; the failure warning itself is try/catch-guarded since issue #435, so a throwing logger can neither abort the loop nor propagate into `SwitchProfileAsync` ahead of the `ProfileSwitchedEvent` publish). No unregister: registration is process-lifetime and every production registrant is a DI singleton (tests construct a fresh registry per test).
- `src/VyralBot.Core/Services/Profiles/ProfileService.cs` — `SwitchProfileAsync` invokes `InvalidateAll()` after rewriting `current_profile.txt` (and clearing its cached current profile), before publishing `ProfileSwitchedEvent`. `DeleteProfileAsync` does the same when the deleted profile is the current one (issue #457: clear `current_profile.txt` + cached current, `InvalidateAll()`, then publish `ProfileSwitchedEvent` with `NewProfileName = string.Empty`); deleting a non-current profile invokes neither.
- `src/VyralBot.UI/App.xaml.cs` — registers the `IProfileSwitchCacheRegistry` singleton next to `IProfileService`; consumers receive it as an optional constructor parameter, so construction without it (tests, tools) keeps the bus-only path.

## Registrants (primary seam + belt-and-braces bus subscription)
- `StreamEffectsConfigService` (`VyralBot.UI`) — drops the 250ms provider TTL cache via `InvalidateCaches()` (issue #382/#389; pre-fix stale window bounded only by the TTL).
- `CurrencyService` — settings cache, unified-target/config caches, chat-activity stamps, first-chat-bonus set (pre-fix backstops: 5min / 60s / 30s TTLs). Issue #395: invalidation bumps a generation stamp first; fills started pre-switch (settings load, unified-config read, unified-target resolution, stamp writes) check the stamp at write time and discard instead of recaching the old profile's values. Issue #413: the check and the write are atomic — every guarded write re-checks the generation inside `_profileCacheLock`, and the bump+clear runs under the same lock, so a fill can no longer slip a stale-generation value in between a concurrent switch's check and assignment. Issue #424: the settings load and the unified-config read are additionally single-flight — on a cold/TTL/post-switch miss exactly one caller performs the SQLite read (and the one default-create save) behind a load gate while concurrent callers wait, then double-check the cache inside the gate with a freshly captured generation; the #395/#413 generation discard and atomic-write semantics above are unchanged.
- `WatchtimeService` — per-viewer activity stamps (pre-fix: a lagged switch could suppress the new profile's first persist for up to the 1-minute persist interval).
- `ChatEventSettingsService` — settings dictionary (pre-fix: **no TTL backstop** — a lagged/dropped switch event served previous-profile settings indefinitely; worst case of the pattern). Issue #395: the clear is non-blocking on the switch thread — it bumps a generation, tries the cache lock without waiting, and defers the dictionary clear to a background task when a load holds the lock; in-flight fills stamped with the old generation discard and retry against the new profile. Issue #413: the deferral is queued only when a cache load actually held the lock at switch time (tracked load-hold state), and the deferred task clears only a still-generation-stale dictionary — a switch raced by a brief non-load holder (or a clear landing after the post-switch reload) no longer wipes the new profile's cache and forces a spurious reload. Issue #421: the immediate (try-lock-succeeded) clear is bounded — it swaps in a fresh dictionary (O(1) reference assignment, old dictionary abandoned to the GC) and logs only after releasing the lock, instead of paying `Dictionary.Clear()` O(cache capacity) plus a log call on the switch thread; and loads are counted before they wait on the cache lock, so a merely starting/queued load also queues the deferred clear and no pre-switch fill survives at quiesce.
- `SoundService` — re-points its per-profile sounds-directory pointer (`_soundsDirectory`, volatile) via `RefreshSoundsDirectory()` (issue #395; previously bus-only, so a lagged/dropped switch event kept serving the previous profile's sound library).

Deliberately NOT registered: `MainViewModel` (its switch handler is the
full disconnect/dispose/reload teardown — it must stay on the bus, never
block the switch thread).

## Callback contract
Cheap, synchronous, non-blocking clears only — the switch thread must
never wait on a handler queue or on a lock held across I/O. A callback
whose clear needs a contended lock defers the clear (background task)
and relies on a generation bump to keep stale fills from repopulating
in the meantime (ChatEventSettingsService, issue #395).

## Tests
`tests/VyralBot.UI.Tests/StreamEffectsProfileSwitchSaturation389Tests.cs` —
the saturation reproducer against the production EventBus (deterministic
semaphore exhaustion, frozen clock, real `ProfileService.SwitchProfileAsync`:
first post-switch probe already re-reads profile B) plus registry pins
(throwing-callback isolation, duplicate registration invoked once, null
guard) and CurrencyService/WatchtimeService synchronous-clear pins. The
bus-only #382 pins remain in `StreamEffectsProfileSwitch382Tests.cs`.

`tests/VyralBot.UI.Tests/ProfileSwitchFollowUps395Tests.cs` (issue #395) —
ChatEventSettingsService: registry invalidation returns promptly while a
gated cache load is in flight, and the in-flight fill discards/reloads
profile B; SoundService: registry invalidation (no bus delivery)
re-points the sounds directory; CurrencyService: pre-switch settings and
unified-config/resolution fills completing post-switch do not recache
profile A.

`tests/VyralBot.UI.Tests/Issue413ProfileSwitchAtomicityTests.cs` (issue
#413) — CurrencyService: generation-bump and every guarded cache write
sit inside `_profileCacheLock` (source pin), and concurrent fills racing
repeated switches never leave previous-profile settings cached after
quiesce (stress invariant); ChatEventSettingsService: a switch with no
load in flight (non-load holder) and a switch with a held load both serve
the new profile with exactly one post-switch reload — no spurious reload
from an unconditional deferred clear (behavioural pins + source pin).

`tests/VyralBot.UI.Tests/Issue421ChatEventImmediateClearTests.cs` (issue
#421) — ChatEventSettingsService: a switch racing a starting load
completes promptly and leaves no stale pre-switch fill in the dictionary
even when the starting load then fails before refilling (behavioural
pin), and the immediate clear is an O(1) swap-reference clear with the log
outside the lock while loads are counted before waiting on the lock
(source pin).

`tests/VyralBot.UI.Tests/Issue435ProfileSwitchThrowingLoggerTests.cs` (issue
#435) — a logger throwing on Warning cannot make `InvalidateAll` throw or
skip the callbacks after a throwing one, and a real `SwitchProfileAsync`
still completes and publishes `ProfileSwitchedEvent` under the same staged
faults.
