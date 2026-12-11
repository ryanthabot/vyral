using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Models;
using VyralBot.Core.Services.ProcessManagement;
using VyralBot.Core.Services.Profiles;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #14 regression tests for <see cref="NgrokService"/>:
/// (1) the long-running tunnel's redirected stdout/stderr must be drained for
/// the life of the tunnel or the ngrok agent blocks on a full OS pipe buffer
/// and the tunnel silently stalls mid-stream while the service still reports
/// connected; (2) the <c>ngrok version</c> probe must go through
/// <see cref="IProcessManager"/> like every other child (zero-orphans rule)
/// and a hung probe must be reaped, not left running untracked forever.
/// The fake manager substitutes real <c>.cmd</c> scripts for the hard-coded
/// <c>ngrok</c> FileName and mirrors the real manager's lifecycle
/// (dispose-on-exit, tree-kill by pid) so the disposal races are exercised.
/// </summary>
public class NgrokServiceTests : IDisposable
{
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "vyral-ngrok-" + Guid.NewGuid().ToString("N"));

    public NgrokServiceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ------------------------------------------------------------------
    // fakes
    // ------------------------------------------------------------------

    private sealed class StubProfileService : IProfileService
    {
        public string? GetCurrentProfileName() => "default";
        public Task<Profile> GetCurrentProfileAsync() => throw new NotImplementedException();
        public Task<IEnumerable<Profile>> GetProfilesAsync() => throw new NotImplementedException();
        public Task<Profile> CreateProfileAsync(string name, string? displayName = null, string? pinCode = null) => throw new NotImplementedException();
        public Task SwitchProfileAsync(string name, string? pinCode = null) => throw new NotImplementedException();
        public Task DeleteProfileAsync(string name) => throw new NotImplementedException();
        public string GetProfileDataPath(string profileName) => throw new NotImplementedException();
        public string GetProfileCredentialsPath(string profileName) => throw new NotImplementedException();
        public Task<bool> ValidatePinAsync(string profileName, string pinCode) => throw new NotImplementedException();
        public Task UpdateProfilePinAsync(string profileName, string? currentPin, string? newPin) => throw new NotImplementedException();
        public Task UpdateProfileAsync(Profile profile) => throw new NotImplementedException();
        public Task<string> ExportProfileAsync(string profileName, string destinationPath) => throw new NotImplementedException();
        public Task<Profile> ImportProfileAsync(string zipPath) => throw new NotImplementedException();
    }

    /// <summary>
    /// Recording <see cref="IProcessManager"/> that swaps the caller's
    /// hard-coded <c>ngrok</c> executable for a test script and otherwise
    /// behaves like the real manager: EnableRaisingEvents before start,
    /// tracking by pid, dispose on exit, tree-kill by pid.
    /// </summary>
    private sealed class ScriptProcessManager : IProcessManager
    {
        private readonly ConcurrentDictionary<int, Process> _active = new();
        private readonly string _versionScript;
        private readonly string _tunnelScript;

        public readonly List<(string Arguments, int Pid, bool RedirectStandardOutput, bool RedirectStandardError, string? AuthTokenEnv)> Started = new();
        public readonly List<int> KillAttempts = new();

        public ScriptProcessManager(string versionScript, string tunnelScript)
        {
            _versionScript = versionScript;
            _tunnelScript = tunnelScript;
        }

        public Task<Process> StartProcessAsync(ProcessStartInfo startInfo, CancellationToken ct = default)
        {
            var isVersionProbe = string.Equals(startInfo.Arguments?.Trim(), "version", StringComparison.Ordinal);
            var script = isVersionProbe ? _versionScript : _tunnelScript;

            var substituted = new ProcessStartInfo(script)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = startInfo.RedirectStandardOutput,
                RedirectStandardError = startInfo.RedirectStandardError,
            };
            foreach (System.Collections.DictionaryEntry entry in startInfo.EnvironmentVariables)
            {
                substituted.EnvironmentVariables[entry.Key.ToString()!] = entry.Value?.ToString() ?? "";
            }

            var process = new Process { StartInfo = substituted };
            process.EnableRaisingEvents = true;
            process.Exited += (sender, args) =>
            {
                if (sender is Process exited)
                {
                    _active.TryRemove(exited.Id, out _);
                    exited.Dispose();
                }
            };

            if (!process.Start())
            {
                throw new InvalidOperationException($"fake manager could not start {script}");
            }

            lock (Started)
            {
                Started.Add((
                    startInfo.Arguments ?? "",
                    process.Id,
                    startInfo.RedirectStandardOutput,
                    startInfo.RedirectStandardError,
                    startInfo.EnvironmentVariables.ContainsKey("NGROK_AUTHTOKEN")
                        ? startInfo.EnvironmentVariables["NGROK_AUTHTOKEN"]?.ToString()
                        : null));
            }
            _active[process.Id] = process;
            return Task.FromResult(process);
        }

        public IReadOnlyList<ProcessInfo> GetActiveProcesses() =>
            _active.Values.Select(p => new ProcessInfo(p.Id, p.ProcessName, p.StartTime, true)).ToList();

        public Task KillProcessAsync(int processId, CancellationToken ct = default)
        {
            lock (KillAttempts)
            {
                KillAttempts.Add(processId);
            }

            if (_active.TryRemove(processId, out var process))
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception)
                {
                    // Already gone.
                }
                finally
                {
                    process.Dispose();
                }
            }

            return Task.CompletedTask;
        }

        public async Task KillAllProcessesAsync(CancellationToken ct = default)
        {
            foreach (var pid in _active.Keys.ToList())
            {
                await KillProcessAsync(pid, ct);
            }
        }

        public async ValueTask DisposeAsync() => await KillAllProcessesAsync();
    }

    // ------------------------------------------------------------------
    // scripts
    // ------------------------------------------------------------------

    private string WriteScript(string name, string script)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, script);
        return path;
    }

    /// <summary>Healthy <c>ngrok version</c>: prints a line, exits 0.</summary>
    private const string VersionScript = """
        @echo off
        echo ngrok version 3.39.11
        exit /b 0
        """;

    /// <summary>Probe that hangs forever instead of answering.</summary>
    private const string HangScript = """
        @echo off
        ping -n 120 127.0.0.1 >nul
        exit /b 0
        """;

    /// <summary>
    /// Tunnel stand-in that floods BOTH pipes far past the OS buffer
    /// (~190 KB per stream), then proves it got past the flood by writing a
    /// sentinel file, then parks until killed. Undrained, it blocks inside
    /// the flood loops and the sentinel never appears.
    /// </summary>
    private const string FloodScript = """
        @echo off
        for /L %%i in (1,1,3000) do echo stdout-flood-line-%%i-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
        for /L %%i in (1,1,3000) do echo stderr-flood-line-%%i-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa 1>&2
        echo done > "%~dp0sentinel.txt"
        ping -n 120 127.0.0.1 >nul
        """;

    private static NgrokService Service(ScriptProcessManager manager) =>
        new(NullLogger<NgrokService>.Instance, new StubProfileService(), manager);

    // ------------------------------------------------------------------
    // (2) version probe goes through ProcessManager and a hung probe is reaped
    // ------------------------------------------------------------------

    [Fact]
    public async Task VersionProbe_GoesThroughProcessManager_AndHungProbeIsKilled()
    {
        var manager = new ScriptProcessManager(
            versionScript: WriteScript("hang.cmd", HangScript),
            tunnelScript: WriteScript("flood.cmd", FloodScript));
        var service = Service(manager);

        try
        {
            var started = await service.StartTunnelAsync(7456, "fake-token-for-test");

            Assert.False(started, "a hung version probe must report ngrok not installed");

            var probe = manager.Started.FirstOrDefault(r => r.Arguments.Trim() == "version");
            Assert.True(probe.Arguments?.Trim() == "version",
                "the ngrok version probe must go through IProcessManager (zero-orphans rule); " +
                $"manager saw starts: [{string.Join(", ", manager.Started.Select(r => r.Arguments))}]");

            Assert.Contains(probe.Pid, manager.KillAttempts);
            Assert.Empty(manager.GetActiveProcesses());
        }
        finally
        {
            await service.StopTunnelAsync();
            await manager.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------
    // (1) tunnel pipes are drained for the life of the tunnel
    // ------------------------------------------------------------------

    [Fact]
    public async Task TunnelOutput_IsDrained_SoFloodingChildDoesNotBlockOnFullPipe()
    {
        var sentinel = Path.Combine(_dir, "sentinel.txt");
        var manager = new ScriptProcessManager(
            versionScript: WriteScript("version.cmd", VersionScript),
            tunnelScript: WriteScript("flood.cmd", FloodScript));
        var service = Service(manager);

        var startTask = service.StartTunnelAsync(7456, "fake-token-for-test");
        try
        {
            // The flooded child only reaches the sentinel if something keeps
            // reading both pipes. (StartTunnelAsync itself keeps retrying the
            // local 4040 API meanwhile — there is no real ngrok agent behind
            // the fake — so wait for the sentinel, not for StartTunnel.)
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
            while (!File.Exists(sentinel) && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(100);
            }

            Assert.True(File.Exists(sentinel),
                "flooding tunnel child never got past its own output: stdout/stderr are not drained, " +
                "so the child blocks on a full pipe buffer and the tunnel stalls mid-stream");

            // The tunnel start-info itself is unchanged by the fix: both pipes
            // redirected (now drained above) and the auth token still travels
            // ONLY via the NGROK_AUTHTOKEN environment variable, never argv.
            var tunnelStart = manager.Started.First(r => r.Arguments.StartsWith("http", StringComparison.Ordinal));
            Assert.True(tunnelStart.RedirectStandardOutput, "tunnel stdout must be redirected (and drained)");
            Assert.True(tunnelStart.RedirectStandardError, "tunnel stderr must be redirected (and drained)");
            Assert.Equal("fake-token-for-test", tunnelStart.AuthTokenEnv);
            Assert.DoesNotContain("fake-token-for-test", tunnelStart.Arguments);
        }
        finally
        {
            await Task.WhenAny(startTask, Task.Delay(TimeSpan.FromSeconds(30)));
            await service.StopTunnelAsync();
            await manager.DisposeAsync();
        }
    }
}
