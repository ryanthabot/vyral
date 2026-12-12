using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using VyralBot.Integrations.Obs.Engine;
using VyralBot.Integrations.Obs.Hosting;
using VyralBot.UI.Controls;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression probes for issue #93 (OBS Park not sticky):
/// A. The 1 Hz embed-health tick (<c>CheckEmbedHealthAsync</c>) snapshots the
///    Embedded state WITHOUT the embed generation, SwShows the window outside
///    the lock and then calls the PUBLIC EmbedIntoAsync, which captures the
///    generation FRESH after Park()'s bump. A Park landing mid-tick is
///    therefore laundered: OBS is re-embedded over the hidden tab. (The
///    restore path was fixed against exactly this in #62; the health path
///    bypasses it.)
/// B. Tab-switch: SelectTab flips the tab flags (no layout pass yet, so
///    ActualWidth is still stale &gt; 1), ParkHostWindow parks, Park() raises
///    Parked SYNCHRONOUSLY, and the still-subscribed embed host — which only
///    checks ActualWidth, never IsVisible — takes its Parked branch and calls
///    RestoreIntoAsync, re-embedding OBS over the collapsing tab from inside
///    the Park call stack.
/// </summary>
public class ObsParkStickyRegressionTests
{
    private static readonly IntPtr DeadHwnd = new(0x0012_3456);

    // ---------------------------------------------------------------------
    // Helpers (same private-field seeding pattern as ObsEmbedLifecycleLeakTests)
    // ---------------------------------------------------------------------

    private static ObsWindowHostService NewService(out string root)
    {
        root = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "vyralbot-obs-parksticky-" + Guid.NewGuid().ToString("N"))).FullName;
        return new ObsWindowHostService(
            new ObsInstallLocator(root),
            hostMutexName: $@"Local\VyralBot.ObsWindowHost.Test.{Guid.NewGuid():N}");
    }

    private static void DeleteRoot(string root)
    {
        try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
    }

    private static void SetPrivateField(object target, string fieldName, object? value)
    {
        FieldInfo field = target.GetType().GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Field '{fieldName}' not found on {target.GetType().Name}");
        field.SetValue(target, value);
    }

    private static object? GetPrivateField(object target, string fieldName)
    {
        FieldInfo field = target.GetType().GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Field '{fieldName}' not found on {target.GetType().Name}");
        return field.GetValue(target);
    }

    private static long GetGeneration(ObsWindowHostService service) =>
        (long)GetPrivateField(service, "embedGeneration")!;

    private static IntPtr GetWindowParent(IntPtr hwnd) =>
        GetWindowLongPtrW(hwnd, new IntPtr(-8)); // GWLP_HWNDPARENT

    // ---------------------------------------------------------------------
    // Bug A1: Park lands mid health-tick (during its SwShow) — the tick must
    // stand down and stay parked instead of laundering the generation through
    // a fresh public EmbedIntoAsync call.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task ParkDuringHealthTick_StaysParked()
    {
        var service = NewService(out string root);
        FakeWindows? windows = null;
        try
        {
            windows = FakeWindows.Create(obsVisible: false);
            Assert.True(IsWindow(windows.ObsHwnd), $"precondition: fake OBS window must be a real window (creation error: {windows.CreationError})");
            Assert.True(IsWindow(windows.OwnerHwnd), $"precondition: fake owner window must be a real window (creation error: {windows.CreationError})");
            Assert.False(DeadHwnd == windows.ObsHwnd);

            // Embedded snapshot the health tick acts on — but the window is
            // currently hidden and unowned, so the tick takes its self-heal
            // branch (SwShow, then re-embed).
            SetPrivateField(service, "obsHwnd", windows.ObsHwnd);
            SetPrivateField(service, "ownerHwnd", windows.OwnerHwnd);
            SetPrivateField(service, "processId", Environment.ProcessId);
            SetPrivateField(service, "state", ObsHostState.Embedded);
            SetPrivateField(service, "lastEmbedX", 100);
            SetPrivateField(service, "lastEmbedY", 100);
            SetPrivateField(service, "lastEmbedWidth", 800);
            SetPrivateField(service, "lastEmbedHeight", 600);
            Assert.Equal(IntPtr.Zero, GetWindowParent(windows.ObsHwnd));

            long generationBefore = GetGeneration(service);

            // The user switches tabs (Park) exactly while the tick is inside
            // its SwShow — the deterministic mid-tick point: the tick has
            // already snapshotted Embedded, the Park has not yet happened.
            int parkStarted = 0;
            windows.OnObsShowWindow = () =>
            {
                if (Interlocked.Exchange(ref parkStarted, 1) == 0)
                {
                    service.Park();
                }
            };

            MethodInfo health = typeof(ObsWindowHostService).GetMethod(
                "CheckEmbedHealthAsync", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException("CheckEmbedHealthAsync not found");
            var tick = (Task)health.Invoke(service, new object[] { CancellationToken.None })!;
            await tick.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.True(
                parkStarted == 1,
                $"precondition: the SwShow-triggered Park must have fired during the health tick (parkStarted={parkStarted})");
            Assert.True(
                GetGeneration(service) > generationBefore,
                "precondition: Park must have bumped the embed generation");

            // THE BUG: the tick goes on to SwShow + public EmbedIntoAsync,
            // which captures the post-Park generation fresh and happily
            // re-embeds — OBS resurrects over the hidden tab.
            Assert.Equal(
                ObsHostState.Parked, service.GetStatus().State);
            Assert.Equal(
                IntPtr.Zero, GetWindowParent(windows.ObsHwnd));
        }
        finally
        {
            windows?.Dispose();
            service.Dispose();
            DeleteRoot(root);
        }
    }

    // ---------------------------------------------------------------------
    // Bug A2 (the laundering mechanism at the core): a plain public
    // EmbedIntoAsync call against a Parked host must not embed. The embed
    // core's checks (generation / detached / handle) have no state
    // precondition, so the health tick's late call succeeds.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task EmbedIntoAsync_FromParked_DoesNotEmbed()
    {
        var service = NewService(out string root);
        FakeWindows? windows = null;
        try
        {
            windows = FakeWindows.Create(obsVisible: true);
            Assert.True(IsWindow(windows.ObsHwnd), $"precondition: fake OBS window must be a real window (creation error: {windows.CreationError})");
            Assert.True(IsWindow(windows.OwnerHwnd), $"precondition: fake owner window must be a real window (creation error: {windows.CreationError})");

            SetPrivateField(service, "obsHwnd", windows.ObsHwnd);
            SetPrivateField(service, "ownerHwnd", IntPtr.Zero);
            SetPrivateField(service, "processId", Environment.ProcessId);
            SetPrivateField(service, "state", ObsHostState.Parked);

            Exception? caught = null;
            try
            {
                await service.EmbedIntoAsync(windows.OwnerHwnd, 100, 100, 800, 600)
                    .WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (Exception ex)
            {
                caught = ex;
            }

            // THE BUG: the call completes cleanly and leaves the parked
            // window Embedded (owned, over the hidden tab).
            Assert.True(
                caught is InvalidOperationException or OperationCanceledException,
                $"EmbedIntoAsync from Parked must be refused (InvalidOperation/OperationCanceled) — " +
                $"it {(caught is null ? $"completed and left state={service.GetStatus().State}, owner=0x{GetWindowParent(windows.ObsHwnd):X}" : $"threw {caught.GetType().Name}: {caught.Message}")}");
            Assert.Equal(ObsHostState.Parked, service.GetStatus().State);
            Assert.Equal(IntPtr.Zero, GetWindowParent(windows.ObsHwnd));
        }
        finally
        {
            windows?.Dispose();
            service.Dispose();
            DeleteRoot(root);
        }
    }

    // ---------------------------------------------------------------------
    // Bug B: tab-switch. The host is still subscribed to StatusChanged (embed
    // pending), the tab panel collapses (flags flipped, no layout pass —
    // ActualWidth stale), and Park() for the ReadyToEmbed window raises Parked
    // synchronously. The host's Parked branch must not restore into the
    // collapsing host.
    // ---------------------------------------------------------------------

    [Fact]
    public void ParkRaisedDuringTabCollapse_RestoreIntoCollapsingHost_StaysParked()
    {
        InvokeOnSta(() =>
        {
            var service = NewService(out string root);
            FakeWindows? windows = null;
            Window? window = null;
            ObsWindowEmbedHost? host = null;
            try
            {
                windows = FakeWindows.Create(obsVisible: true);
                Assert.True(IsWindow(windows.ObsHwnd), $"precondition: fake OBS window must be a real window (creation error: {windows.CreationError})");

                // OBS still launching: the host's first embed attempt takes
                // the default branch and SUBSCRIBES to StatusChanged.
                SetPrivateField(service, "obsHwnd", windows.ObsHwnd);
                SetPrivateField(service, "ownerHwnd", IntPtr.Zero);
                SetPrivateField(service, "processId", Environment.ProcessId);
                SetPrivateField(service, "state", ObsHostState.WaitingForWindow);

                host = new ObsWindowEmbedHost { Width = 800, Height = 600 };
                var panel = new Border { Child = host };
                window = new Window { Width = 1280, Height = 800, Content = panel };
                window.Show();
                PumpUntil(() => host.IsLoaded && host.ActualWidth > 1, "host to load and size");
                Assert.NotEqual(IntPtr.Zero, GetPrivateField(host, "childHwnd"));

                host.Attach(service);
                Assert.True(
                    (bool)GetPrivateField(host, "statusSubscribed")!,
                    "precondition: host must be subscribed to StatusChanged (embed pending)");

                // OBS's window appears (ReadyToEmbed) but the host has not
                // processed it yet — in production the StatusChanged marshal
                // to the dispatcher is still queued when the user switches
                // tabs.
                SetPrivateField(service, "state", ObsHostState.ReadyToEmbed);

                // Tab switch, part 1: flags flip -> panel collapses. NO
                // layout pass runs, so ActualWidth is the stale pre-collapse
                // value — but IsVisible must already report the collapse.
                panel.Visibility = Visibility.Collapsed;
                double staleWidth = host.ActualWidth;
                bool collapsedVisible = host.IsVisible;

                // Tab switch, part 2: ParkHostWindow parks the ReadyToEmbed
                // window; Park() raises Parked SYNCHRONOUSLY to the still-
                // subscribed host handler, inside this very call stack.
                service.Park();

                // Flush any queued embed attempt (in production the restore
                // continues async on the dispatcher).
                PumpUntil(() => (int)GetPrivateField(host, "embedding")! == 0, "embed attempt to settle", 5000);

                Assert.False(
                    collapsedVisible,
                    $"precondition: collapsed host must report IsVisible=false synchronously " +
                    $"(ActualWidth at collapse={staleWidth}, IsVisible={collapsedVisible}) — " +
                    "if IsVisible lags the collapse, the fix must walk the ancestor Visibility chain instead");
                Assert.True(
                    staleWidth > 1,
                    $"precondition: ActualWidth must be stale (>1) at collapse time, was {staleWidth} — " +
                    "without the stale width the old ActualWidth<=1 guard would have masked the bug");

                // THE BUG: the Parked notification re-enters the host, which
                // (ActualWidth stale, no visibility check) calls
                // RestoreIntoAsync — OBS is re-embedded over the hidden tab.
                Assert.Equal(
                    ObsHostState.Parked, service.GetStatus().State);
                Assert.False(
                    host.IsActive,
                    "host must not activate over a parked window after a tab-switch Park");
            }
            finally
            {
                try { window?.Close(); } catch { /* best effort */ }
                windows?.Dispose();
                service.Dispose();
                DeleteRoot(root);
            }
        });
    }

    // ---------------------------------------------------------------------
    // STA plumbing (Window/HwndHost need a dispatcher thread)
    // ---------------------------------------------------------------------

    private static void InvokeOnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(30000), "STA work timed out");
        if (error != null)
        {
            throw error;
        }
    }

    private static void PumpUntil(Func<bool> condition, string what, int timeoutMs = 10000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.ElapsedMilliseconds < timeoutMs, $"timed out waiting for {what}");
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(
                DispatcherPriority.Background, () => { frame.Continue = false; });
            Dispatcher.PushFrame(frame);
        }
    }

    // ---------------------------------------------------------------------
    // Fake top-level windows on the CALLING thread (see
    // ObsEmbedLifecycleLeakTests.FakeWindows for the rationale). Extended
    // with a WM_SHOWWINDOW hook: ShowWindow(SW_SHOW) delivers it
    // synchronously, which is the deterministic mid-health-tick Park point.
    // ---------------------------------------------------------------------

    private sealed class FakeWindows : IDisposable
    {
        private const uint WsVisible = 0x1000_0000;
        private const uint WsOverlappedWindow = 0x00CF_0000;
        private const uint WmPaint = 0x000F;
        private const uint WmShowWindow = 0x0018;

        private static int classRegistered;
        private static readonly WndProcDelegate Proc = FakeWindows.WndProc;

        public IntPtr OwnerHwnd { get; private set; }
        public IntPtr ObsHwnd { get; private set; }
        public string? CreationError { get; private set; }

        private static FakeWindows? current;

        public Action? OnObsShowWindow { get; set; }

        public static FakeWindows Create(bool obsVisible)
        {
            var windows = new FakeWindows();
            current = windows;
            try
            {
                _ = PeekMessage(out _, IntPtr.Zero, 0, 0, 0x0001 /* PM_NOREMOVE */);

                EnsureClass();

                IntPtr hInstance = GetModuleHandleW(null);
                windows.OwnerHwnd = CreateWindowExW(
                    0, ClassName, "fake owner", WsOverlappedWindow | WsVisible,
                    0, 0, 1600, 900, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
                windows.ObsHwnd = CreateWindowExW(
                    0, ClassName, "fake obs", WsOverlappedWindow | (obsVisible ? WsVisible : 0),
                    100, 100, 800, 600, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);

                if (windows.OwnerHwnd == IntPtr.Zero || windows.ObsHwnd == IntPtr.Zero)
                {
                    windows.CreationError = $"CreateWindowExW failed, win32 error {Marshal.GetLastWin32Error()}";
                }
            }
            catch (Exception ex)
            {
                windows.CreationError = ex.ToString();
            }

            return windows;
        }

        private const string ClassName = "VyralBotTestFakeObsWindow93";

        private static void EnsureClass()
        {
            if (Interlocked.Exchange(ref classRegistered, 1) == 1)
            {
                return;
            }

            var wc = new WNDCLASSW
            {
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(Proc),
                hInstance = GetModuleHandleW(null),
                hbrBackground = (IntPtr)(5 + 1), // COLOR_WINDOW + 1
                lpszClassName = ClassName,
            };
            _ = RegisterClassW(ref wc);
        }

        private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == WmShowWindow
                && current is not null
                && hwnd == current.ObsHwnd
                && current.OnObsShowWindow is { } handler)
            {
                try
                {
                    handler();
                }
                catch
                {
                    // A show-time fault must not wedge the fake window.
                }
            }

            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        public void Dispose()
        {
            try
            {
                OnObsShowWindow = null;
                if (ObsHwnd != IntPtr.Zero)
                {
                    _ = DestroyWindow(ObsHwnd);
                    ObsHwnd = IntPtr.Zero;
                }

                if (OwnerHwnd != IntPtr.Zero)
                {
                    _ = DestroyWindow(OwnerHwnd);
                    OwnerHwnd = IntPtr.Zero;
                }
            }
            catch
            {
                // Best-effort teardown.
            }
        }

        private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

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

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public POINT pt;
            public uint lPrivate;
        }

        [DllImport("user32.dll", EntryPoint = "RegisterClassW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassW(ref WNDCLASSW wc);

        [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
        private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowExW(
            uint exStyle, string className, string windowName, uint style,
            int x, int y, int width, int height,
            IntPtr hwndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string? moduleName);

        [DllImport("user32.dll", EntryPoint = "PeekMessageW", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint removeMsg);

        [DllImport("user32.dll", EntryPoint = "DestroyWindow", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyWindow(IntPtr hwnd);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, IntPtr nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hwnd);
}
