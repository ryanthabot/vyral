using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using VyralBot.Integrations.Obs.Hosting;

namespace VyralBot.UI.Controls;

/// <summary>
/// Hosts the real obs64.exe window inside WPF: the
/// <see cref="ObsWindowHostService"/> makes Vyral's TOP-LEVEL window the OBS
/// window's OWNER (never SetParent — cross-process reparenting breaks the
/// foreign window's DWM paint pipeline) and this control keeps the owned
/// top-level window positioned exactly over its own area. The HwndHost's
/// STATIC child HWND stays (the base class requires one) but is only a
/// placeholder — position sync reads this control's screen rect directly.
/// Position sync runs on <see cref="LayoutUpdated">LayoutUpdated</see> (every
/// layout pass) and the host Window's LocationChanged (a window DRAG changes
/// screen coordinates without changing WPF layout at all); each sync is
/// change-throttled. Detach and HWND teardown PARK the OBS window — minimized
/// with ownership cleared (taskbar button kept) — so the process and window
/// survive navigation, and even a Vyral crash leaves a recoverable OBS; a
/// later Attach restores it. <see cref="StatusChanged"/> arrives on
/// threadpool threads: embed attempts marshal to the dispatcher (PointToScreen
/// is UI-thread-only), and the <see cref="IsActive"/> dependency property is
/// written through a dispatcher guard. Embed/restore attempts additionally
/// require the host to be VISIBLE with a settled size (#93): a tab-switch
/// collapse flips <see cref="FrameworkElement.IsVisible"/> synchronously while
/// ActualWidth/ActualHeight still hold stale pre-collapse values, and Park()
/// raises Parked synchronously — without the visibility gate that raise
/// re-embeds OBS over the collapsing tab from inside the Park call stack.
/// </summary>
public sealed class ObsWindowEmbedHost : HwndHost
{
    private const uint WsChild = 0x4000_0000;
    private const uint WsVisible = 0x1000_0000;
    private const uint GaRoot = 2;

    private ObsWindowHostService? service;
    private IntPtr childHwnd;
    private bool disposed;
    private bool statusSubscribed;
    private int embedding; // 1 while an embed attempt is in flight (attach, Loaded and StatusChanged can race)

    // The window hooked for LocationChanged (null until first hooked); the
    // owner HWND itself is re-resolved per embed attempt (cheap, and immune
    // to window recreation).
    private Window? hookedWindow;
    private bool layoutSubscribed;

    // Last rect pushed to the service (screen px) — LayoutUpdated is chatty,
    // so sync only when something actually changed.
    private int lastSyncX = -1;
    private int lastSyncY = -1;
    private int lastSyncWidth = -1;
    private int lastSyncHeight = -1;

    /// <summary>True while the OBS window lives (owned and positioned) over this host; bindable for a "hosted" badge.</summary>
    public static readonly DependencyProperty IsActiveProperty =
        DependencyProperty.Register(
            nameof(IsActive), typeof(bool), typeof(ObsWindowEmbedHost),
            new PropertyMetadata(false));

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        private set => SetIsActive(value);
    }

    public ObsWindowEmbedHost()
    {
        Loaded += static (sender, _) => ((ObsWindowEmbedHost)sender).EmbedBestEffort();
        // Retry when the host becomes visible again (tab re-show, window
        // show): embed attempts are refused while invisible (#93), so this is
        // what completes a deferred embed once the host is back on screen.
        IsVisibleChanged += static (sender, _) => ((ObsWindowEmbedHost)sender).EmbedBestEffort();
    }

    /// <summary>
    /// Binds the host to the OBS window service and embeds immediately when the
    /// host is already sized and OBS is ReadyToEmbed/Embedded/Parked. Otherwise
    /// it subscribes to <see cref="ObsWindowHostService.StatusChanged"/> and
    /// completes the embed once OBS reaches an embeddable state.
    /// </summary>
    /// <summary>Re-runs the embed attempt — used when the Full OBS tab becomes visible again.</summary>
    public void EnsureEmbedded() => EmbedBestEffort();

    public void Attach(ObsWindowHostService service)
    {
        if (this.service is { } previous && !ReferenceEquals(previous, service))
        {
            UnsubscribeStatus(previous);
        }

        this.service = service ?? throw new ArgumentNullException(nameof(service));
        EmbedBestEffort();
    }

    /// <summary>
    /// Parks the OBS window (minimized, ownership cleared — the process and
    /// window stay alive and reachable via the taskbar) and drops the badge.
    /// The next Attach restores it.
    /// </summary>
    public void Detach()
    {
        ObsWindowHostService? current = service;
        service = null;
        UnsubscribeStatus(current);
        UnhookSync();
        SetIsActive(false);
        ParkIfEmbedded(current);
        ResetSyncCache();
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        // HwndHost rebuilds the child when re-entering the tree — the disposed
        // flag must not survive that.
        disposed = false;
        // A stock STATIC class paints its area white until the OBS window
        // covers it — a huge bright rectangle on the dark page. The custom
        // class below erases with the app's own background color instead.
        EnsureBackgroundClass();
        childHwnd = CreateWindowExW(
            exStyle: 0,
            className: BackgroundClassName,
            windowName: null,
            style: WsChild | WsVisible,
            x: 0, y: 0, width: 0, height: 0,
            hwndParent: hwndParent.Handle,
            hMenu: IntPtr.Zero,
            hInstance: GetModuleHandleW(null),
            lpParam: IntPtr.Zero);
        if (childHwnd == IntPtr.Zero)
        {
            // Custom class refused (unexpected) — fall back to the stock class
            // rather than losing the embed pipeline over cosmetics.
            childHwnd = CreateWindowExW(
                exStyle: 0,
                className: "STATIC",
                windowName: null,
                style: WsChild | WsVisible,
                x: 0, y: 0, width: 0, height: 0,
                hwndParent: hwndParent.Handle,
                hMenu: IntPtr.Zero, hInstance: IntPtr.Zero, lpParam: IntPtr.Zero);
        }
        return new HandleRef(this, childHwnd);
    }

    private const string BackgroundClassName = "VyralObsEmbedPlaceholder";

    // 1 once the placeholder window class exists (one per process).
    private static int backgroundClassRegistered;

    // Rooted so the function pointer handed to RegisterClassW stays valid.
    private static readonly WndProcDef PlaceholderWndProcHandler = DefWindowProcW;

    /// <summary>
    /// Registers the placeholder window class once: DefWindowProc + a solid
    /// brush in the app's BackgroundPrimaryBrush so the un-embedded area blends
    /// into the page instead of painting white.
    /// </summary>
    private static void EnsureBackgroundClass()
    {
        if (Interlocked.Exchange(ref backgroundClassRegistered, 1) == 1)
        {
            return;
        }

        var color = 0x00101010u; // #FF101010 fallback (previous host border)
        if (Application.Current?.TryFindResource("BackgroundPrimaryBrush")
            is System.Windows.Media.SolidColorBrush themeBrush)
        {
            var c = themeBrush.Color; // COLORREF is 0x00BBGGRR
            color = (uint)(c.R | (c.G << 8) | (c.B << 16));
        }

        var classDef = new WNDCLASSW
        {
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(PlaceholderWndProcHandler),
            hInstance = GetModuleHandleW(null),
            hbrBackground = CreateSolidBrush(color),
            lpszClassName = BackgroundClassName,
        };
        _ = RegisterClassW(ref classDef);
    }

    [DllImport("user32.dll", EntryPoint = "RegisterClassW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassW(ref WNDCLASSW wndClass);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint colorRef); // COLORREF 0x00BBGGRR

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? moduleName);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSW
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
    }

    private delegate IntPtr WndProcDef(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        disposed = true;
        // Park BEFORE destroying the child — the OBS window must not dangle
        // while this host tears down; parking minimizes it (owner cleared) so
        // it survives teardown reachable from the taskbar.
        UnhookSync();
        ParkIfEmbedded(service);
        ResetSyncCache();
        if (childHwnd != IntPtr.Zero)
        {
            _ = DestroyWindow(childHwnd);
            childHwnd = IntPtr.Zero;
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        // Size changes while active are covered by LayoutUpdated (a size change
        // is a layout pass); this is only the embed retry path — every size
        // change is a retry chance (the embed may have been requested before
        // the host was sized or OBS ready).
        if (service is null || IsActive)
        {
            return;
        }

        EmbedBestEffort();
    }

    /// <summary>Converts WPF DIPs to this control's physical pixel size.</summary>
    private (int Width, int Height) ToPhysical(double widthDips, double heightDips)
    {
        var source = PresentationSource.FromVisual(this);
        var matrix = source?.CompositionTarget?.TransformToDevice ?? System.Windows.Media.Matrix.Identity;
        return ((int)Math.Ceiling(widthDips * matrix.M11), (int)Math.Ceiling(heightDips * matrix.M22));
    }

    // ---------------------------------------------------------------------
    // Embed
    // ---------------------------------------------------------------------

    private void EmbedBestEffort()
    {
        // PointToScreen and ToPhysical are UI-thread-only, but StatusChanged
        // fires on threadpool threads — marshal the whole attempt. The embed
        // itself is fire-and-forget async: its retry waits never block the
        // dispatcher (EmbedIntoAsync awaits the inter-attempt delay off-thread).
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(EmbedBestEffort);
            return;
        }

        _ = TryEmbedAsync();
    }

    private async Task TryEmbedAsync()
    {
        ObsWindowHostService? current = service;
        // #93: visibility is part of the settled-layout precondition, not just
        // size. A tab switch flips the flags (panel collapses) BEFORE any
        // layout pass, so ActualWidth/ActualHeight are still the stale
        // pre-collapse values > 1 while IsVisible already reports the
        // collapse — checking size alone let the Parked branch below restore
        // OBS over the collapsing tab from inside Park()'s synchronous
        // StatusChanged delivery.
        if (current is null || disposed || childHwnd == IntPtr.Zero || !IsVisible || ActualWidth <= 1 || ActualHeight <= 1)
        {
            return;
        }

        if (current.IsDetachedByUser)
        {
            // The user detached OBS to its own window — automatic embeds stay
            // off until they press "Put back into Vyral".
            SetIsActive(false);
            return;
        }

        if (Interlocked.CompareExchange(ref embedding, 1, 0) != 0)
        {
            return;
        }

        try
        {
            IntPtr owner = ResolveOwnerHwnd();
            if (owner == IntPtr.Zero)
            {
                return;
            }

            var (x, y, width, height) = GetEmbedRect();
            if (width <= 0 || height <= 0)
            {
                return;
            }

            ObsHostStatus status = current.GetStatus();
            switch (status.State)
            {
                case ObsHostState.ReadyToEmbed:
                case ObsHostState.Embedded:
                    await current.EmbedIntoAsync(owner, x, y, width, height).ConfigureAwait(true);
                    if (IsStillAttached(current))
                    {
                        OnEmbedSucceeded(current, x, y, width, height);
                    }
                    else
                    {
                        // Detached/destroyed while the embed was in flight —
                        // park the now-embedded window instead of activating a
                        // host that is no longer on screen.
                        ParkIfEmbedded(current);
                    }

                    break;

                case ObsHostState.Parked:
                    // Never restore into a collapsing/hidden host (#93): this
                    // branch is reached synchronously from Park()'s own
                    // StatusChanged raise on tab leave, with the panel already
                    // collapsed but layout (and ActualWidth) not yet settled.
                    // The re-shown tab retries via EmbedRequested /
                    // IsVisibleChanged once the host is visible again.
                    if (!IsVisible || ActualWidth <= 1 || ActualHeight <= 1)
                    {
                        break;
                    }

                    // RestoreIntoAsync = undo the minimize, then re-own, re-strip
                    // the chrome and position over the embed rect.
                    await current.RestoreIntoAsync(owner, x, y, width, height).ConfigureAwait(true);
                    if (IsStillAttached(current))
                    {
                        OnEmbedSucceeded(current, x, y, width, height);
                        // The rect measured above predates WPF's re-layout of the
                        // re-shown tab (ActualHeight can still be the stale
                        // pre-collapse value) — the throttle cache must not
                        // swallow the first sync after the restore.
                        ResetSyncCache();
                    }
                    else
                    {
                        ParkIfEmbedded(current);
                    }

                    break;

                default:
                    // NotInstalled/Launching/WaitingForWindow/ObsExited/Failed —
                    // finish the embed when the service reaches ReadyToEmbed.
                    SetIsActive(false);
                    if (!statusSubscribed)
                    {
                        current.StatusChanged += OnStatusChanged;
                        statusSubscribed = true;
                    }

                    break;
            }
        }
        catch (Exception)
        {
            // Retried on the next StatusChanged or size change.
            SetIsActive(false);
        }
        finally
        {
            Interlocked.Exchange(ref embedding, 0);
        }
    }

    private bool IsStillAttached(ObsWindowHostService current) =>
        !disposed && ReferenceEquals(service, current);

    /// <summary>The owner for the OBS window: Vyral's TOP-LEVEL window handle.</summary>
    private IntPtr ResolveOwnerHwnd()
    {
        Window? window = Window.GetWindow(this);
        if (window is not null)
        {
            IntPtr handle = new WindowInteropHelper(window).Handle;
            if (handle != IntPtr.Zero)
            {
                return handle;
            }
        }

        // Before the Window's source exists — the root HWND of the child still
        // IS Vyral's top-level window.
        return childHwnd != IntPtr.Zero ? GetAncestor(childHwnd, GaRoot) : IntPtr.Zero;
    }

    /// <summary>
    /// The control's area in SCREEN physical pixels — where OBS must sit,
    /// clamped into the owner (Vyral) window rect. WPF does not clip children
    /// and a restore can run before WPF re-lays-out the re-shown tab, so the
    /// raw measurement can be oversized; clamping here (against the same
    /// GetWindowRect basis the service enforces) keeps the requested rect
    /// contained even before the service-side clamp runs.
    /// </summary>
    private (int X, int Y, int Width, int Height) GetEmbedRect()
    {
        var tl = PointToScreen(new Point(0, 0)); // physical px already (integral values, double-typed)
        var px = ToPhysical(ActualWidth, ActualHeight);

        int x = (int)tl.X;
        int y = (int)tl.Y;
        int width = px.Width;
        int height = px.Height;

        if (TryGetOwnerWindowRect(out RECT owner))
        {
            x = Math.Max(x, owner.Left);
            y = Math.Max(y, owner.Top);
            width = Math.Max(1, Math.Min(x + width, owner.Right) - x);
            height = Math.Max(1, Math.Min(y + height, owner.Bottom) - y);
        }

        return (x, y, width, height);
    }

    /// <summary>
    /// The owner (Vyral) window's SCREEN rect in physical pixels — the hard
    /// containment ceiling for the embed rect, matching the service-side clamp
    /// (GetWindowRect includes the chrome that GetClientRect lacks, so both
    /// sides agree on the same bounds). Falls back to the work area (same
    /// DIPs→physical conversion as the rect) before the window handle exists;
    /// false only when neither is known.
    /// </summary>
    private bool TryGetOwnerWindowRect(out RECT rect)
    {
        IntPtr owner = ResolveOwnerHwnd();
        if (owner != IntPtr.Zero && GetWindowRect(owner, out rect)
            && rect.Right - rect.Left > 0 && rect.Bottom - rect.Top > 0)
        {
            return true;
        }

        // Pre-window fallback — same DIPs→physical conversion as the rect.
        rect = default;
        var work = ToPhysical(SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height);
        if (work.Width > 0 && work.Height > 0)
        {
            rect = new RECT { Left = 0, Top = 0, Right = work.Width, Bottom = work.Height };
            return true;
        }

        return false;
    }

    private void OnEmbedSucceeded(ObsWindowHostService current, int x, int y, int width, int height)
    {
        // A Park from another thread may have landed after EmbedIntoAsync's
        // own post-delivery revalidation (#67): its Parked delivery would
        // then reach this host only to find it already active and
        // unsubscribed. Re-check the live state at activation — when the
        // service is no longer Embedded (Parked/detached/exited), stay
        // inactive and unhooked instead of syncing over the parked window.
        if (current.GetStatus().State != ObsHostState.Embedded)
        {
            SetIsActive(false);
            return;
        }

        // EmbedIntoAsync already placed the window at this rect — seed the throttle
        // cache so the first layout pass does not redundantly MoveWindow.
        lastSyncX = x;
        lastSyncY = y;
        lastSyncWidth = width;
        lastSyncHeight = height;
        SchedulePostEmbedResyncs();
        HookSync();
        SetIsActive(true);
        UnsubscribeStatus(current);
    }

    /// <summary>
    /// Re-syncs once WPF has re-laid-out the (re-shown) tab and again when the
    /// dispatcher idles. The rect measured DURING an embed/restore can predate
    /// that layout — ActualHeight then still reflects the stale/pre-collapse
    /// arrangement and OBS is placed right but sized wrong. Each deferred sync
    /// re-reads the settled rect and pushes only what changed, so a wrong
    /// embed size self-corrects within a frame of the state change.
    /// </summary>
    private void SchedulePostEmbedResyncs()
    {
        _ = Dispatcher.BeginInvoke(SyncObsWindow, DispatcherPriority.Loaded);
        _ = Dispatcher.BeginInvoke(SyncObsWindow, DispatcherPriority.ApplicationIdle);
    }

    /// <summary>Forgets the last pushed rect — the next sync always pushes.</summary>
    private void ResetSyncCache()
    {
        lastSyncX = -1;
        lastSyncY = -1;
        lastSyncWidth = -1;
        lastSyncHeight = -1;
    }

    // ---------------------------------------------------------------------
    // Position sync
    // ---------------------------------------------------------------------

    private void HookSync()
    {
        if (!layoutSubscribed)
        {
            LayoutUpdated += OnLayoutUpdated;
            layoutSubscribed = true;
        }

        Window? window = Window.GetWindow(this);
        if (window is not null && !ReferenceEquals(window, hookedWindow))
        {
            if (hookedWindow is not null)
            {
                hookedWindow.LocationChanged -= OnWindowLocationChanged;
            }

            hookedWindow = window;
            window.LocationChanged += OnWindowLocationChanged;
        }
    }

    private void UnhookSync()
    {
        if (layoutSubscribed)
        {
            LayoutUpdated -= OnLayoutUpdated;
            layoutSubscribed = false;
        }

        if (hookedWindow is not null)
        {
            hookedWindow.LocationChanged -= OnWindowLocationChanged;
            hookedWindow = null;
        }
    }

    private void OnLayoutUpdated(object? sender, EventArgs e) => SyncObsWindow();

    private void OnWindowLocationChanged(object? sender, EventArgs e) => SyncObsWindow();

    /// <summary>
    /// Keeps the owned OBS window exactly over this control's area. Runs on
    /// every layout pass and on window moves — throttled to no-op when
    /// position AND size are unchanged.
    /// </summary>
    private void SyncObsWindow()
    {
        ObsWindowHostService? current = service;
        // !IsVisible alongside the size check (#93): never chase layout with
        // MoveTo/ResizeTo while the host's tab is collapsed (stale size, Park
        // in flight) — the service no-ops unless Embedded, but the host must
        // not be the thing keeping a parked window positioned.
        if (current is null || !IsActive || disposed || !IsVisible || ActualWidth <= 1)
        {
            return;
        }

        try
        {
            var (x, y, width, height) = GetEmbedRect();
            if (x == lastSyncX && y == lastSyncY && width == lastSyncWidth && height == lastSyncHeight)
            {
                return;
            }

            current.ResizeTo(width, height);
            current.MoveTo(x, y);
            lastSyncX = x;
            lastSyncY = y;
            lastSyncWidth = width;
            lastSyncHeight = height;
        }
        catch (Exception)
        {
            // A wedged host state must never fault the UI thread; the next
            // layout pass or window move retries.
        }
    }

    // ---------------------------------------------------------------------
    // Status + teardown
    // ---------------------------------------------------------------------

    private void OnStatusChanged(ObsHostStatus status) => EmbedBestEffort();

    private static void ParkIfEmbedded(ObsWindowHostService? current)
    {
        if (current is null)
        {
            return;
        }

        try
        {
            // Only an embedded window needs parking — Park would otherwise log
            // a spurious "nothing to park" warning on every teardown. An
            // in-flight restore also parks: its state is still Parked, so the
            // Embedded check alone would let it finish and show OBS over a
            // detached/destroyed host; Park supersedes it via the generation.
            if (current.IsRestoreInFlight
                || current.GetStatus().State == ObsHostState.Embedded)
            {
                current.Park();
            }
        }
        catch (Exception)
        {
            // Teardown path — a wedged host must never fault the UI thread.
        }
    }

    private void UnsubscribeStatus(ObsWindowHostService? from)
    {
        if (from is null || !statusSubscribed)
        {
            return;
        }

        from.StatusChanged -= OnStatusChanged;
        statusSubscribed = false;
    }

    private void SetIsActive(bool value)
    {
        // StatusChanged fires on threadpool threads; the DP write needs the
        // dispatcher (the service calls themselves marshal nothing).
        if (Dispatcher.CheckAccess())
        {
            SetValue(IsActiveProperty, value);
        }
        else
        {
            _ = Dispatcher.BeginInvoke(() => SetValue(IsActiveProperty, value));
        }
    }

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint exStyle,
        string className,
        string? windowName,
        uint style,
        int x, int y, int width, int height,
        IntPtr hwndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", EntryPoint = "DestroyWindow", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
}
