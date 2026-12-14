using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Integrations.Obs.Engine;

namespace VyralBot.Integrations.Obs.Hosting;

/// <summary>
/// Lifecycle of hosting the real obs64.exe window.
/// </summary>
public enum ObsHostState
{
    /// <summary>No OBS Studio install found — or the host has not probed yet.</summary>
    NotInstalled,

    /// <summary>obs64.exe was started; it is still booting.</summary>
    Launching,

    /// <summary>The process is alive but its main Qt window has not been found (yet).</summary>
    WaitingForWindow,

    /// <summary>The OBS main window was found; it is still an unowned desktop window, ready to embed.</summary>
    ReadyToEmbed,

    /// <summary>The OBS window is an owned top-level window floating exactly over the caller's embed area.</summary>
    Embedded,

    /// <summary>The OBS window sits minimized on the desktop (owner cleared) — still reachable via its taskbar button even if Vyral crashes.</summary>
    Parked,

    /// <summary>obs64 exited — or (Detail "detached — OBS still running") the window was unembedded while OBS keeps running and can be adopted again.</summary>
    ObsExited,

    /// <summary>The launch attempt failed; <see cref="ObsHostStatus.Detail"/> holds the reason.</summary>
    Failed,
}

/// <summary>Immutable snapshot of the host state for UI binding and diagnostics.</summary>
public sealed record ObsHostStatus(ObsHostState State, string? Detail, int ObsProcessId, IntPtr ObsHwnd)
{
    /// <summary>
    /// Monotonic sequence assigned under the state lock when the snapshot is
    /// taken. StatusChanged delivery is serialized in this order, so a
    /// snapshot taken earlier can never be delivered after a newer one.
    /// </summary>
    internal long NotificationSequence { get; init; }
}

/// <summary>
/// Owns the real obs64.exe process and its main window: launches (or adopts)
/// OBS, discovers the Qt top-level window by PID, makes Vyral its OWNER
/// (GWL_HWNDPARENT — never SetParent: cross-process reparenting breaks the
/// foreign window's DWM paint pipeline) and positions it exactly over the
/// caller's embed area, parks/restores it, and restores it to the desktop on
/// exit. OBS is a separate process by design — Dispose never kills it, and a
/// crash there can never take VyralBot down. Park MINIMIZES the window and
/// clears the ownership (a minimized top-level window keeps its taskbar
/// button), so even a Vyral crash leaves a running, recoverable OBS. A named
/// mutex (<c>Local\VyralBot.ObsWindowHost</c>) keeps a second Vyral instance
/// from stealing the hosted window. Polling (window discovery, process exit,
/// embed health) runs on the threadpool; <see cref="StatusChanged"/>
/// subscribers must marshal to their own context.
/// </summary>
public sealed class ObsWindowHostService : IDisposable
{
    private const int WindowPollIntervalMs = 250;
    private const int EmbedRetryDelayMs = 1200; // inter-attempt wait while OBS recreates its Qt window
    private static readonly TimeSpan defaultWindowTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan exitPollInterval = TimeSpan.FromSeconds(1);

    // Plausibility floor for the main window — transient Qt helper windows are
    // tiny; among candidates the largest area wins.
    private const int MinWindowWidth = 400;
    private const int MinWindowHeight = 300;
    private const string QtClassPrefix = "Qt";
    private const string ObsProcessName = "obs64";

    // Containment floor for ClampToOwner: when the owner is too small at the
    // requested offset, OBS is anchored at the owner's top-left at this size.
    private const int MinEmbedWidth = 120;
    private const int MinEmbedHeight = 120;

    // Containment verification tolerance of the 1 Hz health check — a couple
    // of pixels of rounding (DPI, chrome metrics) must not trigger a heal.
    private const int ContainmentTolerancePx = 2;

    // Same session by design (Local\): two Vyral instances in one session
    // adopting/embedding the same obs64 would steal the window from each other.
    private readonly string hostMutexName;
    private static readonly TimeSpan hostMutexTimeout = TimeSpan.FromSeconds(2);

    // UIPI silently no-ops the embed when OBS runs elevated and Vyral does not.
    private const string EmbedUipiFailureDetail =
        "Could not embed the OBS window (UIPI). If OBS is running as administrator, restart Vyral as administrator too.";

    private readonly ObsInstallLocator locator;
    private readonly ObsBundledCollectionService? bundledCollection;
    private readonly ILogger<ObsWindowHostService> logger;
    private readonly object stateLock = new();
    private readonly object hostMutexGate = new();

    // Serializes StatusChanged delivery (never held together with stateLock
    // by the raiser — handlers run under this lock only). Snapshots carry a
    // sequence assigned under stateLock; delivery follows that sequence.
    private readonly object statusChangedLock = new();
    private long statusNotificationSequence; // assigned in SnapshotLocked (stateLock held)
    private long lastDeliveredNotificationSequence; // only touched under statusChangedLock

    // Newest sequence among snapshots taken FOR DELIVERY (GetStatus polls
    // consume sequence numbers too but never update this). Written under
    // stateLock in SnapshotLocked; read via Volatile in RaiseStatusChanged
    // so a newer snapshot taken on another thread — which then blocks on
    // statusChangedLock before it can update lastDelivered... — still
    // suppresses the remainder of an in-flight older delivery (#67).
    private long newestDeliverableNotificationSequence;

    // Serializes whole embeds (attempts included) without holding stateLock
    // across the inter-attempt wait — see EmbedIntoAsync.
    private readonly SemaphoreSlim embedGate = new(1, 1);

    // Bumped (under stateLock) by park/unembed/minimize-detach/dispose: an
    // embed in flight across its retry wait re-checks this per attempt and
    // aborts as superseded instead of resurrecting a parked/detached window.
    private long embedGeneration;

    // Restores in flight (under stateLock). A restore's state stays Parked
    // until its embed commits, so tab-leave callers cannot tell "idle
    // parked" from "restore under way" by state alone — this count is what
    // lets them park/supersede the restore instead of skipping Park.
    private int restoreInFlight;

    private ObsHostState state = ObsHostState.NotInstalled;
    private string? detail;
    private Process? process;
    private int processId;
    private IntPtr obsHwnd;
    private nint? originalStyle;

    // Vyral's TOP-LEVEL window — the OBS window's owner (GWL_HWNDPARENT), not
    // its parent. Owner-cleared (IntPtr.Zero) while parked/unembedded.
    private IntPtr ownerHwnd;

    // Last known embed rect in SCREEN pixels — MoveTo/ResizeTo complete each
    // other's coordinates from it, and the health check restores it verbatim.
    private int lastEmbedX;
    private int lastEmbedY;
    private int lastEmbedWidth;
    private int lastEmbedHeight;

    // Containment clip state: OBS's Qt enforces a minimum window size and can
    // therefore REFUSE to shrink to a contained rect (WM_WINDOWPOSCHANGING
    // clamps the proposed geometry). When that happens the window region is
    // clipped to the owner intersection instead (see EnsureContained) —
    // nothing may render outside the Vyral window while embedded.
    private bool clippedToOwner;
    private int clipLeft = -1;
    private int clipTop = -1;
    private int clipRight = -1;
    private int clipBottom = -1;

    /// <summary>
    /// Set when obs64 was ADOPTED while a bundled Vyral collection import was
    /// pending. Writing scene-collection files under a RUNNING OBS is pointless
    /// (OBS rewrites its collections on exit), so the adopt branch never writes
    /// — the UI surfaces this hint instead (restart OBS, or import deliberately
    /// via Settings → Advanced). Cleared again once an import actually happens.
    /// </summary>
    public BundledImportState? PendingBundledImport { get; private set; }

    /// <summary>
    /// Set when the last embed failed because OBS runs elevated and Vyral does
    /// not — the UI offers a "restart as administrator" action in that case.
    /// Read only after a Failed status.
    /// </summary>
    public bool NeedsAdminRestart { get; private set; }
    private bool needsAdminRestart;
    private Mutex? hostMutex;
    private int hostMutexOwnerThreadId = -1;
    private CancellationTokenSource? exitPollCts;
    private bool disposed;

    // Set by MinimizeDetached (the App.OnExit path): the window is already
    // detached, chrome-restored and minimized, so Dispose must NOT run
    // UnembedToDesktop (it would restore + show the window again after exit).
    private bool exitMinimized;

    // Consecutive 1 Hz poll ticks with obs64 alive but NO discoverable window
    // while Embedded — after ZombieWindowTicks this is a dead Qt UI (zombie),
    // not a legitimate recreation gap (scene-collection switches are short).
    private int windowMissingTicks;
    private const int ZombieWindowTicks = 30;

    public ObsWindowHostService(ObsInstallLocator locator, ILogger<ObsWindowHostService>? logger = null, string? hostMutexName = null, ObsBundledCollectionService? bundledCollection = null)
    {
        this.locator = locator ?? throw new ArgumentNullException(nameof(locator));
        this.bundledCollection = bundledCollection;
        this.logger = logger ?? NullLogger<ObsWindowHostService>.Instance;
        // Injectable so tests can isolate from a live Vyral instance holding
        // the default mutex.
        this.hostMutexName = string.IsNullOrWhiteSpace(hostMutexName)
            ? @"Local\VyralBot.ObsWindowHost"
            : hostMutexName!;
    }

    /// <summary>Raised on a threadpool thread after every state change; subscribers marshal to their own context.</summary>
    public event Action<ObsHostStatus>? StatusChanged;

    /// <summary>Raised once when the obs64 process is observed to have exited (1 s poll).</summary>
    public event Action? ObsProcessExited;

    /// <summary>Lock-protected snapshot of the current state.</summary>
    public ObsHostStatus GetStatus()
    {
        lock (stateLock)
        {
            return SnapshotLocked(forDelivery: false);
        }
    }

    /// <summary>
    /// Delivers a snapshot to <see cref="StatusChanged"/> subscribers under
    /// the dedicated ordering lock (never <c>stateLock</c> — handlers may call
    /// back into the service). Delivery follows the snapshot sequence
    /// assigned under <c>stateLock</c>, so a snapshot can never reach
    /// subscribers after a newer one: the sequence is checked on entry and
    /// re-checked before each handler, so a Park raised re-entrantly from a
    /// handler (or from another thread once this lock is released) suppresses
    /// the remaining deliveries of a now-stale snapshot. The same
    /// suppression applies cross-thread (#67): a Park snapshot taken on
    /// another thread advances newestDeliverableNotificationSequence under
    /// stateLock BEFORE that thread blocks on statusChangedLock, so the
    /// in-flight delivery sees itself superseded even though
    /// lastDeliveredNotificationSequence still holds its own sequence.
    /// Returns false when the snapshot was suppressed wholly or part-way —
    /// embed callers treat that as superseded. Handlers must not
    /// synchronously block on a thread that raises a status (the ordering
    /// lock is held across delivery).
    /// </summary>
    private bool RaiseStatusChanged(ObsHostStatus snapshot)
    {
        lock (statusChangedLock)
        {
            if (snapshot.NotificationSequence <= lastDeliveredNotificationSequence
                || snapshot.NotificationSequence
                    < System.Threading.Volatile.Read(ref newestDeliverableNotificationSequence))
            {
                return false;
            }

            lastDeliveredNotificationSequence = snapshot.NotificationSequence;

            Action<ObsHostStatus>? handlers = StatusChanged;
            if (handlers is null)
            {
                return true;
            }

            foreach (Action<ObsHostStatus> handler in handlers.GetInvocationList())
            {
                if (snapshot.NotificationSequence < lastDeliveredNotificationSequence
                    || snapshot.NotificationSequence
                        < System.Threading.Volatile.Read(ref newestDeliverableNotificationSequence))
                {
                    return false;
                }

                handler(snapshot);
            }

            return true;
        }
    }

    /// <summary>
    /// Adopts an already-running obs64.exe, or launches the installed one with
    /// <c>--disable-updater</c> only (OBS's own single-instance semantics guard
    /// the config; never <c>--multi</c>). Returns false (state NotInstalled)
    /// when no install is present — acquisition is the UI's job then.
    /// </summary>
    public async Task<bool> EnsureRunningAsync()
    {
        ThrowIfDisposed();

        // A fresh hosting session invalidates a previous exit's minimize
        // bookkeeping (Dispose must unembed again for THIS session).
        lock (stateLock)
        {
            exitMinimized = false;
        }

        if (!TryAcquireHostMutex())
        {
            SetState(ObsHostState.Failed, "OBS is already hosted by another Vyral window");
            return false;
        }

        Process? adopted = FindRunningObs();
        if (adopted is not null)
        {
            Adopt(adopted);
            await SurfacePendingBundledImportAsync().ConfigureAwait(true);
            return true;
        }

        ObsInstall? install = locator.Locate();
        if (install is null)
        {
            SetState(ObsHostState.NotInstalled, "no OBS Studio installation found");
            return false;
        }

        string exePath = Path.Combine(install.BinDir, ObsProcessName + ".exe");
        if (!File.Exists(exePath))
        {
            SetState(ObsHostState.NotInstalled, $"obs64.exe not found under {install.BinDir}");
            return false;
        }

        // Seed the bundled Vyral starter collection BEFORE the launch so this
        // boot can start into it. Strictly additive: the service only ever
        // writes Vyral.json into the scenes directory. A launch failure here
        // must not block the launch itself.
        string launchArgs = "--disable-updater";
        if (bundledCollection is not null)
        {
            try
            {
                BundledImportState state = await bundledCollection.DecideAsync(install.SceneCollectionsDir).ConfigureAwait(true);
                if (state.ShouldImport)
                {
                    await bundledCollection.ImportToObsAsync(install.SceneCollectionsDir).ConfigureAwait(true);
                    PendingBundledImport = null;
                    // OBS resolves --collection against its scene collections
                    // directory, so the collection NAME is the argument.
                    launchArgs += $" --collection \"{ObsBundledCollectionService.BundledCollectionName}\"";
                    logger.LogInformation(
                        "OBS host: seeded Vyral starter collection into OBS ({Reason})", state.Reason);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "OBS host: bundled collection import failed — launching without it");
            }
        }

        try
        {
            // obs64 resolves libobs/ plugin DLLs against its working directory —
            // launched from anywhere else it exits within seconds, before any
            // log file is written. UseShellExecute honors WorkingDirectory
            // (ShellExecuteEx lpDirectory).
            var startInfo = new ProcessStartInfo(exePath, launchArgs)
            {
                UseShellExecute = true,
                WorkingDirectory = install.BinDir,
            };
            Process? launched = Process.Start(startInfo);
            if (launched is null)
            {
                SetState(ObsHostState.Failed, $"Process.Start returned null for {exePath}");
                return false;
            }

            ObsHostStatus snapshot;
            lock (stateLock)
            {
                process = launched;
                processId = launched.Id;
                ResetWindowLocked();
                state = ObsHostState.Launching;
                detail = $"launched {exePath}";
                snapshot = SnapshotLocked();
            }

            logger.LogInformation("OBS host: launched obs64 (pid {Pid})", processId);
            RestartExitPoll();
            RaiseStatusChanged(snapshot);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "OBS host: launching obs64 failed");
            SetState(ObsHostState.Failed, $"launching obs64 failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Adopt-branch counterpart of the launch-branch seed: Decide only —
    /// NEVER write scene-collection files under a running OBS (it would
    /// overwrite them with its in-memory state on exit). A pending import is
    /// exposed via <see cref="PendingBundledImport"/> for the UI to surface.
    /// </summary>
    private async Task SurfacePendingBundledImportAsync()
    {
        if (bundledCollection is null)
        {
            return;
        }

        try
        {
            if (locator.Locate() is not { } install)
            {
                return;
            }

            BundledImportState state = await bundledCollection.DecideAsync(install.SceneCollectionsDir).ConfigureAwait(true);
            if (state.ShouldImport)
            {
                PendingBundledImport = state;
                logger.LogInformation(
                    "OBS host: adopted a running OBS with a pending bundled import ({Reason}) — "
                    + "restart OBS or use Settings → Advanced to import",
                    state.Reason);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "OBS host: checking the pending bundled import failed");
        }
    }

    /// <summary>
    /// Polls (250 ms) for the obs64 main window until it appears or the timeout
    /// (default 30 s — OBS cold start is slow with many plugins) elapses. The
    /// found window's ORIGINAL GWL_STYLE is saved here so UnembedToDesktop can
    /// put it back. On success the state is ReadyToEmbed; embedding happens
    /// only in <see cref="EmbedIntoAsync"/>.
    /// </summary>
    public async Task<bool> WaitForWindowAsync(TimeSpan? timeout = null)
    {
        ThrowIfDisposed();

        IntPtr knownHwnd;
        lock (stateLock)
        {
            knownHwnd = obsHwnd;
        }

        if (knownHwnd != IntPtr.Zero)
        {
            return true;
        }

        if (processId == 0)
        {
            return false; // EnsureRunningAsync has not produced a process yet
        }

        SetState(ObsHostState.WaitingForWindow, $"waiting up to {(timeout ?? defaultWindowTimeout).TotalSeconds:0}s for the OBS window");

        using var timeoutCts = new CancellationTokenSource(timeout ?? defaultWindowTimeout);
        try
        {
            while (true)
            {
                IntPtr hwnd = FindObsMainWindow(processId);
                if (hwnd != IntPtr.Zero)
                {
                    OnWindowFound(hwnd);
                    return true;
                }

                await Task.Delay(WindowPollIntervalMs, timeoutCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Timeout — the state stays WaitingForWindow so the UI can offer a retry.
            return false;
        }
    }

    /// <summary>
    /// Makes the OBS window OWNED by <paramref name="ownerHwnd"/> (Vyral's
    /// TOP-LEVEL window — an owned window keeps its normal top-level paint and
    /// DWM behavior but floats above its owner and minimizes with it), strips
    /// its top-level chrome (keeping WS_POPUP|WS_VISIBLE) and MoveWindows it
    /// exactly over the given screen-pixel rect. Throws when no window was
    /// found yet. The control re-syncs position/size on every layout pass via
    /// <see cref="MoveTo"/>/<see cref="ResizeTo"/>.
    /// </summary>
    /// <remarks>
    /// Async because the retry loop waits between attempts for OBS to finish
    /// recreating its Qt window: the inter-attempt delay is awaited WITHOUT
    /// holding <c>stateLock</c> (and off the caller's thread), so status reads,
    /// move/resize and detach never stall behind a retry — previously a
    /// Thread.Sleep(1200) inside the lock froze the WPF dispatcher for up to
    /// ~2.4s. Each attempt re-reads and revalidates the window handle under
    /// the lock; a park/unembed/dispose during the wait supersedes the
    /// in-flight embed (<see cref="OperationCanceledException"/>). A Parked
    /// host is refused (<see cref="InvalidOperationException"/>): bringing a
    /// parked window back is <see cref="RestoreIntoAsync"/>'s job, and its
    /// pre-show generation capture is what keeps a racing Park sticky.
    /// </remarks>
    public async Task EmbedIntoAsync(
        IntPtr ownerHwnd, int x, int y, int width, int height,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (ownerHwnd == IntPtr.Zero)
        {
            throw new ArgumentException("The owner HWND must be non-zero.", nameof(ownerHwnd));
        }

        if (width <= 0 || height <= 0)
        {
            throw new ArgumentException("The embed rect must be non-empty.", nameof(width));
        }

        // Capture the generation BEFORE waiting on the embed gate: an embed
        // queued behind another embed and superseded by Park/Dispose while
        // waiting must abort when the gate frees up, not proceed with the
        // post-supersede generation as if nothing happened. The revalidation
        // happens right after the gate is acquired (below).
        long generation;
        lock (stateLock)
        {
            generation = embedGeneration;

            // State precondition (#93): a Parked host must come back through
            // RestoreIntoAsync, never through this plain embed. Capturing the
            // generation fresh AFTER Park()'s bump and embedding anyway is
            // exactly how the 1 Hz health tick laundered a mid-tick Park into
            // a resurrection over the hidden tab. Atomic with the capture: a
            // Park landing afterwards bumps the generation and the core's
            // superseded check aborts the embed.
            if (state == ObsHostState.Parked)
            {
                throw new InvalidOperationException(
                    "OBS is parked — call RestoreIntoAsync to bring it back into Vyral.");
            }
        }

        await EmbedIntoAsyncCore(ownerHwnd, x, y, width, height, generation, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Embed body shared by <see cref="EmbedIntoAsync"/> and
    /// <see cref="RestoreIntoAsync"/>. The generation is supplied by the
    /// caller: a restore captures it BEFORE undoing Park's minimize, so a
    /// Park landing between the restore-show and the embed cannot be
    /// laundered into a fresh generation by the capture in EmbedIntoAsync.
    /// </summary>
    private async Task EmbedIntoAsyncCore(
        IntPtr ownerHwnd, int x, int y, int width, int height,
        long generation, CancellationToken cancellationToken)
    {
        if (ownerHwnd == IntPtr.Zero)
        {
            throw new ArgumentException("The owner HWND must be non-zero.", nameof(ownerHwnd));
        }

        if (width <= 0 || height <= 0)
        {
            throw new ArgumentException("The embed rect must be non-empty.", nameof(width));
        }

        // Embeds are serialized (the Win32 surgery must not interleave with a
        // second embed), but the gate is NOT stateLock: waiting between
        // attempts holds only this gate, never the state lock.
        await embedGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (stateLock)
            {
                ThrowIfEmbedSupersededLocked(generation, cancellationToken);

                if (IsDetachedByUser)
                {
                    throw new InvalidOperationException(
                        "OBS is detached — press \"Put back into Vyral\" to embed it again.");
                }

                if (obsHwnd == IntPtr.Zero)
                {
                    throw new InvalidOperationException(
                        "No OBS window to embed — call EnsureRunningAsync and WaitForWindowAsync first.");
                }

                // Stored BEFORE the clamp so ClampToOwner sees this owner (the
                // failure path below clears it again, as before).
                this.ownerHwnd = ownerHwnd;
            }

            // Containment is enforced here — the authoritative clamp. The
            // control's measurement can be stale/oversized (WPF does not clip
            // children), so the OBS window is intersected with the owner's
            // window rect before anything is moved or stored: OBS can never
            // extend past the Vyral window. (ClampToOwner takes stateLock
            // internally, in short sections.)
            (x, y, width, height) = ClampToOwner(x, y, width, height);

            // OBS can destroy and recreate its Qt main window shortly after
            // startup, which invalidates the handle we captured — and UIPI
            // (elevated OBS vs non-elevated Vyral) makes the ownership/style
            // changes silent no-ops. Both look identical from the raw return
            // values, so each attempt validates the handle, captures the Win32
            // error, and on failure re-discovers the current window before
            // retrying. The wait between attempts is awaited with no lock
            // held; per-attempt state is re-read under stateLock below.
            const int maxAttempts = 3;
            int lastError = 0;
            bool failed = true;
            string failDetail = EmbedUipiFailureDetail;

            for (int attempt = 1; attempt <= maxAttempts && failed; attempt++)
            {
                if (attempt > 1)
                {
                    logger.LogInformation(
                        "OBS host: embed attempt {Attempt}/{Max} — re-discovering the OBS window", attempt, maxAttempts);
                    await Task.Delay(EmbedRetryDelayMs, cancellationToken).ConfigureAwait(false);

                    int pid;
                    lock (stateLock)
                    {
                        pid = processId;
                    }

                    IntPtr fresh = pid != 0 ? FindObsMainWindow(pid) : IntPtr.Zero;
                    if (fresh == IntPtr.Zero)
                    {
                        lock (stateLock)
                        {
                            fresh = obsHwnd;
                        }
                    }

                    if (fresh == IntPtr.Zero || !Win32WindowHost.IsWindow(fresh))
                    {
                        failDetail = "The OBS window disappeared before it could be embedded — press Relaunch.";
                        break;
                    }

                    lock (stateLock)
                    {
                        ThrowIfEmbedSupersededLocked(generation, cancellationToken);
                        if (obsHwnd != fresh)
                        {
                            logger.LogInformation(
                                "OBS host: window handle changed 0x{Old:X} → 0x{New:X} (OBS recreated its window)",
                                obsHwnd.ToInt64(), fresh.ToInt64());
                            obsHwnd = fresh;
                            originalStyle = null; // the recreated window has its own original style
                        }
                    }
                }

                // One attempt: the Win32 surgery stays under stateLock exactly
                // as before (fast syscalls only — the only long wait, between
                // attempts, happens above with no lock held).
                lock (stateLock)
                {
                    ThrowIfEmbedSupersededLocked(generation, cancellationToken);

                    if (!Win32WindowHost.IsWindow(obsHwnd))
                    {
                        // Handled by the rediscovery pass on the next attempt.
                        failed = true;
                    }
                    else
                    {
                        if (originalStyle is null)
                        {
                            // First embed: remember the real top-level style for UnembedToDesktop.
                            originalStyle = Win32WindowHost.GetWindowLongPtrW(obsHwnd, Win32WindowHost.GwlStyle);
                        }

                        // Ownership, not parenting: GWL_HWNDPARENT leaves the window a
                        // top-level window (its surface, DWM redirection and message
                        // flow are untouched) — only the owner link and Z-order above
                        // the owner change.
                        _ = Win32WindowHost.SetWindowLongPtrW(obsHwnd, Win32WindowHost.GwlHwndParent, ownerHwnd);
                        lastError = System.Runtime.InteropServices.Marshal.GetLastWin32Error();

                        // Strip chrome in place — everything but the five chrome bits
                        // (WS_POPUP and WS_VISIBLE included) survives the mask untouched.
                        nint style = Win32WindowHost.GetWindowLongPtrW(obsHwnd, Win32WindowHost.GwlStyle);
                        _ = Win32WindowHost.SetWindowLongPtrW(
                            obsHwnd, Win32WindowHost.GwlStyle, ObsWindowStyle.StripTopLevelChrome(style));

                        // Cover the embed area exactly; the control re-syncs on every
                        // layout pass anyway.
                        bool moved = Win32WindowHost.MoveWindow(obsHwnd, x, y, width, height, repaint: true);

                        // FRAMECHANGED is mandatory after the style change or the
                        // stale non-client metrics keep painting chrome shadows.
                        _ = Win32WindowHost.SetWindowPos(
                            obsHwnd, IntPtr.Zero, 0, 0, 0, 0,
                            Win32WindowHost.SwpNoSize | Win32WindowHost.SwpNoMove | Win32WindowHost.SwpNoActivate
                            | Win32WindowHost.SwpFrameChanged);

                        // UIPI silently no-ops all of the above when OBS runs elevated
                        // and Vyral does not, and the raw return values cannot be
                        // trusted (SetWindowLongPtrW hands back the previous value,
                        // which can legitimately be NULL/0) — so verify the observable
                        // effects instead: ownership set, chrome gone, window placed.
                        bool owned = Win32WindowHost.GetWindowLongPtrW(obsHwnd, Win32WindowHost.GwlHwndParent) == ownerHwnd;
                        nint styleNow = Win32WindowHost.GetWindowLongPtrW(obsHwnd, Win32WindowHost.GwlStyle);
                        failed = !owned
                            || (styleNow & ObsWindowStyle.TopLevelChromeMask) != 0
                            || !moved;

                        if (failed)
                        {
                            failDetail = $"Could not embed the OBS window (Win32 error {lastError}).";
                            logger.LogWarning(
                                "OBS host: embed attempt {Attempt}/{Max} failed — win32 error {Error}, owned={Owned}",
                                attempt, maxAttempts, lastError, owned);
                        }
                    }
                }
            }

            ObsHostStatus snapshot;
            IntPtr embeddedHwnd = IntPtr.Zero;
            lock (stateLock)
            {
                ThrowIfEmbedSupersededLocked(generation, cancellationToken);

                if (failed)
                {
                    // Best-effort: never leave a half-embedded OBS floating above
                    // Vyral in Failed state.
                    _ = Win32WindowHost.SetWindowLongPtrW(obsHwnd, Win32WindowHost.GwlHwndParent, IntPtr.Zero);
                    this.ownerHwnd = IntPtr.Zero;
                    state = ObsHostState.Failed;

                    // Distinguish the actionable cause: an elevated OBS cannot be
                    // owned by a non-elevated Vyral.
                    if (Win32WindowHost.IsProcessElevated(processId) && !Win32WindowHost.IsProcessElevated(Environment.ProcessId))
                    {
                        failDetail = EmbedUipiFailureDetail;
                        needsAdminRestart = true;
                    }

                    detail = failDetail;
                }
                else
                {
                    this.ownerHwnd = ownerHwnd;
                    lastEmbedX = x;
                    lastEmbedY = y;
                    lastEmbedWidth = width;
                    lastEmbedHeight = height;
                    state = ObsHostState.Embedded;
                    detail = null;
                    needsAdminRestart = false;
                    IsDetachedByUser = false;
                }

                embeddedHwnd = obsHwnd;
                snapshot = SnapshotLocked();
            }

            if (failed)
            {
                logger.LogWarning(
                    "OBS host: embedding (owner HWND 0x{OwnerHwnd:X}) failed: {Detail}", ownerHwnd.ToInt64(), failDetail);
                if (!RaiseStatusChanged(snapshot))
                {
                    // Superseded after the commit snapshot — a newer status
                    // was already delivered and wins; report superseded.
                    throw new OperationCanceledException(cancellationToken);
                }

                throw new InvalidOperationException(failDetail);
            }

            logger.LogInformation("OBS host: embedded — owned by HWND 0x{OwnerHwnd:X} at ({X},{Y}) {Width}x{Height}",
                ownerHwnd.ToInt64(), x, y, width, height);

            // Full invalidate — harmless with untouched paint pipelines and cures
            // a stale backing store from before a window recreation. Guarded
            // like the #128 health tail (#182): the generation is revalidated
            // under stateLock immediately before the redraw, and again after
            // it before UpdateWindow — a Park landing after the commit
            // snapshot above (on another thread, or re-entering during the
            // redraw's synchronous paint) aborts as superseded instead of
            // painting/clipping the parked window; the revalidation after
            // EnsureContained below reports the same supersede.
            lock (stateLock)
            {
                ThrowIfEmbedSupersededLocked(generation, cancellationToken);
                if (state != ObsHostState.Embedded)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                _ = Win32WindowHost.RedrawWindow(
                    embeddedHwnd, IntPtr.Zero, IntPtr.Zero,
                    Win32WindowHost.RdwInvalid | Win32WindowHost.RdwErase | Win32WindowHost.RdwFrame
                    | Win32WindowHost.RdwAllChildren | Win32WindowHost.RdwUpdateNow);

                ThrowIfEmbedSupersededLocked(generation, cancellationToken);
                if (state != ObsHostState.Embedded)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                _ = Win32WindowHost.UpdateWindow(embeddedHwnd);
            }

            // Containment last word: if OBS refused the contained size, clip
            // it — with this embed's generation, so a Park landing mid-ensure
            // aborts the clip instead of committing stale clip fields (#182).
            EnsureContained(embeddedHwnd, generation);

            // The Embedded snapshot above was taken under stateLock, but the
            // redraw/containment between then and now could still interleave
            // a Park (another thread around the lock, or re-entering during
            // a synchronous paint) — a superseding Park must not be followed
            // by this stale Embedded notification. Revalidate generation
            // and state immediately before firing; a superseded embed aborts
            // instead.
            // RaiseStatusChanged then serializes delivery in snapshot order
            // and closes the remaining gap between this recheck and the
            // handlers: a Park landing there is delivered first (or waits
            // for this delivery), and this snapshot is suppressed instead
            // of arriving after the Parked one.
            lock (stateLock)
            {
                ThrowIfEmbedSupersededLocked(generation, cancellationToken);
                if (state != ObsHostState.Embedded)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
            }

            if (!RaiseStatusChanged(snapshot))
            {
                throw new OperationCanceledException(cancellationToken);
            }

            // Delivery returned true, but a Park from another thread may
            // have snapshotted (newer sequence, bumped generation) after
            // RaiseStatusChanged's last per-handler check and before this
            // point — its own delivery was blocked on statusChangedLock
            // throughout. Re-validate before reporting success so a
            // superseded embed never reports success to its caller (#67);
            // the embed host re-checks GetStatus() again at activation for
            // a Park landing after this recheck.
            lock (stateLock)
            {
                ThrowIfEmbedSupersededLocked(generation, cancellationToken);
                if (state != ObsHostState.Embedded)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
            }
        }
        finally
        {
            embedGate.Release();
        }
    }

    /// <summary>
    /// True when the health tick's Embedded snapshot is still the live state:
    /// same embed generation (no Park/unembed/dispose since the snapshot) and
    /// still Embedded. Caller must hold <c>stateLock</c>. Used to revalidate
    /// before every outside-lock Win32 action the tick takes (#93).
    /// </summary>
    private bool IsEmbedSnapshotCurrentLocked(long generation) =>
        embedGeneration == generation && state == ObsHostState.Embedded;

    /// <summary>Throws when a park/unembed/dispose superseded the in-flight embed. Caller must hold stateLock.</summary>
    private void ThrowIfEmbedSupersededLocked(long generation, CancellationToken cancellationToken)
    {
        if (embedGeneration != generation)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    /// <summary>
    /// Sizes the embedded OBS window to the given size, keeping the last known
    /// embed position (screen pixels — the window is a top-level one now, its
    /// origin is the control's embed area, not a host child's 0,0). No-op when
    /// not Embedded.
    /// </summary>
    public void ResizeTo(int width, int height)
    {
        IntPtr hwnd;
        int x;
        int y;
        long generation;
        lock (stateLock)
        {
            if (state != ObsHostState.Embedded || obsHwnd == IntPtr.Zero)
            {
                return;
            }

            hwnd = obsHwnd;
            x = lastEmbedX;
            y = lastEmbedY;
            // Captured WITH the snapshot (#182, mirroring the #128 health
            // tail): the move/redraw/contain below revalidate this
            // generation immediately before their Win32 calls, so a Park
            // landing after this lock cannot have the parked window moved,
            // redrawn or clipped anyway.
            generation = embedGeneration;

            // Containment clamp — the composed rect can overflow an owner
            // (Vyral) window that shrank since the rect was stored. The
            // clamped values replace the stored ones, so the health check
            // restores the contained rect, not the oversized one.
            (x, y, width, height) = ClampToOwner(x, y, width, height);
            lastEmbedX = x;
            lastEmbedY = y;
            lastEmbedWidth = width;
            lastEmbedHeight = height;
        }

        // Generation check + MoveWindow stay under stateLock (#128/#182,
        // mirroring SelfHealRectIfDrifted): a Park on another thread cannot
        // interleave between the check and the Win32 call. The recheck
        // after MoveWindow guards a Park re-entering during MoveWindow's
        // synchronous notification (same thread): never redraw — or clip
        // via EnsureContained — over a parked window.
        lock (stateLock)
        {
            if (!IsEmbedSnapshotCurrentLocked(generation))
            {
                return;
            }

            _ = Win32WindowHost.MoveWindow(hwnd, x, y, width, height, repaint: true);

            if (!IsEmbedSnapshotCurrentLocked(generation))
            {
                return;
            }

            _ = Win32WindowHost.RedrawWindow(
                hwnd, IntPtr.Zero, IntPtr.Zero,
                Win32WindowHost.RdwInvalid | Win32WindowHost.RdwErase | Win32WindowHost.RdwAllChildren
                | Win32WindowHost.RdwUpdateNow);
        }

        EnsureContained(hwnd, generation);
    }

    /// <summary>
    /// Moves the embedded OBS window so its top-left sits at the given SCREEN
    /// pixel position, at the last known embed size. No-op when not Embedded.
    /// </summary>
    public void MoveTo(int x, int y)
    {
        IntPtr hwnd;
        int width;
        int height;
        long generation;
        lock (stateLock)
        {
            if (state != ObsHostState.Embedded || obsHwnd == IntPtr.Zero)
            {
                return;
            }

            hwnd = obsHwnd;
            width = lastEmbedWidth;
            height = lastEmbedHeight;
            // Captured WITH the snapshot (#182): see ResizeTo — the
            // move/redraw/contain below revalidate this generation
            // immediately before their Win32 calls.
            generation = embedGeneration;

            // Containment clamp — same invariant as ResizeTo: the moved rect
            // must stay inside the owner window, and the stored rect must be
            // the clamped one so self-heal cannot restore an oversized rect.
            (x, y, width, height) = ClampToOwner(x, y, width, height);
            lastEmbedX = x;
            lastEmbedY = y;
            lastEmbedWidth = width;
            lastEmbedHeight = height;
        }

        // Generation check + MoveWindow under stateLock with a post-move
        // recheck before RedrawWindow/EnsureContained (#128/#182): a Park
        // landing after the snapshot above aborts as Parked instead of
        // moving/redrawing/clipping the minimized window.
        lock (stateLock)
        {
            if (!IsEmbedSnapshotCurrentLocked(generation))
            {
                return;
            }

            _ = Win32WindowHost.MoveWindow(hwnd, x, y, width, height, repaint: true);

            if (!IsEmbedSnapshotCurrentLocked(generation))
            {
                return;
            }

            _ = Win32WindowHost.RedrawWindow(
                hwnd, IntPtr.Zero, IntPtr.Zero,
                Win32WindowHost.RdwInvalid | Win32WindowHost.RdwErase | Win32WindowHost.RdwAllChildren
                | Win32WindowHost.RdwUpdateNow);
        }

        EnsureContained(hwnd, generation);
    }

    /// <summary>
    /// Minimizes the OBS window and clears its ownership so it does not float
    /// above Vyral while minimized — it survives view teardown (tab switches,
    /// navigation) on the desktop. A minimized top-level window keeps its
    /// taskbar button — even if Vyral crashes right here, OBS stays running
    /// and recoverable. The window keeps its chrome-stripped style;
    /// <see cref="RestoreIntoAsync"/> re-owns on re-embed. The process and the
    /// window stay alive.
    /// </summary>
    public void Park()
    {
        ThrowIfDisposed();

        ObsHostStatus snapshot;
        lock (stateLock)
        {
            if (!Win32WindowHost.IsWindow(obsHwnd))
            {
                // Dead handle — user32 calls would act on garbage, so none
                // are made; but the lifecycle bookkeeping still happens.
                // Parking must supersede any in-flight embed (e.g. one
                // rediscovering a recreated OBS window): without the
                // generation bump and Parked state, that embed could finish
                // and resurrect OBS over the now-hidden tab.
                logger.LogWarning("OBS host: park skipped — window handle 0x{Hwnd:X} is not alive", obsHwnd.ToInt64());
                ownerHwnd = IntPtr.Zero;
                clippedToOwner = false;
                clipLeft = -1;
                clipTop = -1;
                clipRight = -1;
                clipBottom = -1;
                state = ObsHostState.Parked;
                detail = null;
                embedGeneration++;
                snapshot = SnapshotLocked();
            }
            else
            {
                _ = Win32WindowHost.ShowWindow(obsHwnd, Win32WindowHost.SwMinimize);
                ClearClipRegion(obsHwnd);
                _ = Win32WindowHost.SetWindowLongPtrW(obsHwnd, Win32WindowHost.GwlHwndParent, IntPtr.Zero);
                ownerHwnd = IntPtr.Zero;
                state = ObsHostState.Parked;
                detail = null;
                embedGeneration++;
                snapshot = SnapshotLocked();
            }
        }

        RaiseStatusChanged(snapshot);
    }

    /// <summary>
    /// True while a <see cref="RestoreIntoAsync"/> is in flight. The state
    /// stays <see cref="ObsHostState.Parked"/> until its embed commits, so
    /// this is the only signal that distinguishes an idle parked window from
    /// a restore under way — tab-leave parking must supersede the latter.
    /// </summary>
    public bool IsRestoreInFlight
    {
        get
        {
            lock (stateLock)
            {
                return restoreInFlight > 0;
            }
        }
    }

    /// <summary>
    /// Restores a parked OBS window back under the given owner window: undo
    /// Park's minimize, then re-embed (re-own, re-strip the chrome, position
    /// over the given screen-pixel rect).
    /// </summary>
    public async Task RestoreIntoAsync(
        IntPtr ownerHwnd, int x, int y, int width, int height,
        CancellationToken cancellationToken = default)
    {
        // Capture the generation and mark the restore in flight BEFORE the
        // SwRestore below: a Park landing between the restore-show and the
        // embed must supersede this restore (its embed core re-checks the
        // captured generation), not be laundered into a fresh capture.
        long generation;
        IntPtr hwnd;
        lock (stateLock)
        {
            generation = embedGeneration;
            restoreInFlight++;
            hwnd = obsHwnd;
        }

        try
        {
            if (!Win32WindowHost.IsWindow(hwnd))
            {
                // Dead handle — user32 calls would act on garbage. Throw (like
                // EmbedIntoAsync does for a missing window) instead of reporting
                // success: the caller treats a clean return as a live embed and
                // would activate its host over a blank embed area.
                logger.LogWarning("OBS host: restore failed — window handle 0x{Hwnd:X} is not alive", hwnd.ToInt64());
                throw new InvalidOperationException(
                    "No OBS window to restore — call EnsureRunningAsync and WaitForWindowAsync first.");
            }

            if (ownerHwnd == IntPtr.Zero)
            {
                throw new ArgumentException("The owner HWND must be non-zero.", nameof(ownerHwnd));
            }

            if (width <= 0 || height <= 0)
            {
                throw new ArgumentException("The embed rect must be non-empty.", nameof(width));
            }

            // Undo the minimize first — a minimized window would not paint at the
            // embed rect. The embed core then re-owns, re-strips and positions,
            // re-checking the generation captured above.
            _ = Win32WindowHost.ShowWindow(hwnd, Win32WindowHost.SwRestore);

            bool superseded;
            lock (stateLock)
            {
                superseded = embedGeneration != generation;
                if (superseded && state == ObsHostState.Parked && Win32WindowHost.IsWindow(hwnd))
                {
                    // A Park landed while/just before the restore-show above
                    // re-showed the window — hide it again so OBS is not left
                    // floating over the now-hidden tab. Other superseding
                    // states (detached ReadyToEmbed from an unembed/dispose)
                    // intentionally show the window and are left alone; the
                    // superseding Park/Unembed already delivered its status.
                    _ = Win32WindowHost.ShowWindow(hwnd, Win32WindowHost.SwMinimize);
                }
            }

            if (superseded)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            await EmbedIntoAsyncCore(ownerHwnd, x, y, width, height, generation, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            lock (stateLock)
            {
                restoreInFlight--;
            }
        }
    }

    /// <summary>
    /// Detaches the OBS window back to the desktop with its original style at a
    /// sane size — used on app exit. OBS KEEPS RUNNING: the state becomes
    /// ObsExited with Detail "detached — OBS still running" and a later
    /// EnsureRunningAsync adopts the same process again.
    /// </summary>
    /// <summary>
    /// App-exit cleanup: clears ownership and minimizes the OBS window
    /// WITHOUT restoring it — a minimized taskbar entry is the least
    /// intrusive way to leave a running OBS behind when Vyral closes.
    /// </summary>
    public void MinimizeDetached()
    {
        IntPtr hwnd;
        lock (stateLock)
        {
            hwnd = obsHwnd;
        }

        if (!Win32WindowHost.IsWindow(hwnd))
        {
            return;
        }

        ObsHostStatus snapshot;
        lock (stateLock)
        {
            ClearClipRegion(hwnd);

            _ = Win32WindowHost.SetWindowLongPtrW(hwnd, Win32WindowHost.GwlHwndParent, IntPtr.Zero);
            ownerHwnd = IntPtr.Zero;
            if (originalStyle is not null)
            {
                // Give the user back the full chrome — after Vyral closes they
                // interact with OBS through its own taskbar button.
                _ = Win32WindowHost.SetWindowLongPtrW(hwnd, Win32WindowHost.GwlStyle, originalStyle.Value);
            }

            exitMinimized = true;
            state = ObsHostState.Parked;
            detail = "detached — OBS still running";
            embedGeneration++;
            snapshot = SnapshotLocked();
        }

        _ = Win32WindowHost.ShowWindow(hwnd, Win32WindowHost.SwMinimize);
        RaiseStatusChanged(snapshot);
    }

    /// <summary>True after the user detached OBS via "Open in own window" — automatic embeds are suspended until cleared.</summary>
    public bool IsDetachedByUser { get; set; }

    public void UnembedToDesktop()
    {
        ObsHostStatus snapshot;
        bool wasLive;
        lock (stateLock)
        {
            IntPtr hwnd = obsHwnd;
            if (hwnd == IntPtr.Zero)
            {
                return; // no window was ever found — silent no-op, as before
            }

            if (!Win32WindowHost.IsWindow(hwnd))
            {
                // Stale handle (OBS closed/recreated its own window): user32
                // calls would act on garbage, so none are made — but the
                // lifecycle bookkeeping still happens, exactly like Park's
                // dead-handle branch. Without it the detach would neither
                // set IsDetachedByUser/ReadyToEmbed nor supersede an
                // in-flight embed, which could then finish and resurrect
                // the window after the user detached it.
                logger.LogInformation(
                    "OBS host: unembed — window handle 0x{Hwnd:X} is no longer alive; recording detached state without user32 calls", hwnd.ToInt64());
                ownerHwnd = IntPtr.Zero;
                clippedToOwner = false;
                clipLeft = -1;
                clipTop = -1;
                clipRight = -1;
                clipBottom = -1;
                IsDetachedByUser = true;
                state = ObsHostState.ReadyToEmbed;
                detail = "detached — running in its own window";
                embedGeneration++;
                snapshot = SnapshotLocked();
                wasLive = false;
            }
            else
            {
                // The containment clip must not survive the detach — the freed
                // window would stay cut.
                ClearClipRegion(hwnd);

                // Drop the ownership first — OBS must not float above Vyral.
                _ = Win32WindowHost.SetWindowLongPtrW(obsHwnd, Win32WindowHost.GwlHwndParent, IntPtr.Zero);
                ownerHwnd = IntPtr.Zero;

                // Guaranteed movable/resizable chrome: the saved "original" style
                // can itself be chrome-stripped (it is re-captured after OBS
                // recreates its window mid-embed), which would leave a title-bar-
                // less window nobody can drag.
                _ = Win32WindowHost.SetWindowLongPtrW(
                    obsHwnd, Win32WindowHost.GwlStyle,
                    (nint)(Win32WindowHost.WsOverlappedWindow | Win32WindowHost.WsVisible));
                _ = Win32WindowHost.SetWindowPos(
                    obsHwnd, IntPtr.Zero, 0, 0, 0, 0,
                    Win32WindowHost.SwpNoSize | Win32WindowHost.SwpNoMove
                    | Win32WindowHost.SwpNoActivate | Win32WindowHost.SwpFrameChanged);

                // A sane windowed size, centered on the desktop.
                if (Win32WindowHost.GetWindowRect(Win32WindowHost.GetDesktopWindow(), out Win32WindowHost.RECT desktop))
                {
                    int width = Math.Min(1600, desktop.Right - desktop.Left);
                    int height = Math.Min(900, desktop.Bottom - desktop.Top);
                    int x = desktop.Left + Math.Max(0, ((desktop.Right - desktop.Left) - width) / 2);
                    int y = desktop.Top + Math.Max(0, ((desktop.Bottom - desktop.Top) - height) / 2);
                    _ = Win32WindowHost.MoveWindow(obsHwnd, x, y, width, height, repaint: true);
                }

                _ = Win32WindowHost.ShowWindow(obsHwnd, Win32WindowHost.SwRestore);

                // Detached-but-recoverable: the window is a normal desktop window
                // and automatic embeds stay suspended (IsDetachedByUser) until the
                // user presses "Put back into Vyral".
                IsDetachedByUser = true;
                state = ObsHostState.ReadyToEmbed;
                detail = "detached — running in its own window";
                embedGeneration++;
                snapshot = SnapshotLocked();
                wasLive = true;
            }
        }

        if (wasLive)
        {
            logger.LogInformation("OBS host: window detached to the desktop (OBS pid {Pid} keeps running)", processId);
        }

        RaiseStatusChanged(snapshot);
    }

    /// <summary>
    /// Detaches the OBS window (Embedded/Parked) back to the desktop and
    /// releases the host mutex. Never kills obs64 — the user's OBS session
    /// must outlive VyralBot.
    /// </summary>
    public void Dispose()
    {
        lock (stateLock)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            embedGeneration++;
        }

        exitPollCts?.Cancel();
        // The poll task is abandoned on purpose: it observes the cancel within
        // a second and Dispose must never block on it.

        try
        {
            bool wasHosted;
            lock (stateLock)
            {
                // MinimizeDetached (App.OnExit) already detached, chrome-restored
                // and MINIMIZED the window — UnembedToDesktop here would restore
                // and show it again after Vyral closed, defeating the documented
                // exit behavior (a minimized taskbar entry, nothing intrusive).
                wasHosted = state is ObsHostState.Embedded or ObsHostState.Parked
                    && !exitMinimized;
            }

            if (wasHosted)
            {
                UnembedToDesktop();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "OBS host: unembed during dispose failed");
        }

        ReleaseHostMutex();

        Process? current;
        lock (stateLock)
        {
            current = process;
            process = null;
        }

        current?.Dispose(); // disposes the handle only — never kills OBS
    }

    // ---------------------------------------------------------------------
    // Internals
    // ---------------------------------------------------------------------

    private void Adopt(Process adopted)
    {
        ObsHostStatus snapshot;
        lock (stateLock)
        {
            if (process is { HasExited: false })
            {
                // Already adopted/launched a live obs64 — drop the duplicate probe.
                adopted.Dispose();
                return;
            }

            process = adopted;
            processId = adopted.Id;
            ResetWindowLocked();
            state = ObsHostState.WaitingForWindow;
            detail = $"adopted running obs64 (pid {processId})";
            snapshot = SnapshotLocked();
        }

        logger.LogInformation("OBS host: adopted running obs64 (pid {Pid})", processId);
        RestartExitPoll();
        RaiseStatusChanged(snapshot);
    }

    private static Process? FindRunningObs()
    {
        Process[] candidates;
        try
        {
            candidates = Process.GetProcessesByName(ObsProcessName);
        }
        catch (Exception)
        {
            return null;
        }

        Process? alive = null;
        foreach (Process candidate in candidates)
        {
            if (alive is null)
            {
                try
                {
                    if (!candidate.HasExited)
                    {
                        alive = candidate;
                        continue;
                    }
                }
                catch (Exception)
                {
                    // Exited between listing and probing — fall through to Dispose.
                }
            }

            candidate.Dispose();
        }

        return alive;
    }

    private void OnWindowFound(IntPtr hwnd)
    {
        ObsHostStatus snapshot;
        lock (stateLock)
        {
            obsHwnd = hwnd;
            windowMissingTicks = 0;
            originalStyle = Win32WindowHost.GetWindowLongPtrW(hwnd, Win32WindowHost.GwlStyle);

            if (state is ObsHostState.Launching or ObsHostState.WaitingForWindow
                or ObsHostState.ObsExited or ObsHostState.Failed or ObsHostState.NotInstalled)
            {
                state = ObsHostState.ReadyToEmbed;
                detail = null;
            }

            snapshot = SnapshotLocked();
        }

        logger.LogInformation("OBS host: main window found (hwnd 0x{Hwnd:X})", hwnd.ToInt64());
        RaiseStatusChanged(snapshot);
    }

    /// <summary>
    /// The largest visible, titled, "Qt"-prefixed window of the given PID that
    /// meets the minimum plausible main-window size.
    /// </summary>
    private static IntPtr FindObsMainWindow(int pid)
    {
        IntPtr best = IntPtr.Zero;
        long bestArea = 0;

        _ = Win32WindowHost.EnumWindows((hwnd, _) =>
        {
            if (Win32WindowHost.GetWindowThreadProcessId(hwnd, out uint windowPid) != 0
                && windowPid == (uint)pid
                && Win32WindowHost.IsWindowVisible(hwnd)
                && HasClassNamePrefix(hwnd, QtClassPrefix)
                && HasNonEmptyTitle(hwnd)
                && Win32WindowHost.GetWindowRect(hwnd, out Win32WindowHost.RECT rect))
            {
                long width = rect.Right - rect.Left;
                long height = rect.Bottom - rect.Top;
                if (width >= MinWindowWidth && height >= MinWindowHeight)
                {
                    long area = width * height;
                    if (area > bestArea)
                    {
                        bestArea = area;
                        best = hwnd;
                    }
                }
            }

            return true; // keep enumerating
        }, IntPtr.Zero);

        return best;
    }

    private static bool HasClassNamePrefix(IntPtr hwnd, string prefix)
    {
        var buffer = new StringBuilder(256);
        return Win32WindowHost.GetClassNameW(hwnd, buffer, buffer.Capacity) > 0
            && buffer.ToString().StartsWith(prefix, StringComparison.Ordinal);
    }

    private static bool HasNonEmptyTitle(IntPtr hwnd)
    {
        var buffer = new StringBuilder(256);
        return Win32WindowHost.GetWindowTextW(hwnd, buffer, buffer.Capacity) > 0;
    }

    /// <summary>
    /// Starts a fresh exit poll for the CURRENT process. Called whenever the
    /// process reference is replaced (adopt or relaunch): the previous poll's
    /// generation is cancelled, so a relaunched obs64 is monitored by a new
    /// loop instead of nobody.
    /// </summary>
    private void RestartExitPoll()
    {
        Process? target;
        CancellationTokenSource cts;
        lock (stateLock)
        {
            exitPollCts?.Cancel();
            exitPollCts?.Dispose();
            target = process;
            cts = exitPollCts = new CancellationTokenSource();
        }

        if (target is null)
        {
            return;
        }

        _ = Task.Run(() => PollProcessExit(target, cts));
    }

    /// <summary>
    /// 1 Hz self-heal for the embedded window. OBS is an OWNED top-level
    /// window now, so health = handle alive + still owned by Vyral + visible.
    /// When OBS recreated its Qt main window (the handle died), re-discover
    /// the current one; then re-apply the ownership, show the window and
    /// MoveWindow it back to the last known rect (idempotent with the
    /// control's layout-driven re-sync). Runs on the poll thread.
    /// </summary>
    private async Task CheckEmbedHealthAsync(CancellationToken cancellationToken)
    {
        IntPtr hwnd;
        IntPtr owner;
        int x;
        int y;
        int width;
        int height;
        long generation;
        lock (stateLock)
        {
            if (state != ObsHostState.Embedded || obsHwnd == IntPtr.Zero || ownerHwnd == IntPtr.Zero)
            {
                return;
            }

            hwnd = obsHwnd;
            owner = ownerHwnd;
            x = lastEmbedX;
            y = lastEmbedY;
            width = lastEmbedWidth;
            height = lastEmbedHeight;

            // Captured WITH the snapshot (#93): every action below (rediscovery
            // bookkeeping, zombie failure, rect self-heal, SwShow, re-embed)
            // revalidates this generation before acting. Previously the tick
            // snapshotted no generation and finished through the PUBLIC
            // EmbedIntoAsync, which captured the generation fresh — a Park
            // landing mid-tick bumped it and was thereby laundered into a
            // license to re-embed over the hidden tab.
            generation = embedGeneration;
        }

        if (!Win32WindowHost.IsWindow(hwnd))
        {
            IntPtr fresh = processId != 0 ? FindObsMainWindow(processId) : IntPtr.Zero;
            if (fresh == IntPtr.Zero || !Win32WindowHost.IsWindow(fresh))
            {
                // OBS is between windows (scene collection load, etc.) — next
                // tick retries. But obs64 alive with NO window for a sustained
                // stretch is a dead Qt UI (zombie): the embed area stays blank
                // forever and Relaunch alone cannot recover it (EnsureRunning
                // would just adopt the same zombie). Surface Failed after the
                // bounded window — never kill OBS by design.
                int missingTicks;
                lock (stateLock)
                {
                    // A Park mid-tick superseded this snapshot — stand down
                    // instead of counting toward (or firing) a zombie failure
                    // over the parked state.
                    if (!IsEmbedSnapshotCurrentLocked(generation))
                    {
                        return;
                    }

                    missingTicks = ++windowMissingTicks;
                }

                if (missingTicks >= ZombieWindowTicks)
                {
                    ObsHostStatus zombieSnapshot;
                    lock (stateLock)
                    {
                        if (!IsEmbedSnapshotCurrentLocked(generation))
                        {
                            return;
                        }

                        windowMissingTicks = 0;

                        // Transition under the same lock (SetState would race a
                        // Park between revalidation and its own lock): a Park
                        // landing here must win over the zombie failure.
                        state = ObsHostState.Failed;
                        detail = "OBS is running but its window is gone (crashed UI). Close OBS via its tray icon or Task Manager, then press Relaunch.";
                        zombieSnapshot = SnapshotLocked();
                    }

                    logger.LogWarning(
                        "OBS host: obs64 (pid {Pid}) has had no window for {Seconds}s — zombie UI, giving up the embed",
                        processId, ZombieWindowTicks);
                    RaiseStatusChanged(zombieSnapshot);
                }

                return;
            }

            lock (stateLock)
            {
                // Parked/unembedded while rediscovering — the snapshot this
                // tick is healing no longer exists; do not adopt the fresh
                // handle into a parked host (it would be shown and embedded
                // below over the hidden tab).
                if (!IsEmbedSnapshotCurrentLocked(generation))
                {
                    return;
                }

                windowMissingTicks = 0;
                if (obsHwnd != fresh)
                {
                    logger.LogInformation(
                        "OBS host: window handle changed 0x{Old:X} → 0x{New:X} (OBS recreated its window)",
                        obsHwnd.ToInt64(), fresh.ToInt64());
                    obsHwnd = fresh;
                    originalStyle = null; // the recreated window has its own original style
                    hwnd = fresh;
                }
            }
        }
        else if (Win32WindowHost.GetWindowLongPtrW(hwnd, Win32WindowHost.GwlHwndParent) == owner
            && Win32WindowHost.IsWindowVisible(hwnd))
        {
            lock (stateLock)
            {
                // Parked mid-tick: the window may have looked healthy at the
                // check above, but the snapshot is superseded — do not move
                // or clip a parked window.
                if (!IsEmbedSnapshotCurrentLocked(generation))
                {
                    return;
                }

                windowMissingTicks = 0;
            }

            if (!SelfHealRectIfDrifted(hwnd, generation, x, y, width, height))
            {
                return; // superseded mid-heal (Park) — never move/clip a parked window
            }

            EnsureContained(hwnd, generation); // a refused resize must never linger unclipped
            return; // healthy
        }
        else
        {
            logger.LogInformation(
                "OBS host: embedded window 0x{Hwnd:X} lost its owner/visibility — re-applying ownership and the last rect",
                hwnd.ToInt64());
        }

        // Revalidate BEFORE showing anything: a Park that landed anywhere
        // since the initial snapshot already minimized the window — showing
        // it here would resurrect OBS over the hidden tab.
        lock (stateLock)
        {
            if (!IsEmbedSnapshotCurrentLocked(generation) || obsHwnd != hwnd || ownerHwnd != owner)
            {
                return;
            }
        }

        // Show first — a window minimized from outside (taskbar) would not
        // paint at the rect until restored.
        _ = Win32WindowHost.ShowWindow(hwnd, Win32WindowHost.SwShow);

        // Revalidate AFTER the show (mirrors RestoreIntoAsync's superseded
        // handling): a Park landing during/just after the SwShow bumped the
        // generation, so hide the window again and stand down — never fall
        // through to a re-embed.
        bool superseded;
        lock (stateLock)
        {
            superseded = !IsEmbedSnapshotCurrentLocked(generation)
                || obsHwnd != hwnd
                || ownerHwnd != owner;
            if (superseded && state == ObsHostState.Parked && Win32WindowHost.IsWindow(hwnd))
            {
                _ = Win32WindowHost.ShowWindow(hwnd, Win32WindowHost.SwMinimize);
            }
        }

        if (superseded)
        {
            return;
        }

        try
        {
            // The embed CORE with the snapshot-captured generation — never the
            // public EmbedIntoAsync, whose fresh capture laundered a mid-tick
            // Park into a re-embed license (#93). The core revalidates this
            // generation at gate entry, per retry attempt and at commit.
            await EmbedIntoAsyncCore(owner, x, y, width, height, generation, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Superseded by a park/unembed while awaiting the retry — the
            // next tick re-reads state (no longer Embedded) and stands down.
        }
        catch (OperationCanceledException)
        {
            throw; // poll shutdown/dispose — PollProcessExit ends the loop
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "OBS host: embed self-heal failed — will retry next tick");
        }
    }

    /// <summary>
    /// Position/size half of the 1 Hz self-heal: ownership and visibility can
    /// be intact while the window rect still drifted (a stale measurement
    /// pushed it around) or SPILLED OUTSIDE THE OWNER (WPF does not clip
    /// children). The stored rect is re-clamped against the CURRENT owner
    /// rect, and when the live rect is more than
    /// <see cref="ContainmentTolerancePx"/> px off that target in either
    /// dimension — or extends past the owner window on any side — MoveWindow
    /// puts it back and redraws; a spill then survives at most one poll tick.
    /// Runs on the poll thread. Returns false when the tick's snapshot was
    /// superseded (Park) — the caller must then not touch the window again
    /// this tick (#128).
    /// </summary>
    private bool SelfHealRectIfDrifted(IntPtr hwnd, long generation, int x, int y, int width, int height)
    {
        if (!Win32WindowHost.GetWindowRect(hwnd, out Win32WindowHost.RECT live))
        {
            return true; // unreadable rect — EnsureContained makes its own call (and revalidates)
        }

        // Re-clamp against the CURRENT owner rect — Vyral may have shrunk
        // since the rect was stored.
        (x, y, width, height) = ClampToOwner(x, y, width, height);

        int liveWidth = live.Right - live.Left;
        int liveHeight = live.Bottom - live.Top;
        bool sizeDrifted = Math.Abs(liveWidth - width) > 2 || Math.Abs(liveHeight - height) > 2;
        bool spilled = !IsRectInsideOwner(live);
        if (!sizeDrifted && !spilled)
        {
            return true; // nothing to heal — EnsureContained revalidates the generation itself
        }

        logger.LogInformation(
            "OBS host: embedded window rect ({Left},{Top}) {LiveWidth}x{LiveHeight} drifted/spilled from ({X},{Y}) {Width}x{Height} — restoring",
            live.Left, live.Top, liveWidth, liveHeight, x, y, width, height);

        // Persist the clamped rect — the next tick must compare against the
        // contained target, not the oversized one — and move the window.
        // The generation check, persist and MoveWindow stay under stateLock
        // (#128, mirroring the embed core's surgery): a Park on another
        // thread cannot interleave between the check and the Win32 call and
        // have its minimized window moved anyway. The recheck after
        // MoveWindow guards a Park re-entering during MoveWindow's
        // synchronous notification (same thread): never redraw — or report
        // the heal as done — over a parked window.
        lock (stateLock)
        {
            if (!IsEmbedSnapshotCurrentLocked(generation))
            {
                return false;
            }

            lastEmbedX = x;
            lastEmbedY = y;
            lastEmbedWidth = width;
            lastEmbedHeight = height;

            _ = Win32WindowHost.MoveWindow(hwnd, x, y, width, height, repaint: true);

            if (!IsEmbedSnapshotCurrentLocked(generation))
            {
                return false;
            }

            _ = Win32WindowHost.RedrawWindow(
                hwnd, IntPtr.Zero, IntPtr.Zero,
                Win32WindowHost.RdwInvalid | Win32WindowHost.RdwErase | Win32WindowHost.RdwAllChildren
                | Win32WindowHost.RdwUpdateNow);
        }

        return true;
    }

    /// <summary>
    /// True when <paramref name="rect"/> lies fully inside the owner (Vyral)
    /// window rect, within a <see cref="ContainmentTolerancePx"/> px rounding
    /// tolerance. An unknown owner window answers true — containment cannot
    /// be judged there and the health check must not fight a rect it cannot
    /// see.
    /// </summary>
    private bool IsRectInsideOwner(Win32WindowHost.RECT rect)
    {
        IntPtr owner;
        lock (stateLock)
        {
            owner = ownerHwnd;
        }

        if (owner == IntPtr.Zero || !Win32WindowHost.IsWindow(owner)
            || !Win32WindowHost.GetWindowRect(owner, out Win32WindowHost.RECT ownerRect)
            || IsPhantomRect(ownerRect))
        {
            return true;
        }

        return rect.Left >= ownerRect.Left - ContainmentTolerancePx
            && rect.Top >= ownerRect.Top - ContainmentTolerancePx
            && rect.Right <= ownerRect.Right + ContainmentTolerancePx
            && rect.Bottom <= ownerRect.Bottom + ContainmentTolerancePx;
    }

    /// <summary>
    /// Intersects the desired rect with the owner (Vyral) window rect so OBS
    /// can never extend past the app — the authoritative containment, because
    /// WPF does not clip children and the control's DIPs measurement can be
    /// stale. Keeps at least a minimal usable size; when the intersection
    /// would be smaller, the rect is anchored at the owner's top-left with the
    /// minimal size. Returns the rect unclamped when the owner is unknown or
    /// no longer a window.
    /// </summary>
    private (int X, int Y, int W, int H) ClampToOwner(int x, int y, int w, int h)
    {
        IntPtr owner;
        lock (stateLock)
        {
            owner = ownerHwnd;
        }

        if (owner == IntPtr.Zero || !Win32WindowHost.IsWindow(owner)
            || !Win32WindowHost.GetWindowRect(owner, out Win32WindowHost.RECT ownerRect)
            || IsPhantomRect(ownerRect))
        {
            return (x, y, w, h);
        }

        int left = Math.Max(x, ownerRect.Left);
        int top = Math.Max(y, ownerRect.Top);
        int width = Math.Min(x + w, ownerRect.Right) - left;
        int height = Math.Min(y + h, ownerRect.Bottom) - top;

        if (width < MinEmbedWidth || height < MinEmbedHeight)
        {
            // Degenerate intersection (the owner shrank past the rect's
            // offset) — anchor a minimal rect inside the owner's top-left
            // corner so OBS stays fully visible and usable.
            left = ownerRect.Left;
            top = ownerRect.Top;
            width = Math.Max(1, Math.Min(MinEmbedWidth, ownerRect.Right - ownerRect.Left));
            height = Math.Max(1, Math.Min(MinEmbedHeight, ownerRect.Bottom - ownerRect.Top));
        }

        return (left, top, width, height);
    }

    /// <summary>
    /// Minimized windows report the -32000 phantom rect — containment must
    /// not be enforced against it.
    /// </summary>
    private static bool IsPhantomRect(Win32WindowHost.RECT rect) => rect.Left < -30000 || rect.Top < -30000;

    /// <summary>
    /// Final containment enforcement, run after every move/resize attempt and
    /// by the 1 Hz health check: reads back the LIVE window rect and, when the
    /// window still extends past the owner (Vyral) window, clips its window
    /// region to the intersection. This is needed because OBS's Qt enforces a
    /// minimum window size in WM_WINDOWPOSCHANGING and can silently refuse
    /// the contained size MoveWindow just requested — a refused resize would
    /// otherwise spill outside the app with no recourse. The clip is removed
    /// as soon as the window is contained without it, and whenever the window
    /// is detached back to the desktop. Region coordinates are relative to
    /// the window's client origin, which for the chrome-stripped WS_POPUP
    /// window is its top-left corner. The generation snapshot is revalidated
    /// at entry and immediately before the clip is applied/cleared, and the
    /// apply is atomic under <c>stateLock</c> (#128) — a Park landing
    /// mid-ensure must never leave the minimized window clipped, nor stale
    /// clip fields committed over the Park's clear. Callers holding a
    /// snapshot (health tick, embed core, resize/move — #182) pass it; a
    /// caller that passes none captures the generation HERE at entry
    /// (aborting at once unless still Embedded), so no path ever ensures
    /// containment without a generation guard.
    /// </summary>
    private void EnsureContained(IntPtr hwnd, long? generation = null)
    {
        lock (stateLock)
        {
            if (generation.HasValue)
            {
                if (!IsEmbedSnapshotCurrentLocked(generation.Value))
                {
                    return;
                }
            }
            else
            {
                // Capture-at-entry fallback (#182): snapshot the current
                // generation — a Park that already landed leaves the host
                // Parked, which IsEmbedSnapshotCurrentLocked then rejects
                // at every recheck below if it lands mid-ensure.
                generation = embedGeneration;
                if (state != ObsHostState.Embedded)
                {
                    return;
                }
            }
        }

        if (!Win32WindowHost.GetWindowRect(hwnd, out Win32WindowHost.RECT live))
        {
            return;
        }

        IntPtr owner;
        lock (stateLock)
        {
            owner = ownerHwnd;
        }

        if (owner == IntPtr.Zero || !Win32WindowHost.IsWindow(owner)
            || !Win32WindowHost.GetWindowRect(owner, out Win32WindowHost.RECT ownerRect)
            || IsPhantomRect(ownerRect))
        {
            return; // containment cannot be judged — leave the window alone
        }

        if (IsRectInsideOwner(live))
        {
            lock (stateLock)
            {
                if (generation.HasValue && !IsEmbedSnapshotCurrentLocked(generation.Value))
                {
                    return;
                }

                if (clippedToOwner)
                {
                    // Contained again (OBS accepted a smaller size) — no clipping.
                    // ClearClipRegion's own lock acquisition is reentrant here.
                    ClearClipRegion(hwnd);
                }
            }

            return;
        }

        int left = Math.Max(ownerRect.Left, live.Left) - live.Left;
        int top = Math.Max(ownerRect.Top, live.Top) - live.Top;
        int right = Math.Min(live.Right, ownerRect.Right) - live.Left;
        int bottom = Math.Min(live.Bottom, ownerRect.Bottom) - live.Top;
        if (right - left < 1 || bottom - top < 1)
        {
            return; // degenerate intersection — keep the current region
        }

        bool clippedNow = false;
        lock (stateLock)
        {
            // Atomic check-and-clip (#128): revalidate the tick snapshot and
            // apply the region + commit its tracking fields under the lock,
            // so a Park cannot land between the reads above and SetWindowRgn
            // and have the minimized window clipped with stale fields
            // committed over its clear. The recheck after SetWindowRgn
            // covers a Park re-entering during the redraw notification on
            // this thread: undo the clip, commit nothing.
            if (generation.HasValue && !IsEmbedSnapshotCurrentLocked(generation.Value))
            {
                return;
            }

            if (clippedToOwner
                && clipLeft == left && clipTop == top
                && clipRight == right && clipBottom == bottom)
            {
                return; // clip is current — avoid re-applying it every tick
            }

            IntPtr region = Win32WindowHost.CreateRectRgn(left, top, right, bottom);
            if (region == IntPtr.Zero)
            {
                return;
            }

            if (!Win32WindowHost.SetWindowRgn(hwnd, region, redraw: true))
            {
                _ = Win32WindowHost.DeleteObject(region); // system did not take ownership
                return;
            }

            if (generation.HasValue && !IsEmbedSnapshotCurrentLocked(generation.Value))
            {
                ClearClipRegion(hwnd);
                return;
            }

            clippedToOwner = true;
            clipLeft = left;
            clipTop = top;
            clipRight = right;
            clipBottom = bottom;
            clippedNow = true;
        }

        if (clippedNow)
        {
            logger.LogInformation(
                "OBS host: window refuses the contained size — clipped its region to ({Left},{Top}) {Width}x{Height}",
                left, top, right - left, bottom - top);
        }
    }

    /// <summary>Removes the containment clip region (detach, park, unembed).</summary>
    private void ClearClipRegion(IntPtr hwnd)
    {
        _ = Win32WindowHost.SetWindowRgn(hwnd, IntPtr.Zero, redraw: true);
        lock (stateLock)
        {
            clippedToOwner = false;
            clipLeft = -1;
            clipTop = -1;
            clipRight = -1;
            clipBottom = -1;
        }
    }

    private async Task PollProcessExit(Process target, CancellationTokenSource cts)
    {
        try
        {
            while (!cts.IsCancellationRequested)
            {
                await Task.Delay(exitPollInterval, cts.Token).ConfigureAwait(false);

                bool exited;
                try
                {
                    exited = target.HasExited;
                }
                catch (Exception)
                {
                    // Disposed or raced — cancellation/Dispose ends the loop anyway.
                    continue;
                }

                if (!exited)
                {
                    // OBS with many dock plugins can take longer than the
                    // caller's WaitForWindowAsync timeout to show its window —
                    // keep discovering for the life of the process so the
                    // ReadyToEmbed → embed flow always completes eventually.
                    bool waiting;
                    lock (stateLock)
                    {
                        waiting = state is ObsHostState.Launching or ObsHostState.WaitingForWindow;
                    }

                    if (waiting && processId != 0)
                    {
                        IntPtr hwnd = FindObsMainWindow(processId);
                        if (hwnd != IntPtr.Zero)
                        {
                            OnWindowFound(hwnd);
                        }
                    }

                    await CheckEmbedHealthAsync(cts.Token).ConfigureAwait(false);
                    continue;
                }

                ObsHostStatus snapshot;
                lock (stateLock)
                {
                    // A newer process replaced this poll's target — its own
                    // generation reports the exit.
                    if (!ReferenceEquals(process, target))
                    {
                        return;
                    }

                    process = null;
                    state = ObsHostState.ObsExited;
                    detail = "obs64 process has exited";
                    snapshot = SnapshotLocked();
                }

                logger.LogInformation("OBS host: obs64 (pid {Pid}) has exited", processId);
                target.Dispose(); // the exited process's handle only — never a kill
                ReleaseHostMutex();
                ObsProcessExited?.Invoke();
                RaiseStatusChanged(snapshot);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // Disposed or replaced — expected shutdown of the poll loop.
        }
    }

    private void ResetWindowLocked()
    {
        // A fresh obs64 process owns a fresh window; stale discovery from a
        // previous process must not leak into the new state.
        obsHwnd = IntPtr.Zero;
        originalStyle = null;
        ownerHwnd = IntPtr.Zero;
        lastEmbedX = 0;
        lastEmbedY = 0;
        lastEmbedWidth = 0;
        lastEmbedHeight = 0;
        clippedToOwner = false;
        clipLeft = -1;
        clipTop = -1;
        clipRight = -1;
        clipBottom = -1;
        windowMissingTicks = 0;
    }

    // Caller must hold stateLock. The sequence is assigned here so every
    // snapshot's order matches the state-change order under the lock;
    // GetStatus snapshots consume a sequence too but are never delivered,
    // which only leaves harmless gaps — and (forDelivery: false) they do
    // not advance newestDeliverableNotificationSequence, so a mere poll
    // can never supersede an in-flight delivery.
    private ObsHostStatus SnapshotLocked(bool forDelivery = true)
    {
        long sequence = ++statusNotificationSequence;
        if (forDelivery)
        {
            System.Threading.Volatile.Write(
                ref newestDeliverableNotificationSequence, sequence);
        }

        return new(state, detail, processId, obsHwnd) { NotificationSequence = sequence };
    }

    /// <summary>
    /// Takes the cross-instance host mutex (a short wait — the other instance
    /// answers within it). An <see cref="AbandonedMutexException"/> means the
    /// previous holder crashed while hosting; ownership passes to us, which is
    /// exactly the recovery we want.
    /// </summary>
    private bool TryAcquireHostMutex()
    {
        lock (hostMutexGate)
        {
            if (hostMutex is not null)
            {
                return true; // this instance already hosts
            }

            var mutex = new Mutex(initiallyOwned: false, hostMutexName);
            bool acquired;
            try
            {
                try
                {
                    acquired = mutex.WaitOne(hostMutexTimeout);
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }
            }
            catch (Exception)
            {
                // The mutex was disposed concurrently (release from the exit
                // poll) — treat as not acquired this round.
                mutex.Dispose();
                return false;
            }

            if (!acquired)
            {
                mutex.Dispose();
                return false;
            }

            hostMutex = mutex;
            hostMutexOwnerThreadId = Environment.CurrentManagedThreadId;
            return true;
        }
    }

    /// <summary>
    /// Releases and disposes the host mutex. ReleaseMutex is thread-affine —
    /// from any other thread the disposed handle simply abandons the mutex,
    /// which the next acquirer recovers from explicitly.
    /// </summary>
    private void ReleaseHostMutex()
    {
        Mutex? mutex;
        int ownerThreadId;
        lock (hostMutexGate)
        {
            mutex = hostMutex;
            hostMutex = null;
            ownerThreadId = hostMutexOwnerThreadId;
            hostMutexOwnerThreadId = -1;
        }

        if (mutex is null)
        {
            return;
        }

        if (ownerThreadId == Environment.CurrentManagedThreadId)
        {
            try
            {
                mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Already released — the dispose below still applies.
            }
        }

        try
        {
            mutex.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void SetState(ObsHostState newState, string? detail)
    {
        ObsHostStatus snapshot;
        lock (stateLock)
        {
            state = newState;
            this.detail = detail;
            snapshot = SnapshotLocked();
        }

        RaiseStatusChanged(snapshot);
    }

    private void ThrowIfDisposed()
    {
        if (disposed)
        {
            throw new ObjectDisposedException(nameof(ObsWindowHostService));
        }
    }
}
