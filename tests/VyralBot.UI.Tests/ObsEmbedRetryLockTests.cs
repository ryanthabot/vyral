using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using VyralBot.Integrations.Obs.Engine;
using VyralBot.Integrations.Obs.Hosting;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression probe for issue #35: <see cref="ObsWindowHostService.EmbedIntoAsync"/>
/// previously ran its whole 3-attempt retry loop inside <c>lock(stateLock)</c>,
/// with attempts 2-3 executing <c>Thread.Sleep(1200)</c> while holding the lock.
/// The main caller marshals to the WPF dispatcher, so the retry path froze
/// the UI thread (up to ~2.4s) and every other stateLock user (GetStatus,
/// MoveTo/ResizeTo, Park, ...) stalled behind it. The inter-attempt delay is
/// now awaited with no lock held; this test pins that behavior.
///
/// This test drives the retry path with a destroyed window handle (the
/// "OBS recreated its Qt window" case the retry exists for) and continuously
/// probes <see cref="ObsWindowHostService.GetStatus"/> while the embed runs.
/// On the buggy code a probe call blocks for roughly the remaining sleep
/// (~1.2s); once the delay is awaited without holding stateLock, every probe
/// returns immediately.
/// </summary>
public class ObsEmbedRetryLockTests
{
    [Fact]
    public async Task EmbedRetryDelay_DoesNotBlockStateLockReaders()
    {
        string root = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "vyralbot-obs-embed-lock-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            using var service = new ObsWindowHostService(
                new ObsInstallLocator(root),
                hostMutexName: $@"Local\VyralBot.ObsWindowHost.Test.{Guid.NewGuid():N}");

            // A handle IsWindow rejects — the same state OBS leaves behind
            // when it recreates its Qt main window mid-startup. (Creating a
            // real window in the test host fails with Win32 error 1406, and
            // the production retry path only ever tests IsWindow on the
            // stored handle, so a verified-invalid handle drives the
            // identical code path.)
            IntPtr deadHwnd = new IntPtr(0x0012_3456);
            Assert.False(IsWindow(deadHwnd), "precondition: bogus handle must not be a window");

            SetPrivateField(service, "obsHwnd", deadHwnd);
            SetPrivateField(service, "processId", Environment.ProcessId);
            SetPrivateField(service, "state", ObsHostState.ReadyToEmbed);

            var embedStopwatch = Stopwatch.StartNew();
            // Not awaited yet: the embed runs its retry wait asynchronously.
            // It faults with InvalidOperationException("...disappeared...")
            // once the retries exhaust — expected here, because the dead
            // handle can never embed; this test is about HOW LONG the retry
            // holds stateLock, not the outcome.
            Task embedTask = service.EmbedIntoAsync(new IntPtr(0x1234), 0, 0, 800, 600);

            // Probe GetStatus continuously until the embed finishes; record
            // the worst single-call latency.
            long worstProbeMs = 0;
            while (!embedTask.IsCompleted)
            {
                var probe = Stopwatch.StartNew();
                _ = service.GetStatus();
                probe.Stop();
                worstProbeMs = Math.Max(worstProbeMs, probe.ElapsedMilliseconds);
            }

            try
            {
                await embedTask.WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (InvalidOperationException)
            {
                // Expected "window disappeared" failure — see above.
            }

            embedStopwatch.Stop();

            // Preconditions: the retry path really ran (the inter-attempt
            // sleep is ~1.2s), otherwise the latency assertion is vacuous.
            Assert.True(
                embedStopwatch.ElapsedMilliseconds >= 1000,
                $"embed finished in {embedStopwatch.ElapsedMilliseconds}ms — the retry delay was not exercised, probe result is meaningless");

            Assert.True(
                worstProbeMs < 500,
                $"GetStatus blocked for {worstProbeMs}ms while EmbedInto was between attempts — " +
                "stateLock is held across the retry delay (Thread.Sleep inside lock(stateLock)), " +
                "which freezes the UI-thread caller and stalls every other stateLock user");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    private static void SetPrivateField(object target, string fieldName, object? value)
    {
        FieldInfo field = target.GetType().GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Field '{fieldName}' not found on {target.GetType().Name}");
        field.SetValue(target, value);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hwnd);
}
