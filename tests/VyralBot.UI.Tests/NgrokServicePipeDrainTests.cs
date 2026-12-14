using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Api.Services;
using VyralBot.Core.Models;
using VyralBot.Core.Services.ProcessManagement;
using VyralBot.Core.Services.Profiles;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression guard for issue #14 — two defects in NgrokService:
///
///   1. PIPE FREEZE: StartTunnelAsync redirects ngrok's stdout AND stderr
///      (RedirectStandardOutput/Error = true) but never reads either stream.
///      ngrok logs continuously; once the OS pipe buffer fills, ngrok blocks
///      writing and the tunnel silently stalls while the service still
///      reports connected. Long-running children need drain pumps for the
///      life of the process (the pattern RestreamEngine.PumpAsync uses).
///
///   2. VERSION-PROBE BYPASS: IsNgrokInstalled calls Process.Start directly
///      (violating the zero-orphans / ProcessManager rule), blocks on
///      WaitForExit(5000) while ignoring the returned bool, redirects stdout
///      without ever reading it, and never disposes the Process — a hung
///      probe leaks an untracked process forever, and reading ExitCode on a
///      still-running process throws into the catch (reports not-installed).
///      The probe must go through IProcessManager with a bounded wait, a
///      kill on timeout, and a drained stdout.
///
/// The auth-token-via-environment-variable handling is correct and pinned
/// here so the fix cannot regress it (token must never ride the command
/// line, which any local process can list).
/// </summary>
[Collection("NgrokVersionProbe")]
public class NgrokServicePipeDrainTests
{
    private const string NgrokServicePath =
        "VyralBot/src/VyralBot.Api/Services/NgrokService.cs";

    private static string NgrokServiceSource() =>
        File.ReadAllText(FindNgrokServicePath());

    private static string FindNgrokServicePath()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        var path = Path.Combine(root, NgrokServicePath);
        Assert.True(File.Exists(path), $"Expected source file at {path}");
        return path;
    }

    [Fact]
    public void TunnelStart_DrainsBothStandardPipes()
    {
        var source = NgrokServiceSource();

        // Redirecting a pipe without reading it is the freeze: both streams
        // must be consumed for as long as the tunnel lives. Accepted shapes:
        // explicit ReadLineAsync pump loops over each reader, or the
        // Begin*ReadLine event pumps.
        var drainsOutput =
            source.Contains(".StandardOutput", StringComparison.Ordinal)
            || source.Contains("BeginOutputReadLine", StringComparison.Ordinal);
        var drainsError =
            source.Contains(".StandardError", StringComparison.Ordinal)
            || source.Contains("BeginErrorReadLine", StringComparison.Ordinal);
        var readsLines =
            source.Contains("ReadLineAsync", StringComparison.Ordinal)
            || source.Contains("BeginOutputReadLine", StringComparison.Ordinal);

        Assert.True(drainsOutput && drainsError && readsLines,
            "NgrokService redirects ngrok stdout/stderr but never drains them: " +
            $"drainsOutput={drainsOutput}, drainsError={drainsError}, readsLines={readsLines}. " +
            "Once the OS pipe buffer fills the ngrok agent blocks on write and the " +
            "tunnel silently stalls while IsConnected still reports true (issue #14).");
    }

    [Fact]
    public void NoDirectProcessStart_InNgrokService()
    {
        var source = NgrokServiceSource();

        Assert.DoesNotContain("Process.Start(", source);
    }

    [Fact]
    public void VersionProbe_GoesThroughProcessManager_AndKillsOnTimeout()
    {
        var source = NgrokServiceSource();
        var probe = ExtractIsNgrokInstalledBlock(source);

        // Issue #152 consolidation: the probe implementation lives in the
        // single shared NgrokVersionProbe helper; this service's probe
        // block only delegates to it (no spawn or pumps of its own).
        Assert.Contains("NgrokVersionProbe.ProbeAsync", probe);
        Assert.DoesNotContain("Process.Start(", probe);
        Assert.DoesNotContain("Arguments = \"version\"", probe);

        // The helper owns the tracked spawn: StartProcessAsync (never a
        // direct Process.Start), the 5s bound honoured via a kill through
        // the manager for a hung probe, and the ExitCode-unreadable
        // fallback requiring real version output on stdout — mere
        // non-empty output (e.g. a panicking binary's stderr/stdout noise)
        // must not report installed.
        var helper = File.ReadAllText(FindProbeHelperPath());
        Assert.Contains("StartProcessAsync", helper);
        Assert.DoesNotContain("Process.Start(", helper);
        Assert.Contains("KillProcessAsync", helper);
        Assert.DoesNotContain("WaitForExit(5000);", helper);
        Assert.Contains("ngrok version", helper);
    }

    private static string FindProbeHelperPath()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        var path = Path.Combine(root,
            "VyralBot/src/VyralBot.Core/Services/ProcessManagement/NgrokVersionProbe.cs");
        Assert.True(File.Exists(path), $"Expected shared probe helper at {path}");
        return path;
    }

    [Fact]
    public void AuthToken_StillTravelsViaEnvironmentVariableOnly()
    {
        var source = NgrokServiceSource();

        Assert.Contains("NGROK_AUTHTOKEN", source);
        Assert.Contains("EnvironmentVariables", source);
        // The token must never be appended to the ngrok command line.
        Assert.DoesNotContain("--authtoken", source);
    }

    // ------------------------------------------------------------------
    // Behavioural: fake IProcessManager captures every ProcessStartInfo
    // and runs a scripted fake ngrok (.cmd), mirroring the real
    // manager's dispose-on-exit lifecycle (RestreamWave4 pattern). The
    // healthy fake floods BOTH pipes far past the OS buffer, then writes
    // a marker file before parking: the marker can only appear if the
    // service actually drains stdout+stderr — the freeze in #14.
    // ------------------------------------------------------------------

    private enum FakeNgrokBehavior
    {
        Healthy,
        HangOnVersion,
        FailOnVersion,
        FailOnVersionNoisy,
        Missing,
    }

    private sealed class CapturingProcessManager : IProcessManager
    {
        private readonly ConcurrentDictionary<int, Process> _processes = new();
        private readonly string _scriptPath;
        private readonly FakeNgrokBehavior _behavior;

        public List<ProcessStartInfo> Captured { get; } = new();
        public List<int> StartedPids { get; } = new();
        public List<int> KilledPids { get; } = new();

        public CapturingProcessManager(string scriptPath, FakeNgrokBehavior behavior)
        {
            _scriptPath = scriptPath;
            _behavior = behavior;
        }

        public Task<Process> StartProcessAsync(ProcessStartInfo startInfo, CancellationToken ct = default)
        {
            lock (Captured)
            {
                Captured.Add(startInfo);
            }

            if (_behavior == FakeNgrokBehavior.Missing)
            {
                throw new System.ComponentModel.Win32Exception(
                    2, "The system cannot find the file specified");
            }

            // Rewrite onto the scripted fake ngrok (.cmd, same approach as
            // RestreamWave4's fake ffmpeg). A batch fake — not PowerShell —
            // because cold PowerShell startup can approach the probe's 5s
            // budget under load; cmd starts in milliseconds like ngrok.exe.
            var rewritten = new ProcessStartInfo(_scriptPath, startInfo.Arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = startInfo.RedirectStandardOutput,
                RedirectStandardError = startInfo.RedirectStandardError,
            };
            foreach (System.Collections.DictionaryEntry entry in startInfo.EnvironmentVariables)
            {
                rewritten.EnvironmentVariables[(string)entry.Key] = (string)entry.Value!;
            }

            var process = new Process { StartInfo = rewritten };
            process.EnableRaisingEvents = true;
            process.Exited += (sender, args) =>
            {
                if (sender is Process exited)
                {
                    _processes.TryRemove(exited.Id, out _);
                    exited.Dispose();
                }
            };

            if (!process.Start())
            {
                throw new InvalidOperationException($"fake manager could not start {startInfo.FileName}");
            }

            lock (Captured)
            {
                StartedPids.Add(process.Id);
            }
            _processes[process.Id] = process;
            return Task.FromResult(process);
        }

        public IReadOnlyList<ProcessInfo> GetActiveProcesses() =>
            _processes.Values.Select(p => new ProcessInfo(p.Id, p.ProcessName, p.StartTime, true)).ToList();

        public Task KillProcessAsync(int processId, CancellationToken ct = default)
        {
            lock (Captured)
            {
                KilledPids.Add(processId);
            }

            if (_processes.TryRemove(processId, out var process))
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
            foreach (var pid in _processes.Keys.ToList())
            {
                await KillProcessAsync(pid, ct);
            }
        }

        public async ValueTask DisposeAsync() => await KillAllProcessesAsync();
    }

    /// <summary>Profile seam that exists and does nothing — StartTunnelAsync never touches it when a token is passed.</summary>
    private sealed class ThrowingProfileService : IProfileService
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

    private static string WriteFakeNgrok(string markerPath, FakeNgrokBehavior behavior)
    {
        var dir = Path.Combine(Path.GetTempPath(), "vyral-ngrok-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "fake-ngrok.cmd");

        var versionBranch = behavior switch
        {
            FakeNgrokBehavior.HangOnVersion => "ping -n 60 127.0.0.1 >nul\r\nexit /b 0",
            FakeNgrokBehavior.FailOnVersion => "exit /b 3",
            // Noisy failure: writes errors to stderr (and a non-version line
            // to stdout) before exiting non-zero — the broken-binary case
            // the ExitCode fallback in the probe must not wave through.
            FakeNgrokBehavior.FailOnVersionNoisy =>
                "echo fatal: failed to start ngrok agent 1>&2\r\n" +
                "echo panic: something broke\r\n" +
                "exit /b 3",
            _ => "echo ngrok version 3.5.0\r\nexit /b 0",
        };

        // Tunnel mode floods BOTH pipes with ~1 MB each (far past any OS
        // pipe buffer), then drops the marker and parks. The marker can
        // only appear if the reader drains continuously — with undrained
        // pipes `type` blocks once the buffer fills. `type` of a prepared
        // file is used instead of an echo loop: a cmd echo loop measured
        // ~100 ms/line on the dev box, far too slow for the retry window.
        var bigLogPath = Path.Combine(dir, "fake-ngrok-log.txt");
        File.WriteAllText(bigLogPath, string.Join(Environment.NewLine,
            Enumerable.Range(1, 20_000).Select(i => $"ngrok log line {i} padding-padding-padding-padding")));

        var script =
            "@echo off\r\n" +
            "if \"%~1\"==\"version\" goto :version\r\n" +
            $"type \"{bigLogPath}\"\r\n" +
            $"type \"{bigLogPath}\" 1>&2\r\n" +
            $"echo drained> \"{markerPath}\"\r\n" +
            "ping -n 120 127.0.0.1 >nul\r\n" +
            "exit /b 0\r\n" +
            ":version\r\n" +
            versionBranch + "\r\n";

        File.WriteAllText(path, script);
        return path;
    }

    private static NgrokService Service(CapturingProcessManager manager) =>
        new(NullLogger<NgrokService>.Instance, new ThrowingProfileService(), manager);

    [Fact]
    public async Task StartTunnel_DrainsFloodedPipes_AndUsesManagedStartInfos()
    {
        var marker = Path.Combine(Path.GetTempPath(), "vyral-ngrok-drained-" + Guid.NewGuid().ToString("N") + ".txt");
        var manager = new CapturingProcessManager(
            WriteFakeNgrok(marker, FakeNgrokBehavior.Healthy), FakeNgrokBehavior.Healthy);
        using var service = Service(manager);

        // No real ngrok API answers on 127.0.0.1:4040 in the test env, so
        // the URL fetch fails after the retry loop and the service stops
        // the tunnel itself — the assertions are on what the manager saw
        // and on the fake having been able to finish flooding both pipes.
        var started = await service.StartTunnelAsync(5999, "test-token-123");
        Assert.False(started);
        Assert.False(service.IsConnected);

        Assert.Equal(2, manager.Captured.Count);
        var probe = manager.Captured[0];
        Assert.Equal("ngrok", probe.FileName);
        Assert.Equal("version", probe.Arguments);
        Assert.True(probe.RedirectStandardOutput);

        var tunnel = manager.Captured[1];
        Assert.Equal("ngrok", tunnel.FileName);
        Assert.Equal("http 5999 --region us", tunnel.Arguments);
        Assert.True(tunnel.RedirectStandardOutput);
        Assert.True(tunnel.RedirectStandardError);
        Assert.Equal("test-token-123", tunnel.EnvironmentVariables["NGROK_AUTHTOKEN"]);
        Assert.DoesNotContain("test-token-123", tunnel.Arguments);

        // The freeze proof: with undrained pipes the fake blocks on the
        // first `type` once the pipe buffer fills and this marker never appears.
        Assert.True(File.Exists(marker),
            "Fake ngrok blocked writing to an undrained pipe (marker never written) — the #14 freeze.");

        // Stop path killed the tunnel through the manager despite the
        // drains running, i.e. no hang and no leaked process.
        Assert.Contains(manager.StartedPids[1], manager.KilledPids);
        Assert.Empty(manager.GetActiveProcesses());
    }

    [Fact]
    public async Task StartTunnel_HungVersionProbe_IsKilledAndReportsNotInstalled()
    {
        var marker = Path.Combine(Path.GetTempPath(), "vyral-ngrok-hang-" + Guid.NewGuid().ToString("N") + ".txt");
        var manager = new CapturingProcessManager(
            WriteFakeNgrok(marker, FakeNgrokBehavior.HangOnVersion), FakeNgrokBehavior.HangOnVersion);
        using var service = Service(manager);

        var started = await service.StartTunnelAsync(5999, "test-token-123");

        Assert.False(started);
        Assert.Single(manager.Captured); // probe only — tunnel never started
        Assert.Single(manager.StartedPids);
        Assert.Contains(manager.StartedPids[0], manager.KilledPids); // hung probe reaped, not leaked
        Assert.Empty(manager.GetActiveProcesses());
    }

    [Fact]
    public async Task StartTunnel_FailingVersionProbe_ReportsNotInstalled()
    {
        var marker = Path.Combine(Path.GetTempPath(), "vyral-ngrok-fail-" + Guid.NewGuid().ToString("N") + ".txt");
        var manager = new CapturingProcessManager(
            WriteFakeNgrok(marker, FakeNgrokBehavior.FailOnVersion), FakeNgrokBehavior.FailOnVersion);
        using var service = Service(manager);

        var started = await service.StartTunnelAsync(5999, "test-token-123");

        Assert.False(started);
        Assert.Single(manager.Captured);
        Assert.Empty(manager.GetActiveProcesses());
    }

    [Fact]
    public async Task StartTunnel_NoisyFailingVersionProbe_ReportsNotInstalled()
    {
        // The ExitCode-unreadable fallback must not treat error output as
        // success: a probe that writes to stderr/stdout and exits non-zero
        // (broken binary) reports not-installed and the tunnel never starts.
        // The fake manager disposes on exit like the real one, so the probe
        // really does take the fallback path here.
        var marker = Path.Combine(Path.GetTempPath(), "vyral-ngrok-noisy-" + Guid.NewGuid().ToString("N") + ".txt");
        var manager = new CapturingProcessManager(
            WriteFakeNgrok(marker, FakeNgrokBehavior.FailOnVersionNoisy), FakeNgrokBehavior.FailOnVersionNoisy);
        using var service = Service(manager);

        var started = await service.StartTunnelAsync(5999, "test-token-123");

        Assert.False(started);
        Assert.False(service.IsConnected);
        Assert.Single(manager.Captured); // probe only — tunnel never started
        Assert.Single(manager.StartedPids); // probe process really ran and exited
        Assert.Empty(manager.GetActiveProcesses());
    }

    [Fact]
    public async Task StartTunnel_MissingNgrok_ReportsNotInstalled()
    {
        var marker = Path.Combine(Path.GetTempPath(), "vyral-ngrok-missing-" + Guid.NewGuid().ToString("N") + ".txt");
        var manager = new CapturingProcessManager(
            WriteFakeNgrok(marker, FakeNgrokBehavior.Healthy), FakeNgrokBehavior.Missing);
        using var service = Service(manager);

        var started = await service.StartTunnelAsync(5999, "test-token-123");

        Assert.False(started);
        Assert.Single(manager.Captured);
        Assert.Empty(manager.StartedPids);
    }

    /// <summary>
    /// Extracts the IsNgrokInstalled / IsNgrokInstalledAsync method body via
    /// brace matching, so assertions target the probe specifically rather
    /// than the whole file (StartTunnelAsync legitimately uses
    /// StartProcessAsync already).
    /// </summary>
    private static string ExtractIsNgrokInstalledBlock(string source)
    {
        var definition = -1;
        foreach (var needle in new[] { "bool IsNgrokInstalled", "Task<bool> IsNgrokInstalled" })
        {
            definition = source.IndexOf(needle, StringComparison.Ordinal);
            if (definition >= 0)
            {
                break;
            }
        }

        Assert.True(definition >= 0,
            "IsNgrokInstalled probe method not found — update the #14 tests");

        var openBrace = source.IndexOf('{', definition);
        Assert.True(openBrace >= 0, "Probe method has no body opening brace");
        var depth = 0;
        for (var i = openBrace; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}' && --depth == 0)
            {
                return source[definition..(i + 1)];
            }
        }

        throw new InvalidOperationException("Unbalanced braces in probe method");
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 12 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, NgrokServicePath);
                if (File.Exists(candidate))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        return null;
    }
}
