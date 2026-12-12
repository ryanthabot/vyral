using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using VyralBot.Integrations.Obs.Engine;
using VyralBot.Integrations.Obs.Hosting;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #114 behavioural pins for OBS window containment and Park
/// ordering in <see cref="ObsWindowHostService"/>:
///
///   - <c>ClampToOwner</c> math: inside unchanged, partial spill on each
///     side clipped to the owner intersection, degenerate intersections
///     (rect fully outside the owner, or an intersection below the
///     120px floor after an owner shrink) anchored at the owner's
///     top-left at minimal size, unknown owner passed through unclamped.
///   - <c>IsRectInsideOwner</c>: edges within the 2px tolerance count as
///     inside, 3px of spill on any side does not; unknown owner is
///     vacuously inside.
///   - <c>SelfHealRectIfDrifted</c>: a spilled or size-drifted live rect
///     is restored to the (re-clamped) stored target under the current
///     generation; a stale generation (a Park landed since the snapshot)
///     must not move the window at all.
///   - Cross-thread Park stress: <c>CheckEmbedHealthAsync</c> running on
///     one thread while <c>Park()</c> fires from another must always end
///     Parked and unowned. (ObsParkStickyRegressionTests cover the
///     re-entrant same-thread ordering; this pins the true concurrent
///     interleavings, whichever side wins the race.)
/// </summary>
public class ObsContainmentTests
{
    // ---------- Win32 ----------
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [DllImport("user32.dll", EntryPoint = "GetWindowRect", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll", EntryPoint = "MoveWindow", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveWindow(IntPtr hWnd, int x, int y, int w, int h, [MarshalAs(UnmanagedType.Bool)] bool repaint);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, IntPtr nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, IntPtr nIndex, IntPtr value);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    private static IntPtr GetWindowParent(IntPtr hwnd) => GetWindowLongPtrW(hwnd, new IntPtr(-8));

    private static RECT RectOf(IntPtr hwnd)
    {
        Assert.True(GetWindowRect(hwnd, out var r), "GetWindowRect failed");
        return r;
    }

    // ---------- service helpers (same private-field seeding pattern as
    // ObsEmbedLifecycleLeakTests / ObsParkStickyRegressionTests) ----------
    private static ObsWindowHostService NewService(out string root)
    {
        root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "vyralbot-obs-containment-" + Guid.NewGuid().ToString("N"))).FullName;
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

    private static (int X, int Y, int W, int H) InvokeClampToOwner(ObsWindowHostService svc, int x, int y, int w, int h)
    {
        MethodInfo method = typeof(ObsWindowHostService).GetMethod("ClampToOwner", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("ClampToOwner not found — update the #114 tests");
        return ((int, int, int, int))method.Invoke(svc, new object[] { x, y, w, h })!;
    }

    private static bool InvokeIsRectInsideOwner(ObsWindowHostService svc, int l, int t, int r, int b)
    {
        // RECT is internal but VyralBot.Integrations grants
        // InternalsVisibleTo to this test project (see its csproj).
        var rect = new Win32WindowHost.RECT { Left = l, Top = t, Right = r, Bottom = b };
        MethodInfo method = typeof(ObsWindowHostService).GetMethod("IsRectInsideOwner", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("IsRectInsideOwner not found — update the #114 tests");
        return (bool)method.Invoke(svc, new object[] { rect })!;
    }

    // ---------------------------------------------------------------------
    // ClampToOwner
    // ---------------------------------------------------------------------

    [Fact]
    public void ClampToOwner_InsideSpillDegenerateAndUnknownOwner()
    {
        var svc = NewService(out string root);
        FakeWindows? windows = null;
        try
        {
            windows = FakeWindows.Create();
            Assert.True(IsWindow(windows.OwnerHwnd), $"precondition: fake owner window must be a real window (creation error: {windows.CreationError})");
            var o = RectOf(windows.OwnerHwnd);
            Assert.True(o.Right - o.Left >= 400 && o.Bottom - o.Top >= 400, "precondition: owner too small for the matrix");

            SetPrivateField(svc, "ownerHwnd", windows.OwnerHwnd);

            // Fully inside: unchanged.
            Assert.Equal((o.Left + 100, o.Top + 100, 800, 600), InvokeClampToOwner(svc, o.Left + 100, o.Top + 100, 800, 600));
            // Partial spill right / bottom (>= the 120px floor): clipped to the intersection.
            Assert.Equal((o.Right - 400, o.Top + 100, 400, 600), InvokeClampToOwner(svc, o.Right - 400, o.Top + 100, 800, 600));
            Assert.Equal((o.Left + 100, o.Bottom - 400, 800, 400), InvokeClampToOwner(svc, o.Left + 100, o.Bottom - 400, 800, 600));
            // Partial spill left / top: anchored at the owner edge, intersection size kept.
            Assert.Equal((o.Left, o.Top + 100, 600, 600), InvokeClampToOwner(svc, o.Left - 200, o.Top + 100, 800, 600));
            Assert.Equal((o.Left + 100, o.Top, 800, 400), InvokeClampToOwner(svc, o.Left + 100, o.Top - 200, 800, 600));
            // Degenerate: rect entirely right of the owner — no intersection.
            Assert.Equal((o.Left, o.Top, 120, 120), InvokeClampToOwner(svc, o.Right + 500, o.Top + 100, 800, 600));
            // Degenerate shrink: owner shrank so only 50x50 intersects (< floor).
            Assert.Equal((o.Left, o.Top, 120, 120), InvokeClampToOwner(svc, o.Right - 50, o.Bottom - 50, 800, 600));

            // Unknown owner: containment cannot be judged — passthrough.
            SetPrivateField(svc, "ownerHwnd", IntPtr.Zero);
            Assert.Equal((-5000, -5000, 800, 600), InvokeClampToOwner(svc, -5000, -5000, 800, 600));
        }
        finally
        {
            windows?.Dispose();
            svc.Dispose();
            DeleteRoot(root);
        }
    }

    // ---------------------------------------------------------------------
    // IsRectInsideOwner
    // ---------------------------------------------------------------------

    [Fact]
    public void IsRectInsideOwner_ToleranceAndUnknownOwner()
    {
        var svc = NewService(out string root);
        FakeWindows? windows = null;
        try
        {
            windows = FakeWindows.Create();
            Assert.True(IsWindow(windows.OwnerHwnd), $"precondition: fake owner window must be a real window (creation error: {windows.CreationError})");
            var o = RectOf(windows.OwnerHwnd);
            SetPrivateField(svc, "ownerHwnd", windows.OwnerHwnd);

            Assert.True(InvokeIsRectInsideOwner(svc, o.Left + 10, o.Top + 10, o.Right - 10, o.Bottom - 10));
            Assert.True(InvokeIsRectInsideOwner(svc, o.Left, o.Top, o.Right, o.Bottom));
            // Exactly the 2px tolerance on every side: still inside.
            Assert.True(InvokeIsRectInsideOwner(svc, o.Left - 2, o.Top - 2, o.Right + 2, o.Bottom + 2));
            // 3px of spill on any side: outside.
            Assert.False(InvokeIsRectInsideOwner(svc, o.Left - 3, o.Top, o.Right, o.Bottom));
            Assert.False(InvokeIsRectInsideOwner(svc, o.Left, o.Top, o.Right + 3, o.Bottom));
            Assert.False(InvokeIsRectInsideOwner(svc, o.Left, o.Top, o.Right, o.Bottom + 3));

            // Unknown owner: cannot judge — vacuously inside (never fight blind).
            SetPrivateField(svc, "ownerHwnd", IntPtr.Zero);
            Assert.True(InvokeIsRectInsideOwner(svc, -99999, -99999, 99999, 99999));
        }
        finally
        {
            windows?.Dispose();
            svc.Dispose();
            DeleteRoot(root);
        }
    }

    // ---------------------------------------------------------------------
    // SelfHealRectIfDrifted
    // ---------------------------------------------------------------------

    [Fact]
    public void SelfHealRectIfDrifted_HealsSpillAndDrift_StandsDownWhenStale()
    {
        var svc = NewService(out string root);
        FakeWindows? windows = null;
        try
        {
            windows = FakeWindows.Create();
            Assert.True(IsWindow(windows.OwnerHwnd) && IsWindow(windows.ObsHwnd), $"precondition: fake windows must be real windows (creation error: {windows.CreationError})");
            var o = RectOf(windows.OwnerHwnd);

            SetPrivateField(svc, "obsHwnd", windows.ObsHwnd);
            SetPrivateField(svc, "ownerHwnd", windows.OwnerHwnd);
            SetPrivateField(svc, "processId", Environment.ProcessId);
            SetPrivateField(svc, "state", ObsHostState.Embedded);
            SetPrivateField(svc, "lastEmbedX", o.Left + 100);
            SetPrivateField(svc, "lastEmbedY", o.Top + 100);
            SetPrivateField(svc, "lastEmbedWidth", 800);
            SetPrivateField(svc, "lastEmbedHeight", 600);
            var generation = (long)GetPrivateField(svc, "embedGeneration")!;

            MethodInfo heal = typeof(ObsWindowHostService).GetMethod("SelfHealRectIfDrifted", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException("SelfHealRectIfDrifted not found — update the #114 tests");

            // Spilled live rect, current generation: restored to the stored target.
            Assert.True(MoveWindow(windows.ObsHwnd, o.Right - 200, o.Top + 100, 800, 600, repaint: true));
            heal.Invoke(svc, new object[] { windows.ObsHwnd, generation, o.Left + 100, o.Top + 100, 800, 600 });
            var live = RectOf(windows.ObsHwnd);
            Assert.Equal((o.Left + 100, o.Top + 100, o.Left + 900, o.Top + 700), (live.Left, live.Top, live.Right, live.Bottom));
            Assert.Equal(o.Left + 100, (int)GetPrivateField(svc, "lastEmbedX")!);
            Assert.Equal(800, (int)GetPrivateField(svc, "lastEmbedWidth")!);

            // Size-drifted live rect, current generation: restored to the stored size.
            Assert.True(MoveWindow(windows.ObsHwnd, o.Left + 100, o.Top + 100, 400, 300, repaint: true));
            heal.Invoke(svc, new object[] { windows.ObsHwnd, generation, o.Left + 100, o.Top + 100, 800, 600 });
            live = RectOf(windows.ObsHwnd);
            Assert.Equal((o.Left + 100, o.Top + 100, o.Left + 900, o.Top + 700), (live.Left, live.Top, live.Right, live.Bottom));

            // Stale generation (a Park landed since the snapshot): the
            // spilled live rect must NOT be moved or persisted over.
            Assert.True(MoveWindow(windows.ObsHwnd, o.Right - 200, o.Top + 100, 800, 600, repaint: true));
            heal.Invoke(svc, new object[] { windows.ObsHwnd, generation - 1, o.Left + 100, o.Top + 100, 800, 600 });
            live = RectOf(windows.ObsHwnd);
            Assert.Equal(o.Right - 200, live.Left);
        }
        finally
        {
            windows?.Dispose();
            svc.Dispose();
            DeleteRoot(root);
        }
    }

    // ---------------------------------------------------------------------
    // Cross-thread Park stress: health tick on one thread, Park() on
    // another, released simultaneously. The assertion is order-independent
    // (that is the point): whichever side wins, the end state is Parked
    // and unowned — the tick must never resurrect OBS over the hidden tab.
    //
    // The fake windows live on a dedicated pumping thread (like real OBS,
    // whose window thread pumps): tick/Park run on threadpool threads and
    // their cross-thread Win32 calls SendMessage to the window thread,
    // which must be dispatching or the tick deadlocks against its own
    // timeout. (An earlier draft created the windows on the xUnit test
    // thread and awaited the tick — the unpumped queue wedged exactly
    // that way; the pump is load-bearing, not ceremony.)
    // ---------------------------------------------------------------------

    [Fact]
    public void ParkDuringHealthTick_FromAnotherThread_StaysParked_Stress()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                RunParkStressOnWindowThread();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(120)), "cross-thread Park stress timed out");
        if (error != null)
        {
            throw error;
        }
    }

    private static void RunParkStressOnWindowThread()
    {
        MethodInfo health = typeof(ObsWindowHostService).GetMethod("CheckEmbedHealthAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("CheckEmbedHealthAsync not found — update the #114 tests");

        for (var iteration = 0; iteration < 8; iteration++)
        {
            var svc = NewService(out string root);
            FakeWindows? windows = null;
            try
            {
                windows = FakeWindows.Create();
                Assert.True(IsWindow(windows.OwnerHwnd) && IsWindow(windows.ObsHwnd), $"iter {iteration}: precondition: fake windows missing: {windows.CreationError}");
                var live0 = RectOf(windows.ObsHwnd);

                // Healthy Embedded snapshot: owned, visible, at the stored rect.
                SetPrivateField(svc, "obsHwnd", windows.ObsHwnd);
                SetPrivateField(svc, "ownerHwnd", windows.OwnerHwnd);
                SetPrivateField(svc, "processId", Environment.ProcessId);
                SetPrivateField(svc, "state", ObsHostState.Embedded);
                SetPrivateField(svc, "lastEmbedX", live0.Left);
                SetPrivateField(svc, "lastEmbedY", live0.Top);
                SetPrivateField(svc, "lastEmbedWidth", live0.Right - live0.Left);
                SetPrivateField(svc, "lastEmbedHeight", live0.Bottom - live0.Top);
                _ = SetWindowLongPtrW(windows.ObsHwnd, new IntPtr(-8), windows.OwnerHwnd);
                Assert.Equal(windows.OwnerHwnd, GetWindowParent(windows.ObsHwnd));

                using var gate = new ManualResetEventSlim(false);
                var tickTask = Task.Run(async () =>
                {
                    gate.Wait();
                    Task tick;
                    try { tick = (Task)health.Invoke(svc, new object[] { CancellationToken.None })!; }
                    catch (TargetInvocationException ex) { throw ex.InnerException ?? ex; }
                    await tick;
                });
                var parkTask = Task.Run(() => { gate.Wait(); svc.Park(); });
                gate.Set();

                // Pump this thread's queue until both cross-thread
                // operations finish (bounded; a timeout here means the
                // tick wedged — fail with the iteration identified).
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (!(tickTask.IsCompleted && parkTask.IsCompleted))
                {
                    PumpMessagesOnce();
                    Assert.True(
                        DateTime.UtcNow < deadline,
                        $"iter {iteration}: health tick / Park did not complete within 15s (tick={tickTask.Status}, park={parkTask.Status})");
                    Thread.Sleep(5);
                }

                tickTask.GetAwaiter().GetResult();
                parkTask.GetAwaiter().GetResult();

                Assert.Equal(ObsHostState.Parked, svc.GetStatus().State);
                Assert.Equal(IntPtr.Zero, GetWindowParent(windows.ObsHwnd));
            }
            finally
            {
                windows?.Dispose();
                svc.Dispose();
                DeleteRoot(root);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PumpPoint { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PumpMsg
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public PumpPoint pt;
        public uint lPrivate;
    }

    [DllImport("user32.dll", EntryPoint = "PeekMessageW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(out PumpMsg msg, IntPtr hwnd, uint min, uint max, uint removeMsg);

    [DllImport("user32.dll", EntryPoint = "TranslateMessage")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref PumpMsg msg);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW", CharSet = CharSet.Unicode)]
    private static extern IntPtr DispatchMessage(ref PumpMsg msg);

    private static void PumpMessagesOnce()
    {
        while (PeekMessage(out var msg, IntPtr.Zero, 0, 0, 0x0001 /* PM_REMOVE */))
        {
            _ = TranslateMessage(ref msg);
            _ = DispatchMessage(ref msg);
        }
    }

    // ---------- fake windows (pattern from ObsParkStickyRegressionTests) ----------
    private sealed class FakeWindows : IDisposable
    {
        private const uint WsVisible = 0x1000_0000;
        private const uint WsOverlappedWindow = 0x00CF_0000;
        private static int classRegistered;
        private static readonly WndProcDelegate Proc = FakeWindows.WndProc;

        public IntPtr OwnerHwnd { get; private set; }
        public IntPtr ObsHwnd { get; private set; }
        public string? CreationError { get; private set; }

        public static FakeWindows Create()
        {
            var windows = new FakeWindows();
            try
            {
                _ = PeekMessage(out _, IntPtr.Zero, 0, 0, 0x0001 /* PM_NOREMOVE */);
                EnsureClass();

                IntPtr hInstance = GetModuleHandleW(null);
                windows.OwnerHwnd = CreateWindowExW(
                    0, ClassName, "fake owner", WsOverlappedWindow | WsVisible,
                    0, 0, 1600, 900, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
                windows.ObsHwnd = CreateWindowExW(
                    0, ClassName, "fake obs", WsOverlappedWindow | WsVisible,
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

        private const string ClassName = "VyralBotTestFakeObsWindow114";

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

        private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam) => DefWindowProcW(hwnd, msg, wParam, lParam);

        public void Dispose()
        {
            try
            {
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
}
