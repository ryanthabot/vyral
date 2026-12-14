using System.IO;
using System.Text.Json;
using System.Threading;
using VyralBot.Integrations.Obs.Engine;
using VyralBot.Integrations.Obs.Hosting;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// OBS-window-hosting Task 1: the pure parts — WS_* style-mask arithmetic and
/// the obs-websocket config editor (flag flip must preserve every other field,
/// including the password, which is never asserted into output/logs beyond the
/// temp file itself). Process launch, window discovery and embedding need a
/// real obs64.exe and are live-verified in the plan's Task 5.
/// </summary>
public class ObsWindowHostTests
{
    // ---------------------------------------------------------------------
    // ObsWindowStyle.StripTopLevelChrome (pure style-mask math)
    // ---------------------------------------------------------------------

    [Fact]
    public void StripTopLevelChrome_RemovesChromeKeepsPopupVisible()
    {
        long style = ObsWindowStyle.WsCaption | ObsWindowStyle.WsThickFrame
            | ObsWindowStyle.WsSysMenu | ObsWindowStyle.WsMinimizeBox
            | ObsWindowStyle.WsMaximizeBox | ObsWindowStyle.WsPopup
            | ObsWindowStyle.WsVisible;

        nint stripped = ObsWindowStyle.StripTopLevelChrome((nint)style);

        Assert.Equal(0L, stripped & ObsWindowStyle.TopLevelChromeMask);
        Assert.NotEqual(0L, stripped & ObsWindowStyle.WsPopup);
        Assert.NotEqual(0L, stripped & ObsWindowStyle.WsVisible);
    }

    [Theory]
    // Plan vector: WS_VISIBLE + WS_CLIPSIBLINGS + full chrome (0x14CF0000) →
    // both non-chrome bits survive.
    [InlineData(0x14CF_0000, 0x1400_0000)]
    // WS_POPUP|WS_VISIBLE plus chrome → both non-chrome bits survive.
    [InlineData(0x90CF_0000, 0x9000_0000)]
    // No chrome bits → value passes through untouched.
    [InlineData(0x4000_0000, 0x4000_0000)]
    public void StripTopLevelChrome_KnownStyles_LeavesNonChromeBits(long style, long expected)
    {
        Assert.Equal((nint)expected, ObsWindowStyle.StripTopLevelChrome((nint)style));
    }

    // ---------------------------------------------------------------------
    // ObsWebSocketConfigEditor (temp-file round-trips)
    // ---------------------------------------------------------------------

    [Fact]
    public void WebSocketConfigEditor_EnableServer_FlipsFlagPreservesEverything()
    {
        string dir = NewTempDir();
        try
        {
            // Exact production shape (flat JSON) plus an unknown field to
            // prove the rewrite is a round-trip, not a re-model.
            WriteConfig(dir, """
                {
                  "alerts_enabled": false,
                  "auth_required": true,
                  "first_load": false,
                  "future_key": 123,
                  "server_enabled": false,
                  "server_password": "abc123xyz",
                  "server_port": 4455
                }
                """);

            var before = ObsWebSocketConfigEditor.Read(dir);
            Assert.NotNull(before);
            Assert.False(before.ServerEnabled);
            Assert.Equal("abc123xyz", before.ServerPassword);
            Assert.Equal(4455, before.Port);
            Assert.True(before.AuthRequired);

            Assert.True(ObsWebSocketConfigEditor.EnableServer(dir));

            var after = ObsWebSocketConfigEditor.Read(dir);
            Assert.NotNull(after);
            Assert.True(after.ServerEnabled);
            Assert.Equal("abc123xyz", after.ServerPassword);
            Assert.Equal(4455, after.Port);
            Assert.True(after.AuthRequired);

            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath(dir)));
            Assert.Equal(123, doc.RootElement.GetProperty("future_key").GetInt32());
            Assert.False(doc.RootElement.GetProperty("alerts_enabled").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("first_load").GetBoolean());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void WebSocketConfigEditor_MissingFile_ReturnsFalse()
    {
        string dir = NewTempDir();
        try
        {
            Assert.False(ObsWebSocketConfigEditor.EnableServer(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void WebSocketConfigEditor_CorruptJson_ReturnsFalseWithoutThrow()
    {
        string dir = NewTempDir();
        try
        {
            WriteConfig(dir, "{ this is not json");

            Assert.False(ObsWebSocketConfigEditor.EnableServer(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Read_MissingFile_ReturnsNull()
    {
        string dir = NewTempDir();
        try
        {
            Assert.Null(ObsWebSocketConfigEditor.Read(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void WebSocketConfigEditor_CustomPort_RoundTripsThroughEnableServer()
    {
        string dir = NewTempDir();
        try
        {
            // Non-default port (4456) must survive both the read view the
            // production consumers connect with and the EnableServer rewrite.
            WriteConfig(dir, """
                {
                  "auth_required": true,
                  "future_key": 123,
                  "server_enabled": false,
                  "server_password": "abc123xyz",
                  "server_port": 4456
                }
                """);

            var before = ObsWebSocketConfigEditor.Read(dir);
            Assert.NotNull(before);
            Assert.Equal(4456, before.Port);
            Assert.Equal("abc123xyz", before.ServerPassword);
            Assert.False(before.ServerEnabled);
            Assert.True(before.AuthRequired);

            Assert.True(ObsWebSocketConfigEditor.EnableServer(dir));

            var after = ObsWebSocketConfigEditor.Read(dir);
            Assert.NotNull(after);
            Assert.True(after.ServerEnabled);
            Assert.Equal(4456, after.Port);
            Assert.Equal("abc123xyz", after.ServerPassword);
            Assert.True(after.AuthRequired);

            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath(dir)));
            Assert.Equal(4456, doc.RootElement.GetProperty("server_port").GetInt32());
            Assert.True(doc.RootElement.GetProperty("server_enabled").GetBoolean());
            Assert.Equal("abc123xyz", doc.RootElement.GetProperty("server_password").GetString());
            Assert.Equal(123, doc.RootElement.GetProperty("future_key").GetInt32());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void WebSocketConfigEditor_AbsentPassword_DefaultsSaneAndRoundTripStaysAbsent()
    {
        string dir = NewTempDir();
        try
        {
            // Minimal no-password shape: only the enabled flag present. Both
            // production consumers treat a null/empty password as "no
            // password" (ObsHostViewModel bails as not configured;
            // ObsRemoteBridge errors when auth is required, else connects
            // with ""), so the defaults must resolve to exactly that.
            WriteConfig(dir, """{ "server_enabled": false }""");

            var before = ObsWebSocketConfigEditor.Read(dir);
            Assert.NotNull(before);
            Assert.Null(before.ServerPassword);
            Assert.True(string.IsNullOrEmpty(before.ServerPassword));
            Assert.Equal(4455, before.Port);
            Assert.False(before.ServerEnabled);
            Assert.True(before.AuthRequired);

            Assert.True(ObsWebSocketConfigEditor.EnableServer(dir));

            var after = ObsWebSocketConfigEditor.Read(dir);
            Assert.NotNull(after);
            Assert.True(after.ServerEnabled);
            Assert.Null(after.ServerPassword);
            Assert.Equal(4455, after.Port);
            Assert.True(after.AuthRequired);

            // EnableServer flips one boolean only: it must not invent a
            // password or port field the plugin never wrote.
            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath(dir)));
            Assert.True(doc.RootElement.GetProperty("server_enabled").GetBoolean());
            Assert.False(doc.RootElement.TryGetProperty("server_password", out _));
            Assert.False(doc.RootElement.TryGetProperty("server_port", out _));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void WebSocketConfigEditor_EmptyPassword_RoundTripsAsEmptyWithAuthPreserved()
    {
        string dir = NewTempDir();
        try
        {
            // Empty-string password (auth not required): reads back as ""
            // — IsNullOrEmpty for the consumer guards above — and the
            // rewrite preserves the empty field and auth_required verbatim.
            WriteConfig(dir, """
                {
                  "auth_required": false,
                  "server_enabled": false,
                  "server_password": "",
                  "server_port": 4455
                }
                """);

            var before = ObsWebSocketConfigEditor.Read(dir);
            Assert.NotNull(before);
            Assert.Equal("", before.ServerPassword);
            Assert.True(string.IsNullOrEmpty(before.ServerPassword));
            Assert.Equal(4455, before.Port);
            Assert.False(before.AuthRequired);

            Assert.True(ObsWebSocketConfigEditor.EnableServer(dir));

            var after = ObsWebSocketConfigEditor.Read(dir);
            Assert.NotNull(after);
            Assert.True(after.ServerEnabled);
            Assert.Equal("", after.ServerPassword);
            Assert.False(after.AuthRequired);

            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath(dir)));
            Assert.True(doc.RootElement.GetProperty("server_enabled").GetBoolean());
            Assert.Equal("", doc.RootElement.GetProperty("server_password").GetString());
            Assert.False(doc.RootElement.GetProperty("auth_required").GetBoolean());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---------------------------------------------------------------------
    // ObsWindowHostService single-instance guard (named host mutex)
    // ---------------------------------------------------------------------

    // NOTE: a named Mutex is reentrant for the OWNING THREAD, so the guard can
    // only be simulated from a different thread — which is precisely what it
    // models (another Vyral instance).

    [Fact]
    public void EnsureRunningAsync_ObsHostedByAnotherInstance_FailsWithDetail()
    {
        string mutexName = UniqueMutexName();
        using var held = new Mutex(false, mutexName);
        var owned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNow = new ManualResetEventSlim();
        Task holder = Task.Run(() =>
        {
            try
            {
                held.WaitOne(TimeSpan.FromSeconds(10));
                owned.SetResult();
                releaseNow.Wait(TimeSpan.FromSeconds(10));
                held.ReleaseMutex();
            }
            catch (AbandonedMutexException)
            {
                owned.TrySetResult(); // abandoned by a crashed holder — ours now
            }
            catch (Exception)
            {
                owned.TrySetResult();
            }
        });

        try
        {
            Assert.True(owned.Task.Wait(TimeSpan.FromSeconds(10)));

            using var service = NewHostService(mutexName);
            bool started = service.EnsureRunningAsync().GetAwaiter().GetResult();

            Assert.False(started);
            ObsHostStatus status = service.GetStatus();
            Assert.Equal(ObsHostState.Failed, status.State);
            Assert.Equal("OBS is already hosted by another Vyral window", status.Detail);
        }
        finally
        {
            releaseNow.Set();
            Assert.True(holder.Wait(TimeSpan.FromSeconds(10)));
        }
    }

    [Fact]
    public void Dispose_ReleasesTheHostMutex_ForTheNextInstance()
    {
        string locatorRoot = NewEmptyLocatorRoot();
        string mutexName = UniqueMutexName();
        var service = new ObsWindowHostService(new ObsInstallLocator(locatorRoot), hostMutexName: mutexName);
        using var probe = new Mutex(false, mutexName);
        try
        {
            // Acquire on a worker thread and keep it there until released:
            // Mutex release is thread-affine, so the clean-release path needs
            // acquirer and releaser on one thread. The probe below runs on
            // THIS thread, so it cannot hit the per-thread reentrancy.
            var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseNow = new ManualResetEventSlim();
            Task worker = Task.Run(() =>
            {
                _ = service.EnsureRunningAsync().GetAwaiter().GetResult(); // guard is its first act
                acquired.SetResult();
                releaseNow.Wait(TimeSpan.FromSeconds(10));
                service.Dispose();
            });

            try
            {
                Assert.True(acquired.Task.Wait(TimeSpan.FromSeconds(10)));
                Assert.False(probe.WaitOne(TimeSpan.Zero)); // held by the worker

                releaseNow.Set();
                Assert.True(worker.Wait(TimeSpan.FromSeconds(10)));
                Assert.True(probe.WaitOne(TimeSpan.Zero)); // released for the next instance
                probe.ReleaseMutex();
            }
            finally
            {
                releaseNow.Set();
            }
        }
        finally
        {
            service.Dispose(); // idempotent safety net
        }
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    private static string UniqueMutexName() => $@"Local\VyralBot.ObsWindowHost.Test.{{Guid.NewGuid():N}}";

    /// <summary>Host service pointed at a directory that is never an OBS install.</summary>
    private static ObsWindowHostService NewHostService(string? hostMutexName = null) =>
        new(new ObsInstallLocator(NewEmptyLocatorRoot()), hostMutexName: hostMutexName);

    private static string NewEmptyLocatorRoot() => Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "vyralbot-obs-host-" + Guid.NewGuid().ToString("N"))).FullName;

    private static string NewTempDir() =>
        Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "vyralbot-obs-ws-" + Guid.NewGuid().ToString("N"))).FullName;

    private static string ConfigPath(string dir) =>
        Path.Combine(dir, "plugin_config", "obs-websocket", "config.json");

    private static void WriteConfig(string dir, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath(dir))!);
        File.WriteAllText(ConfigPath(dir), json);
    }
}
