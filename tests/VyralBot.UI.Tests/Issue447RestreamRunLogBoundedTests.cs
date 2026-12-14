using System.IO;
using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Core.Services.ProcessManagement;
using VyralBot.Integrations.Restream;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #447: RestreamEngine's per-run stderr log (<c>runLog</c>) retained
/// EVERY line for the whole FFmpeg run — the <c>new List&lt;string&gt;(256)</c>
/// is only initial capacity and nothing ever trims — while the sole reader
/// is the unattributed-failure fault path's <c>TakeLast(5)</c>. A multi-hour
/// restream therefore grows memory without bound.
///
/// Pairing (repo precedent, e.g. #402): a behavioural invariant — after
/// 5,000 lines per run (far past the 256-line retention cap), the
/// unattributed-failure fault message still carries exactly the last 5
/// lines — plus a deterministic source pin that the pump retains only a
/// bounded tail. The source pin is the reproducer: internal retained size
/// is not observable through the public API, and the tail-5 behaviour is
/// identical before/after the fix by design.
/// </summary>
public class Issue447RestreamRunLogBoundedTests
{
    private static RestreamDestination Destination() => new(
        Id: "d1",
        Name: "Dest d1",
        Platform: "Twitch",
        ServerUrl: "rtmp://live.twitch.tv/app",
        StreamKey: "goodkey_87654321",
        Resolution: RestreamResolution.Source,
        VideoBitrateKbps: 4000,
        EncoderPreset: "veryfast",
        AudioMode: RestreamAudioMode.Copy,
        Enabled: true);

    private static RestreamSessionConfig Config(string ffmpegPath) =>
        new(ffmpegPath, new RestreamSourceConfig(RestreamOperationMode.SinglePC, 1935, "vyral"), [Destination()]);

    private static string WriteFakeFfmpeg(string script)
    {
        var dir = Path.Combine(Path.GetTempPath(), "vyral-issue447-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "noisy-ffmpeg.cmd");
        File.WriteAllText(path, script);
        return path;
    }

    /// <summary>
    /// Emits 5,000 benign stderr lines (no destination URL, no error keywords,
    /// no "Input #" publisher marker) and exits 1 — an unattributed crash.
    /// Three consecutive unattributed runs fault the engine with the tail.
    /// The volume is far past the 256-line retention cap, so the assertions
    /// below only hold if retention is a bounded tail.
    /// </summary>
    private const string NoisyCrashScript = """
        @echo off
        for /L %%i in (1,1,5000) do echo drift-warning-%%i 1>&2
        exit /b 1
        """;

    [Fact]
    public async Task UnattributedFault_AfterManyRunLines_MessageCarriesExactlyTheLastFive()
    {
        var manager = new TrackingProcessManager447();
        using var engine = new RestreamEngine(manager, NullLogger<RestreamEngine>.Instance);

        await engine.StartAsync(Config(WriteFakeFfmpeg(NoisyCrashScript)));

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(60);
        while (DateTimeOffset.UtcNow < deadline
               && !(engine.Status.State == RestreamSessionState.Faulted
                    && engine.Status.Message.Contains("FFmpeg keeps exiting", StringComparison.Ordinal)))
        {
            await Task.Delay(100);
        }

        var faulted = engine.Status;
        Assert.Equal(RestreamSessionState.Faulted, faulted.State);
        Assert.Contains("FFmpeg keeps exiting", faulted.Message, StringComparison.Ordinal);

        // The retained tail is the LAST five lines of the final run — the
        // 5000th down to the 4996th — regardless of how many lines preceded
        // them (this is the behaviour the bounded retention must preserve).
        for (var i = 4996; i <= 5000; i++)
        {
            Assert.Contains($"drift-warning-{i}", faulted.Message, StringComparison.Ordinal);
        }

        // And nothing older leaks into the fault message.
        Assert.DoesNotContain("drift-warning-4995", faulted.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("drift-warning-1\r", faulted.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("drift-warning-1\n", faulted.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RunLogRetention_IsBounded_SourcePin()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        var source = File.ReadAllText(Path.Combine(
            root, "VyralBot/src/VyralBot.Integrations/Restream/RestreamEngine.cs"));

        var supervise = ExtractMethodBody(source, "private async Task SuperviseCoreAsync");
        Assert.Contains("RunLogTailCapacity", supervise);

        // The pump must retain a bounded tail (enqueue + evict past the cap),
        // not append without bound.
        var pumpStart = supervise.IndexOf("var stderrPump = PumpAsync", StringComparison.Ordinal);
        Assert.True(pumpStart >= 0, "stderr pump not found in SuperviseCoreAsync");
        var pumpEnd = supervise.IndexOf("var progressParser", pumpStart, StringComparison.Ordinal);
        Assert.True(pumpEnd > pumpStart, "stderr pump region terminator not found");
        var pumpRegion = supervise.Substring(pumpStart, pumpEnd - pumpStart);
        Assert.Contains("runLog.Enqueue(line)", pumpRegion);
        Assert.Contains("RunLogTailCapacity", pumpRegion);
        Assert.DoesNotContain("runLog.Add(line)", pumpRegion);

        // No other unbounded append to the run log remains in the method.
        Assert.DoesNotContain("runLog.Add(", supervise);
    }

    // ------------------------------------------------------------------
    // Harness (mirrors RestreamWave4Tests.TrackingProcessManager: same
    // lifecycle — EnableRaisingEvents before start, dispose on exit).
    // ------------------------------------------------------------------

    private sealed class TrackingProcessManager447 : IProcessManager
    {
        private readonly ConcurrentDictionary<int, Process> _processes = new();

        public Task<Process> StartProcessAsync(ProcessStartInfo startInfo, CancellationToken ct = default)
        {
            var process = new Process { StartInfo = startInfo };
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

            _processes[process.Id] = process;
            return Task.FromResult(process);
        }

        public IReadOnlyList<ProcessInfo> GetActiveProcesses() =>
            _processes.Values.Select(p => new ProcessInfo(p.Id, p.ProcessName, p.StartTime, true)).ToList();

        public Task KillProcessAsync(int processId, CancellationToken ct = default)
        {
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

    private static string ExtractMethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"method '{signature}' not found");
        var openBrace = source.IndexOf('{', start);
        Assert.True(openBrace >= 0, $"method '{signature}' has no body opening brace");

        var depth = 0;
        for (var i = openBrace; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}') { depth--; if (depth == 0) return source.Substring(openBrace, i - openBrace + 1); }
        }

        Assert.Fail($"method '{signature}' body never closes");
        return string.Empty;
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 12 && dir != null; i++)
            {
                if (File.Exists(Path.Combine(
                        dir.FullName, "VyralBot/src/VyralBot.Integrations/Restream/RestreamEngine.cs")))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        return null;
    }
}
