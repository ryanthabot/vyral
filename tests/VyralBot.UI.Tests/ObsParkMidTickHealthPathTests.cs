using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using VyralBot.Integrations.Obs.Engine;
using VyralBot.Integrations.Obs.Hosting;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression probes for issue #128 (follow-up to #93/#109): in the HEALTHY
/// path of the 1 Hz tick (<c>CheckEmbedHealthAsync</c>), a Park landing
/// after the generation revalidation but before the Win32 calls still moves
/// / clips the minimized (parked) window:
///  - <c>SelfHealRectIfDrifted</c> revalidates under <c>stateLock</c>, then
///    releases it and only then calls <c>MoveWindow</c>/<c>RedrawWindow</c>.
///  - <c>EnsureContained</c> (called immediately after) receives NO
///    generation at all and applies its clip region outside the lock.
/// The embed core holds <c>stateLock</c> across its Win32 surgery so a Park
/// cannot interleave between check and call; the healthy path did not.
///
/// Staging follows the established pattern of ObsParkStickyRegressionTests /
/// ObsEmbedLifecycleLeakTests: fake windows live on the calling thread, the
/// tick is invoked on that thread, and Park() is fired re-entrantly from
/// inside the fake window's synchronous notification (WM_WINDOWPOSCHANGING
/// during MoveWindow / WM_PAINT during the heal's RedrawWindow) — the
/// deterministic mid-tick points production Park (UI thread) can hit
/// between the tick's check and its Win32 calls.
/// </summary>
public class ObsParkMidTickHealthPathTests
{
    private static readonly IntPtr GwlpHwndParent = new(-8);

    // ---------------------------------------------------------------------
    // Helpers (same private-field seeding pattern as ObsParkStickyRegressionTests)
    // ---------------------------------------------------------------------

    private static ObsWindowHostService NewService(out string root)
    {
        root = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "vyralbot-obs-parkmidtick-" + Guid.NewGuid().ToString("N"))).FullName;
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

    private static string RectOf(IntPtr hwnd) =>
        GetWindowRect(hwnd, out RECT r) ? $"({r.Left},{r.Top}) {r.Right - r.Left}x{r.Bottom - r.Top}" : "GetWindowRect failed";

    private static int WindowRegionKind(IntPtr hwnd)
    {
        // GetWindowRgn: ERROR=0, NULLREGION=1, SIMPLEREGION=2, COMPLEXREGION=3.
        // A fresh HRGN buffer is needed per call; the region is ours to delete.
        IntPtr hrgn = CreateRectRgn(0, 0, 1, 1);
        try
        {
            return GetWindowRgn(hwnd, hrgn);
        }
        finally
        {
            _ = DeleteObject(hrgn);
        }
    }

    private static void SeedEmbedded(ObsWindowHostService service, FakeWindows windows,
        int x, int y, int w, int h)
    {
        SetPrivateField(service, "obsHwnd", windows.ObsHwnd);
        SetPrivateField(service, "ownerHwnd", windows.OwnerHwnd);
        SetPrivateField(service, "processId", Environment.ProcessId);
        SetPrivateField(service, "state", ObsHostState.Embedded);
        SetPrivateField(service, "lastEmbedX", x);
        SetPrivateField(service, "lastEmbedY", y);
        SetPrivateField(service, "lastEmbedWidth", w);
        SetPrivateField(service, "lastEmbedHeight", h);
        // Healthy path precondition: owned by the owner window and visible.
        _ = SetWindowLongPtrW(windows.ObsHwnd, GwlpHwndParent, windows.OwnerHwnd);
        Assert.Equal(windows.OwnerHwnd, GetWindowLongPtrW(windows.ObsHwnd, GwlpHwndParent));
        Assert.True(IsWindowVisible(windows.ObsHwnd), "precondition: fake OBS window must be visible (healthy path)");
    }

    private static async Task RunHealthTick(ObsWindowHostService service)
    {
        MethodInfo health = typeof(ObsWindowHostService).GetMethod(
            "CheckEmbedHealthAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("CheckEmbedHealthAsync not found");
        var tick = (Task)health.Invoke(service, new object[] { CancellationToken.None })!;
        await tick.WaitAsync(TimeSpan.FromSeconds(15));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    // ---------------------------------------------------------------------
    // #128 move straddle: Park fires from inside MoveWindow's synchronous
    // WM_WINDOWPOSCHANGING notification (the tick's generation check has
    // passed; the move has not been applied yet). After Park returns, the
    // tick must not issue further Win32 calls against the parked window
    // (no redraw paint, no containment clip), and the host stays Parked.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task ParkDuringHealthySelfHealMove_NoWin32CallsAfterPark()
    {
        var service = NewService(out string root);
        FakeWindows? windows = null;
        try
        {
            windows = FakeWindows.Create(obsX: 100, obsY: 100, obsW: 400, obsH: 300, ownerW: 1600, ownerH: 900);
            Assert.True(IsWindow(windows.ObsHwnd), $"precondition: fake OBS window must be a real window (creation error: {windows.CreationError})");
            Assert.True(IsWindow(windows.OwnerHwnd), $"precondition: fake owner window must be a real window (creation error: {windows.CreationError})");

            // Stored rect 800x600 vs live 400x300: the healthy tick self-heals
            // with MoveWindow + RedrawWindow.
            SeedEmbedded(service, windows, x: 100, y: 100, w: 800, h: 600);
            long generationBefore = (long)GetPrivateField(service, "embedGeneration")!;
            string liveRectBefore = RectOf(windows.ObsHwnd);

            int parkStarted = 0;
            windows.OnObsWindowPosChanging = () =>
            {
                if (Interlocked.Exchange(ref parkStarted, 1) == 0)
                {
                    service.Park();
                }
            };

            await RunHealthTick(service);

            Assert.True(parkStarted == 1,
                $"precondition: mid-MoveWindow Park must have fired (parkStarted={parkStarted}, state={service.GetStatus().State}, liveRect={RectOf(windows.ObsHwnd)})");
            Assert.True((long)GetPrivateField(service, "embedGeneration")! > generationBefore,
                "precondition: Park must have bumped the embed generation");

            string dump =
                $"paintsAfterPark={windows.PaintsAfterPark}, " +
                $"windowPosChangedAfterPark={windows.WindowPosChangedAfterPark}, " +
                $"liveRectBefore={liveRectBefore}, liveRectAfter={RectOf(windows.ObsHwnd)}, " +
                $"state={service.GetStatus().State}, iconic={IsIconic(windows.ObsHwnd)}, " +
                $"clippedToOwner={GetPrivateField(service, "clippedToOwner")}, " +
                $"windowRegionKind={WindowRegionKind(windows.ObsHwnd)}, " +
                $"ownerField=0x{((IntPtr)GetPrivateField(service, "ownerHwnd")!).ToInt64():X}";

            Assert.Equal(ObsHostState.Parked, service.GetStatus().State);
            Assert.True(IsIconic(windows.ObsHwnd), "parked window must stay minimized: " + dump);
            // The distinguishing assertion: RedrawWindow is issued by the tick
            // entirely AFTER Park returned (MoveWindow had already returned);
            // on the unfixed code it paints the parked window (count 1). The
            // in-flight MoveWindow's own completion notification is not
            // asserted: that call linearized before the Park.
            Assert.True(windows.PaintsAfterPark == 0, "tick must not redraw the parked window after Park: " + dump);
            Assert.False((bool)GetPrivateField(service, "clippedToOwner")!, "parked window must not be clip-tracked: " + dump);
            Assert.True(WindowRegionKind(windows.ObsHwnd) is 0 or 1, $"parked window must carry no clip region: {dump}");
        }
        finally
        {
            windows?.Dispose();
            service.Dispose();
            DeleteRoot(root);
        }
    }

    // ---------------------------------------------------------------------
    // #128 contain straddle: the fake OBS window REFUSES the contained size
    // (WM_WINDOWPOSCHANGING veto, like Qt's minimum-size refusal), so after
    // the refused self-heal move the window still spills past the owner and
    // EnsureContained clips it. Park fires on the first window-pos
    // notification after the heal's redraw paint — i.e. from inside
    // EnsureContained's own SetWindowRgn, after its owner/rect reads. On
    // the unfixed code the tick then commits stale clip-tracking fields
    // (clippedToOwner=true) over the Park that just cleared them.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task ParkDuringHealthySelfHealRedraw_DoesNotClipParkedWindow()
    {
        var service = NewService(out string root);
        FakeWindows? windows = null;
        try
        {
            // Owner 500x450; OBS window 800x600 at (100,100) spills past it.
            // Stored rect is the same oversized one; ClampToOwner intersects
            // it to (100,100) 400x350, which the fake window refuses.
            windows = FakeWindows.Create(obsX: 100, obsY: 100, obsW: 800, obsH: 600, ownerW: 500, ownerH: 450);
            Assert.True(IsWindow(windows.ObsHwnd), $"precondition: fake OBS window must be a real window (creation error: {windows.CreationError})");
            Assert.True(IsWindow(windows.OwnerHwnd), $"precondition: fake owner window must be a real window (creation error: {windows.CreationError})");

            SeedEmbedded(service, windows, x: 100, y: 100, w: 800, h: 600);
            windows.RefuseSizeChanges = true;
            long generationBefore = (long)GetPrivateField(service, "embedGeneration")!;
            string liveRectBefore = RectOf(windows.ObsHwnd);

            // Heal phase paints once (RedrawWindow after the refused move).
            // EnsureContained's SetWindowRgn runs AFTER that paint; park on
            // the first window-pos notification following it, which is
            // EnsureContained's own clip taking effect.
            int paintCount = 0;
            windows.OnObsPaint = () => { _ = Interlocked.Increment(ref paintCount); };

            int parkStarted = 0;
            windows.OnObsWindowPosChanged = () =>
            {
                if (Volatile.Read(ref paintCount) >= 1
                    && Interlocked.Exchange(ref parkStarted, 1) == 0)
                {
                    service.Park();
                }
            };

            await RunHealthTick(service);

            Assert.True(parkStarted == 1,
                $"precondition: post-heal-paint Park must have fired (parkStarted={parkStarted}, state={service.GetStatus().State}, liveRect={RectOf(windows.ObsHwnd)})");
            Assert.True((long)GetPrivateField(service, "embedGeneration")! > generationBefore,
                "precondition: Park must have bumped the embed generation");

            string dump =
                $"paintsAfterPark={windows.PaintsAfterPark}, paintCount={paintCount}, " +
                $"windowPosChangedAfterPark={windows.WindowPosChangedAfterPark}, " +
                $"liveRectBefore={liveRectBefore}, liveRectAfter={RectOf(windows.ObsHwnd)}, " +
                $"state={service.GetStatus().State}, iconic={IsIconic(windows.ObsHwnd)}, " +
                $"clippedToOwner={GetPrivateField(service, "clippedToOwner")}, " +
                $"windowRegionKind={WindowRegionKind(windows.ObsHwnd)}";

            Assert.Equal(ObsHostState.Parked, service.GetStatus().State);
            Assert.True(IsIconic(windows.ObsHwnd), "parked window must stay minimized: " + dump);
            Assert.False((bool)GetPrivateField(service, "clippedToOwner")!, "parked window must not be clip-tracked: " + dump);
            Assert.True(WindowRegionKind(windows.ObsHwnd) is 0 or 1, $"parked window must carry no clip region: {dump}");
        }
        finally
        {
            windows?.Dispose();
            service.Dispose();
            DeleteRoot(root);
        }
    }

    // ---------------------------------------------------------------------
    // #182 (follow-up to #175/#128): the non-health callers of
    // EnsureContained — ResizeTo/MoveTo (and the embed core tail) — pass NO
    // generation, leaving the same stale-clip/move window #128 closed on
    // the healthy tick. Park landing between ResizeTo's stateLock snapshot
    // and its MoveWindow/RedrawWindow, or between EnsureContained's reads
    // and its SetWindowRgn commit, must abort as Parked: no redraw paint,
    // no clip region, no stale clip-tracking fields on the parked window.
    // ---------------------------------------------------------------------

    [Fact]
    public void ParkDuringResizeToMove_NoRedrawOrClipAfterPark()
    {
        var service = NewService(out string root);
        FakeWindows? windows = null;
        try
        {
            windows = FakeWindows.Create(obsX: 100, obsY: 100, obsW: 400, obsH: 300, ownerW: 1600, ownerH: 900);
            Assert.True(IsWindow(windows.ObsHwnd), $"precondition: fake OBS window must be a real window (creation error: {windows.CreationError})");
            Assert.True(IsWindow(windows.OwnerHwnd), $"precondition: fake owner window must be a real window (creation error: {windows.CreationError})");

            SeedEmbedded(service, windows, x: 100, y: 100, w: 400, h: 300);
            long generationBefore = (long)GetPrivateField(service, "embedGeneration")!;

            int parkStarted = 0;
            windows.OnObsWindowPosChanging = () =>
            {
                if (Interlocked.Exchange(ref parkStarted, 1) == 0)
                {
                    service.Park();
                }
            };

            service.ResizeTo(800, 600);

            Assert.True(parkStarted == 1,
                $"precondition: mid-MoveWindow Park must have fired (parkStarted={parkStarted}, state={service.GetStatus().State})");
            Assert.True((long)GetPrivateField(service, "embedGeneration")! > generationBefore,
                "precondition: Park must have bumped the embed generation");

            string dump =
                $"paintsAfterPark={windows.PaintsAfterPark}, " +
                $"state={service.GetStatus().State}, iconic={IsIconic(windows.ObsHwnd)}, " +
                $"clippedToOwner={GetPrivateField(service, "clippedToOwner")}, " +
                $"windowRegionKind={WindowRegionKind(windows.ObsHwnd)}";

            Assert.Equal(ObsHostState.Parked, service.GetStatus().State);
            Assert.True(IsIconic(windows.ObsHwnd), "parked window must stay minimized: " + dump);
            // ResizeTo's RedrawWindow is issued entirely AFTER Park returned
            // (MoveWindow had already returned); on the unfixed code — no
            // generation captured, check released before MoveWindow — it
            // paints the parked window.
            Assert.True(windows.PaintsAfterPark == 0, "ResizeTo must not redraw the parked window after Park: " + dump);
            Assert.False((bool)GetPrivateField(service, "clippedToOwner")!, "parked window must not be clip-tracked: " + dump);
            Assert.True(WindowRegionKind(windows.ObsHwnd) is 0 or 1, $"parked window must carry no clip region: {dump}");
        }
        finally
        {
            windows?.Dispose();
            service.Dispose();
            DeleteRoot(root);
        }
    }

    [Fact]
    public void ParkDuringResizeEnsureClip_NoStaleClipFields()
    {
        var service = NewService(out string root);
        FakeWindows? windows = null;
        try
        {
            // Owner 500x450; OBS window 800x600 at (100,100) spills past it
            // and REFUSES the contained size, so ResizeTo's EnsureContained
            // clips it — the #128 contain straddle, driven through ResizeTo
            // (which passes no generation) instead of the health tick.
            windows = FakeWindows.Create(obsX: 100, obsY: 100, obsW: 800, obsH: 600, ownerW: 500, ownerH: 450);
            Assert.True(IsWindow(windows.ObsHwnd), $"precondition: fake OBS window must be a real window (creation error: {windows.CreationError})");
            Assert.True(IsWindow(windows.OwnerHwnd), $"precondition: fake owner window must be a real window (creation error: {windows.CreationError})");

            SeedEmbedded(service, windows, x: 100, y: 100, w: 800, h: 600);
            windows.RefuseSizeChanges = true;
            long generationBefore = (long)GetPrivateField(service, "embedGeneration")!;

            // ResizeTo phase paints once (RedrawWindow after the refused
            // move). EnsureContained's SetWindowRgn runs AFTER that paint;
            // park on the first window-pos notification following it, which
            // is EnsureContained's own clip taking effect.
            int paintCount = 0;
            windows.OnObsPaint = () => { _ = Interlocked.Increment(ref paintCount); };

            int parkStarted = 0;
            windows.OnObsWindowPosChanged = () =>
            {
                if (Volatile.Read(ref paintCount) >= 1
                    && Interlocked.Exchange(ref parkStarted, 1) == 0)
                {
                    service.Park();
                }
            };

            service.ResizeTo(400, 350);

            Assert.True(parkStarted == 1,
                $"precondition: mid-ensure Park must have fired (parkStarted={parkStarted}, state={service.GetStatus().State})");
            Assert.True((long)GetPrivateField(service, "embedGeneration")! > generationBefore,
                "precondition: Park must have bumped the embed generation");

            string dump =
                $"paintsAfterPark={windows.PaintsAfterPark}, paintCount={paintCount}, " +
                $"state={service.GetStatus().State}, iconic={IsIconic(windows.ObsHwnd)}, " +
                $"clippedToOwner={GetPrivateField(service, "clippedToOwner")}, " +
                $"windowRegionKind={WindowRegionKind(windows.ObsHwnd)}";

            Assert.Equal(ObsHostState.Parked, service.GetStatus().State);
            Assert.True(IsIconic(windows.ObsHwnd), "parked window must stay minimized: " + dump);
            // On the unfixed code EnsureContained receives no generation, so
            // after Park clears the clip fields mid-SetWindowRgn it commits
            // clippedToOwner=true over the Parked state and leaves the clip
            // region on the minimized window.
            Assert.False((bool)GetPrivateField(service, "clippedToOwner")!, "parked window must not be clip-tracked: " + dump);
            Assert.True(WindowRegionKind(windows.ObsHwnd) is 0 or 1, $"parked window must carry no clip region: {dump}");
        }
        finally
        {
            windows?.Dispose();
            service.Dispose();
            DeleteRoot(root);
        }
    }

    [Fact]
    public void ParkDuringMoveToMove_NoRedrawOrClipAfterPark()
    {
        var service = NewService(out string root);
        FakeWindows? windows = null;
        try
        {
            windows = FakeWindows.Create(obsX: 100, obsY: 100, obsW: 400, obsH: 300, ownerW: 1600, ownerH: 900);
            Assert.True(IsWindow(windows.ObsHwnd), $"precondition: fake OBS window must be a real window (creation error: {windows.CreationError})");
            Assert.True(IsWindow(windows.OwnerHwnd), $"precondition: fake owner window must be a real window (creation error: {windows.CreationError})");

            SeedEmbedded(service, windows, x: 100, y: 100, w: 400, h: 300);
            long generationBefore = (long)GetPrivateField(service, "embedGeneration")!;

            int parkStarted = 0;
            windows.OnObsWindowPosChanging = () =>
            {
                if (Interlocked.Exchange(ref parkStarted, 1) == 0)
                {
                    service.Park();
                }
            };

            service.MoveTo(200, 200);

            Assert.True(parkStarted == 1,
                $"precondition: mid-MoveWindow Park must have fired (parkStarted={parkStarted}, state={service.GetStatus().State})");
            Assert.True((long)GetPrivateField(service, "embedGeneration")! > generationBefore,
                "precondition: Park must have bumped the embed generation");

            string dump =
                $"paintsAfterPark={windows.PaintsAfterPark}, " +
                $"state={service.GetStatus().State}, iconic={IsIconic(windows.ObsHwnd)}, " +
                $"clippedToOwner={GetPrivateField(service, "clippedToOwner")}, " +
                $"windowRegionKind={WindowRegionKind(windows.ObsHwnd)}";

            Assert.Equal(ObsHostState.Parked, service.GetStatus().State);
            Assert.True(IsIconic(windows.ObsHwnd), "parked window must stay minimized: " + dump);
            Assert.True(windows.PaintsAfterPark == 0, "MoveTo must not redraw the parked window after Park: " + dump);
            Assert.False((bool)GetPrivateField(service, "clippedToOwner")!, "parked window must not be clip-tracked: " + dump);
            Assert.True(WindowRegionKind(windows.ObsHwnd) is 0 or 1, $"parked window must carry no clip region: {dump}");
        }
        finally
        {
            windows?.Dispose();
            service.Dispose();
            DeleteRoot(root);
        }
    }

    // ---------------------------------------------------------------------
    // Fake top-level windows on the CALLING thread (same pattern as
    // ObsParkStickyRegressionTests.FakeWindows), extended with:
    //  - WM_WINDOWPOSCHANGING hook (MoveWindow's pre-application notice),
    //  - WM_PAINT hook + after-Park message counters,
    //  - optional size-refusal in WM_WINDOWPOSCHANGING (Qt-style).
    // ---------------------------------------------------------------------

    private sealed class FakeWindows : IDisposable
    {
        private const uint WsVisible = 0x1000_0000;
        private const uint WsOverlappedWindow = 0x00CF_0000;
        private const uint WmPaint = 0x000F;
        private const uint WmWindowPosChanging = 0x0046;
        private const uint WmWindowPosChanged = 0x0047;

        private static int classRegistered;
        private static readonly WndProcDelegate Proc = FakeWindows.WndProc;
        private static FakeWindows? current;

        public IntPtr OwnerHwnd { get; private set; }
        public IntPtr ObsHwnd { get; private set; }
        public string? CreationError { get; private set; }

        public Action? OnObsWindowPosChanging { get; set; }
        public Action? OnObsWindowPosChanged { get; set; }
        public Action? OnObsPaint { get; set; }
        public bool RefuseSizeChanges { get; set; }

        public int PaintsAfterPark { get; private set; }
        public int WindowPosChangedAfterPark { get; private set; }
        private volatile bool parkActive;

        public static FakeWindows Create(int obsX, int obsY, int obsW, int obsH, int ownerW, int ownerH)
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
                    0, 0, ownerW, ownerH, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
                windows.ObsHwnd = CreateWindowExW(
                    0, ClassName, "fake obs", WsOverlappedWindow | WsVisible,
                    obsX, obsY, obsW, obsH, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);

                if (windows.OwnerHwnd == IntPtr.Zero || windows.ObsHwnd == IntPtr.Zero)
                {
                    windows.CreationError = $"CreateWindowExW failed (owner=0x{windows.OwnerHwnd.ToInt64():X}, obs=0x{windows.ObsHwnd.ToInt64():X}), win32 error {Marshal.GetLastWin32Error()}; {RegisterError}";
                }
            }
            catch (Exception ex)
            {
                windows.CreationError = ex.ToString();
            }

            return windows;
        }

        private const string ClassName = "VyralBotTestFakeObsWindow128";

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
                hBrBackground = (IntPtr)(5 + 1), // COLOR_WINDOW + 1
                lpszClassName = ClassName,
            };
            ushort atom = RegisterClassW(ref wc);
            RegisterError = atom == 0
                ? $"RegisterClassW failed, win32 error {Marshal.GetLastWin32Error()}"
                : null;
        }

        private static string? RegisterError { get; set; }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWPOS
        {
            public IntPtr hwnd;
            public IntPtr hwndInsertAfter;
            public int x;
            public int y;
            public int cx;
            public int cy;
            public uint flags;
        }

        private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            FakeWindows? self = current;
            bool isObs = self is not null && hwnd == self.ObsHwnd;

            if (isObs && self!.parkActive)
            {
                if (msg == WmPaint) { self.PaintsAfterPark++; }
                if (msg == WmWindowPosChanged) { self.WindowPosChangedAfterPark++; }
            }

            if (isObs && msg == WmWindowPosChanging)
            {
                if (self!.RefuseSizeChanges && lParam != IntPtr.Zero
                    && GetWindowRect(hwnd, out RECT live))
                {
                    // Qt-style refusal: keep the current size, allow the move.
                    var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                    pos.cx = live.Right - live.Left;
                    pos.cy = live.Bottom - live.Top;
                    Marshal.StructureToPtr(pos, lParam, fDeleteOld: false);
                }

                if (self.OnObsWindowPosChanging is { } changing)
                {
                    try { changing(); }
                    catch { /* a hook fault must not wedge the fake window */ }
                    self.parkActive = true;
                }
            }
            else if (isObs && msg == WmPaint && self!.OnObsPaint is { } paint)
            {
                try { paint(); }
                catch { /* a hook fault must not wedge the fake window */ }
                self.parkActive = true;
            }

            if (isObs && msg == WmWindowPosChanged && self!.OnObsWindowPosChanged is { } changed)
            {
                try { changed(); }
                catch { /* a hook fault must not wedge the fake window */ }
                self.parkActive = true;
            }

            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        public void Dispose()
        {
            try
            {
                OnObsWindowPosChanging = null;
                OnObsWindowPosChanged = null;
                OnObsPaint = null;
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
            catch { /* best effort */ }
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
            public IntPtr hBrBackground;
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

        [DllImport("user32.dll", EntryPoint = "GetWindowRect", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, IntPtr nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, IntPtr nIndex, IntPtr newLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowRgn(IntPtr hwnd, IntPtr hrgn);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateRectRgn(int x1, int y1, int x2, int y2);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);
}
