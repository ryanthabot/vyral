using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using VyralBot.Integrations.Obs.Engine;
using VyralBot.Integrations.Obs.Hosting;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression probes for issue #43 (generation/liveness leaks in the #42
/// async embed code in <see cref="ObsWindowHostService"/>):
/// 1. Park() on a dead handle must still supersede an in-flight embed
///    (bump generation + record Parked) instead of resurrecting OBS over a
///    hidden tab.
/// 2. RestoreIntoAsync() on a dead/zero handle must throw (like
///    EmbedIntoAsync), not report success — its caller treats a clean return
///    as an activated host over a blank embed area.
/// 3. EmbedIntoAsync must capture the embed generation BEFORE waiting on
///    the embed gate, so an embed queued behind another and superseded by
///    Park/Dispose while waiting aborts instead of proceeding.
/// 4. The Embedded StatusChanged must be revalidated after the commit
///    snapshot (redraw/containment happen outside the lock), so a Park
///    during that window cannot produce a stale Embedded notification
///    after the Parked one.
/// </summary>
public class ObsEmbedLifecycleLeakTests
{
    private const int EmbedOwnerHwnd = 0x1234;

    // A handle IsWindow rejects — OBS recreating its Qt window leaves
    // exactly this behind (see ObsEmbedRetryLockTests).
    private static readonly IntPtr DeadHwnd = new(0x0012_3456);

    private static ObsWindowHostService NewService(out string root)
    {
        root = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "vyralbot-obs-lifecycle-" + Guid.NewGuid().ToString("N"))).FullName;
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

    private static void BumpGeneration(ObsWindowHostService service) =>
        SetPrivateField(service, "embedGeneration", GetGeneration(service) + 1);

    private static void SeedDeadEmbeddedWindow(ObsWindowHostService service)
    {
        Assert.False(IsWindow(DeadHwnd), "precondition: bogus handle must not be a window");
        SetPrivateField(service, "obsHwnd", DeadHwnd);
        SetPrivateField(service, "processId", Environment.ProcessId);
        SetPrivateField(service, "state", ObsHostState.Embedded);
    }

    // ---------------------------------------------------------------------
    // Leak 1: Park() on a dead handle
    // ---------------------------------------------------------------------

    [Fact]
    public void Park_WithDeadHandle_RecordsParkedAndBumpsGeneration()
    {
        var service = NewService(out string root);
        try
        {
            SeedDeadEmbeddedWindow(service);
            var statuses = new List<ObsHostStatus>();
            service.StatusChanged += statuses.Add;
            long generationBefore = GetGeneration(service);

            service.Park();

            Assert.Equal(ObsHostState.Parked, service.GetStatus().State);
            Assert.True(
                GetGeneration(service) > generationBefore,
                "Park on a dead handle did not bump embedGeneration — an in-flight embed rediscovering " +
                "a recreated OBS window would not be superseded and could embed over the hidden tab");
            Assert.Contains(statuses, s => s.State == ObsHostState.Parked);
        }
        finally
        {
            service.Dispose();
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task Park_WithDeadHandle_SupersedesInFlightEmbed()
    {
        var service = NewService(out string root);
        try
        {
            SeedDeadEmbeddedWindow(service);

            // Attempt 1 fails on the dead handle; the embed is then in its
            // 1.2s inter-attempt wait (no lock held) — exactly the window in
            // which the user switches tabs and Park() runs.
            Task embed = service.EmbedIntoAsync(new IntPtr(EmbedOwnerHwnd), 0, 0, 800, 600);
            await Task.Delay(300);

            service.Park();

            // Superseded embeds abort as OperationCanceledException; a
            // non-superseded one instead runs the retries out and throws
            // InvalidOperationException("...disappeared...").
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => embed.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Equal(ObsHostState.Parked, service.GetStatus().State);
        }
        finally
        {
            service.Dispose();
            DeleteRoot(root);
        }
    }

    // ---------------------------------------------------------------------
    // Leak 2: RestoreIntoAsync() on a dead/zero handle
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(0x123456)]
    public async Task RestoreIntoAsync_WithDeadOrZeroHandle_Throws(long hwndValue)
    {
        var service = NewService(out string root);
        try
        {
            SetPrivateField(service, "obsHwnd", new IntPtr(hwndValue));
            SetPrivateField(service, "processId", Environment.ProcessId);
            SetPrivateField(service, "state", ObsHostState.Parked);

            // A clean return is the bug: ObsWindowEmbedHost.TryEmbedAsync's
            // Parked branch calls OnEmbedSucceeded + ResetSyncCache on it,
            // activating the host over a blank embed area.
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.RestoreIntoAsync(new IntPtr(EmbedOwnerHwnd), 0, 0, 800, 600));
        }
        finally
        {
            service.Dispose();
            DeleteRoot(root);
        }
    }

    // ---------------------------------------------------------------------
    // Leak 3: generation captured after the gate wait
    // ---------------------------------------------------------------------

    [Fact]
    public async Task EmbedQueuedBehindGate_SupersededWhileWaiting_AbortsInsteadOfProceeding()
    {
        var service = NewService(out string root);
        var gate = (SemaphoreSlim)GetPrivateField(service, "embedGate")!;
        bool gateHeld = false;
        try
        {
            SeedDeadEmbeddedWindow(service);

            // Hold the embed gate so the embed below queues behind it.
            await gate.WaitAsync();
            gateHeld = true;

            Task embed = service.EmbedIntoAsync(new IntPtr(EmbedOwnerHwnd), 0, 0, 800, 600);

            // While the embed is queued, a Park/Dispose supersedes it (the
            // generation bump is what Park does under stateLock — bumped
            // directly here to isolate this leak from the dead-handle Park
            // leak above).
            BumpGeneration(service);

            gate.Release();
            gateHeld = false;

            // Correct: aborts immediately as superseded. Buggy (generation
            // captured after the wait): proceeds into the retry loop and
            // eventually throws InvalidOperationException("...disappeared...").
            var stopwatch = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => embed.WaitAsync(TimeSpan.FromSeconds(15)));
            stopwatch.Stop();

            Assert.True(
                stopwatch.ElapsedMilliseconds < 1000,
                $"superseded queued embed took {stopwatch.ElapsedMilliseconds}ms — it proceeded into the " +
                "retry loop instead of aborting as soon as it acquired the gate");
        }
        finally
        {
            if (gateHeld)
            {
                gate.Release();
            }

            service.Dispose();
            DeleteRoot(root);
        }
    }

    // ---------------------------------------------------------------------
    // Leak 4: stale Embedded notification after a concurrent Park
    // ---------------------------------------------------------------------

    [Fact]
    public async Task ParkDuringRedraw_DoesNotFireStaleEmbeddedAfterParked()
    {
        var service = NewService(out string root);
        FakeWindows? windows = null;
        try
        {
            windows = FakeWindows.Create();
            Assert.True(IsWindow(windows.ObsHwnd), $"precondition: fake OBS window must be a real window (creation error: {windows.CreationError})");
            Assert.True(IsWindow(windows.OwnerHwnd), $"precondition: fake owner window must be a real window (creation error: {windows.CreationError})");

            SetPrivateField(service, "obsHwnd", windows.ObsHwnd);
            SetPrivateField(service, "processId", Environment.ProcessId);
            SetPrivateField(service, "state", ObsHostState.ReadyToEmbed);

            var statuses = new List<ObsHostStatus>();
            var statusesGate = new object();
            service.StatusChanged += status =>
            {
                lock (statusesGate)
                {
                    statuses.Add(status);
                }
            };

            // Park from inside the fake OBS window's paint handling: the
            // post-commit RedrawWindow(RDW_UPDATENOW) paints synchronously
            // after the Embedded snapshot was taken but before the
            // StatusChanged(Embedded) fires — the exact race window. The
            // fake windows live on this (the embed caller's) thread, so the
            // UPDATENOW paint is delivered re-entrantly on this thread
            // before RedrawWindow returns.
            int parkStarted = 0;
            int paintCount = 0;
            windows.OnObsPaint = () =>
            {
                _ = Interlocked.Increment(ref paintCount);
                if (Interlocked.Exchange(ref parkStarted, 1) == 1)
                {
                    return;
                }

                // Only park once the commit has landed (state Embedded).
                // Earlier paints (window creation, the attempt's move) see
                // ReadyToEmbed and stand down — the post-commit redraw
                // paint is the one that must land in the race window.
                if (service.GetStatus().State != ObsHostState.Embedded)
                {
                    _ = Interlocked.Exchange(ref parkStarted, 0);
                    return;
                }

                service.Park();
            };

            Task embed = service.EmbedIntoAsync(windows.OwnerHwnd, 100, 100, 800, 600);

            // If the Park landed after the commit, the embed must abort as
            // superseded rather than firing Embedded. If it landed before
            // the commit, the existing commit-time check aborts it the same
            // way — either way no stale Embedded may follow the Parked.
            try
            {
                await embed.WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (OperationCanceledException)
            {
                // Expected once the embed is superseded.
            }

            List<ObsHostStatus> observed;
            lock (statusesGate)
            {
                observed = new List<ObsHostStatus>(statuses);
            }

            int parkedIndex = observed.FindIndex(s => s.State == ObsHostState.Parked);
            Assert.True(
                parkedIndex >= 0,
                $"precondition: the paint-triggered Park must have happened (paints seen: {paintCount}, " +
                $"statuses: {string.Join(", ", observed.Select(s => s.State))})");

            int staleEmbeddedIndex = observed.FindIndex(
                parkedIndex + 1, s => s.State == ObsHostState.Embedded);
            Assert.True(
                staleEmbeddedIndex < 0,
                "an Embedded StatusChanged fired after Parked — the commit snapshot taken under lock " +
                "was fired outside the lock without revalidating generation/state");

            Assert.Equal(ObsHostState.Parked, service.GetStatus().State);
        }
        finally
        {
            windows?.Dispose();
            service.Dispose();
            DeleteRoot(root);
        }
    }

    // ---------------------------------------------------------------------
    // Fake top-level windows created on the CALLING (test) thread: the
    // embed surgery needs real windows (ownership/style/move verification),
    // and same-thread windows make the post-commit RedrawWindow paint
    // arrive re-entrantly on the embed caller's thread — the deterministic
    // hook into the snapshot-to-notification race. Windows are destroyed
    // on the same thread in Dispose.
    // ---------------------------------------------------------------------

    private sealed class FakeWindows : IDisposable
    {
        private const uint WsVisible = 0x1000_0000;
        private const uint WsOverlappedWindow = 0x00CF_0000;
        private const uint WmPaint = 0x000F;

        private static int classRegistered;
        private static readonly WndProcDelegate Proc = FakeWindows.WndProc;

        public IntPtr OwnerHwnd { get; private set; }
        public IntPtr ObsHwnd { get; private set; }
        public string? CreationError { get; private set; }

        // Static so the window-proc delegate (handed to RegisterClassW) can
        // reach the instance that owns the OBS window. Tests in this class
        // run sequentially (xUnit default), so one live instance at a time.
        private static FakeWindows? current;

        public Action? OnObsPaint { get; set; }

        public static FakeWindows Create()
        {
            var windows = new FakeWindows();
            current = windows;
            try
            {
                // Prime the message queue — CreateWindowEx needs one.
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

        private const string ClassName = "VyralBotTestFakeObsWindow";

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
            if (msg == WmPaint
                && current is not null
                && hwnd == current.ObsHwnd
                && current.OnObsPaint is { } handler)
            {
                try
                {
                    handler();
                }
                catch
                {
                    // A paint-time fault must not wedge the fake window.
                }
            }

            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        public void Dispose()
        {
            try
            {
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

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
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

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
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

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint removeMsg);

        [DllImport("user32.dll", EntryPoint = "DestroyWindow", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyWindow(IntPtr hwnd);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hwnd);
}
