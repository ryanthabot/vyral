using System;
using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.Integrations.Obs.Engine;
using VyralBot.Integrations.Obs.Hosting;
using VyralBot.UI.ViewModels;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #442: ObsHostViewModel.RestartAsAdmin launched the elevated instance
/// FIRST (Process.Start with Verb "runas") and then called Environment.Exit(0),
/// which skipped App.OnExit entirely. Two defects: (1) the elevated instance
/// raced the single-instance mutex (App.xaml.cs ctor shows "Vyral is already
/// running" and exits, so the restart silently failed), and (2) OnExit's host
/// stop / ProcessManager.KillAllProcessesAsync / log flush never ran, so
/// tracked children (restream ffmpeg, ngrok, embedded obs64) could orphan —
/// violating the zero-orphans rule.
/// Fix (mirrors SettingsViewModel.RestartApplication / App.PendingRestart):
/// RestartAsAdmin sets App.PendingElevatedRestart and calls
/// Application.Current.Shutdown(); App.OnExit spawns the run-as variant only
/// as its LAST deferred step, after mutex release + cleanup, logging a
/// declined UAC prompt (ERROR_CANCELLED) instead of throwing.
/// Pins cover the source shape; the behavioural tests cover the flag/guard
/// wiring. Under xunit Application.Current is null, so Shutdown() is a no-op —
/// which is exactly what lets the behavioural tests run to completion and
/// proves no Environment.Exit kills the test process from this path.
/// </summary>
public class Issue442ElevatedRestartTests : IDisposable
{
    // The ObsWindowHostService each behaviour test builds (xunit disposes the
    // test class after every test).
    private ObsWindowHostService? _host;

    public void Dispose() => _host?.Dispose();
    // ── Source pins ──────────────────────────────────────────────────────

    [Fact]
    public void RestartAsAdmin_NoEnvironmentExit_SetsFlagBeforeShutdown_SourcePin()
    {
        var source = ReadSource("VyralBot/src/VyralBot.UI/ViewModels/ObsHostViewModel.cs");
        // Strip // comments: the fix's rationale comments legitimately mention
        // the old Environment.Exit — the pin must judge code, not prose.
        var body = StripLineComments(ExtractMethodBody(source, "private void RestartAsAdmin()"));

        // The whole point of #442: this path must never hard-kill the process
        // and must never spawn the elevated instance itself (spawn lives only
        // in App.OnExit's deferred block).
        Assert.DoesNotContain("Environment.Exit", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Process.Start", body, StringComparison.Ordinal);

        // Graceful-shutdown shape, mirrored from SettingsViewModel.RestartApplication.
        Assert.Contains("App.PendingElevatedRestart = true;", body, StringComparison.Ordinal);
        Assert.Contains("Shutdown()", body, StringComparison.Ordinal);

        // Flag must be set BEFORE shutdown starts, or OnExit could observe a
        // false flag and skip the elevated spawn entirely.
        var flagSet = body.IndexOf("App.PendingElevatedRestart = true;", StringComparison.Ordinal);
        var shutdown = body.IndexOf("Shutdown()", StringComparison.Ordinal);
        Assert.True(flagSet >= 0 && shutdown > flagSet,
            "PendingElevatedRestart must be set before Application.Current.Shutdown()");

        // Double-click/double-invocation guard, same idea as RestartApplication's
        // PendingRestart check.
        Assert.Contains("App.PendingRestart || App.PendingElevatedRestart", body, StringComparison.Ordinal);
    }

    [Fact]
    public void AppOnExit_ElevatedSpawn_OnlyAfterMutexReleaseAndCleanup_SourcePin()
    {
        var source = ReadSource("VyralBot/src/VyralBot.UI/App.xaml.cs");

        // The flag consumed by OnExit must exist as a public App-level property
        // (the mirror of PendingRestart the VM sets).
        Assert.Contains("public static bool PendingElevatedRestart { get; set; }", source, StringComparison.Ordinal);

        var onExit = ExtractMethodBody(source, "protected override void OnExit(ExitEventArgs e)");

        // Locate the elevated spawn branch inside OnExit.
        var spawnIdx = onExit.IndexOf("if (PendingElevatedRestart)", StringComparison.Ordinal);
        Assert.True(spawnIdx >= 0, "OnExit must consume PendingElevatedRestart in its deferred restart block");

        // The race that made the old code fail: the elevated instance could be
        // started while the old one still owned the mutex. The spawn must come
        // AFTER the mutex release/dispose…
        var mutexRelease = onExit.IndexOf("_instanceMutex?.ReleaseMutex()", StringComparison.Ordinal);
        Assert.True(mutexRelease >= 0 && mutexRelease < spawnIdx,
            "elevated spawn must happen after the single-instance mutex is released");

        // …and after the cleanup that the old Environment.Exit(0) skipped:
        // host stop (background services) and the zero-orphans process kill.
        var hostStop = onExit.IndexOf("_host!.StopAsync(", StringComparison.Ordinal);
        Assert.True(hostStop >= 0 && hostStop < spawnIdx,
            "elevated spawn must happen after the host (and background services) stopped");

        var killAll = onExit.IndexOf("processManager.KillAllProcessesAsync()", StringComparison.Ordinal);
        Assert.True(killAll >= 0 && killAll < spawnIdx,
            "elevated spawn must happen after ProcessManager.KillAllProcessesAsync (zero-orphans)");

        // The spawn itself: runas variant of the same executable, wrapped so a
        // UAC decline (ERROR_CANCELLED = 1223) or any other failure is logged
        // and never faults the exit path.
        var spawnBlock = ExtractBlockAt(onExit, spawnIdx, "if (PendingElevatedRestart)");
        Assert.Contains("Verb = \"runas\"", spawnBlock, StringComparison.Ordinal);
        Assert.Contains("NativeErrorCode == 1223", spawnBlock, StringComparison.Ordinal);
        Assert.Contains("Failed to schedule the elevated application restart", spawnBlock, StringComparison.Ordinal);

        // Elevated restart takes precedence over a plain PendingRestart spawn
        // (they are mutually exclusive intents; elevated must not be shadowed).
        var plainBranch = onExit.IndexOf("else if (PendingRestart)", StringComparison.Ordinal);
        Assert.True(plainBranch > spawnIdx,
            "the plain PendingRestart spawn must be the else-branch after the elevated one");
    }

    [Fact]
    public void RestartApplication_SettingsBehaviourUnchanged_SourcePin()
    {
        // AC: Settings → Restart App behaviour must stay exactly as before.
        var source = ReadSource("VyralBot/src/VyralBot.UI/ViewModels/SettingsViewModel.cs");
        var body = ExtractMethodBody(source, "private void RestartApplication()");

        Assert.Contains("App.PendingRestart = true;", body, StringComparison.Ordinal);
        Assert.Contains("Shutdown()", body, StringComparison.Ordinal);
        Assert.DoesNotContain("PendingElevatedRestart", body, StringComparison.Ordinal);
    }

    // ── Behaviour (flag + guard wiring; Application.Current is null here) ─

    [Fact]
    public void RestartAsAdmin_SetsElevatedFlag_AndKeepsProcessAlive()
    {
        var previous = App.PendingElevatedRestart;
        App.PendingElevatedRestart = false;
        try
        {
            using var vm = NewViewModel(this);
            vm.NeedsAdminRestart = true;

            vm.RestartAsAdminCommand.Execute(null);

            // The flag OnExit consumes is armed…
            Assert.True(App.PendingElevatedRestart,
                "RestartAsAdmin must arm App.PendingElevatedRestart for OnExit's deferred elevated spawn");
            Assert.Equal("Shutting down and restarting Vyral as administrator…", vm.StatusNote);

            // …and reaching this line at all proves the command did NOT call
            // Environment.Exit(0): the old implementation would have killed the
            // test process right here.
        }
        finally
        {
            App.PendingElevatedRestart = previous;
        }
    }

    [Fact]
    public void RestartAsAdmin_DoubleInvocation_IsGuardedByPendingFlag()
    {
        var previous = App.PendingElevatedRestart;
        App.PendingElevatedRestart = false;
        try
        {
            using var vm = NewViewModel(this);
            vm.NeedsAdminRestart = true;

            vm.RestartAsAdminCommand.Execute(null);
            Assert.True(App.PendingElevatedRestart);

            // Second click while the restart is in flight must be a no-op —
            // it must not re-run the command body (StatusNote stays cleared).
            vm.StatusNote = null;
            vm.RestartAsAdminCommand.Execute(null);
            Assert.Null(vm.StatusNote);
            Assert.True(App.PendingElevatedRestart);
        }
        finally
        {
            App.PendingElevatedRestart = previous;
        }
    }

    [Fact]
    public void RestartAsAdmin_WhenAnotherRestartInFlight_DoesNotArmElevatedFlag()
    {
        var previousElevated = App.PendingElevatedRestart;
        App.PendingElevatedRestart = false;
        try
        {
            using var vm = NewViewModel(this);
            vm.NeedsAdminRestart = true;

            // A plain Settings "Restart App" shutdown is already in flight —
            // the elevated action must defer to it, not double-arm a spawn.
            // (App.PendingRestart is the same static flag SettingsViewModel sets.)
            App.PendingRestart = true;
            try
            {
                vm.RestartAsAdminCommand.Execute(null);
                Assert.False(App.PendingElevatedRestart);
                Assert.Null(vm.StatusNote);
            }
            finally
            {
                App.PendingRestart = false;
            }
        }
        finally
        {
            App.PendingElevatedRestart = previousElevated;
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static ObsHostViewModel NewViewModel(Issue442ElevatedRestartTests owner)
    {
        var root = Path.Combine(Path.GetTempPath(), "vyral-442-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var locator = new ObsInstallLocator(root);
        var host = new ObsWindowHostService(
            locator,
            hostMutexName: "VyralTest_ElevatedRestart_" + Guid.NewGuid().ToString("N"));
        owner._host = host;
        return new ObsHostViewModel(
            host,
            locator,
            new ObsAcquisitionService(locator),
            new Wave2TestDataService(),
            NullLogger<ObsHostViewModel>.Instance);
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
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return source.Substring(openBrace, i - openBrace + 1);
            }
        }
        Assert.Fail($"method '{signature}' body never closes");
        return string.Empty;
    }

    /// <summary>Extracts the brace block that opens at/after <paramref name="fromIndex"/> for the given branch head.</summary>
    private static string ExtractBlockAt(string source, int fromIndex, string branchHead)
    {
        var head = source.IndexOf(branchHead, fromIndex, StringComparison.Ordinal);
        Assert.True(head >= 0, $"branch '{branchHead}' not found at/after {fromIndex}");
        var openBrace = source.IndexOf('{', head);
        Assert.True(openBrace >= 0, $"branch '{branchHead}' has no body opening brace");

        var depth = 0;
        for (var i = openBrace; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return source.Substring(openBrace, i - openBrace + 1);
            }
        }
        Assert.Fail($"branch '{branchHead}' body never closes");
        return string.Empty;
    }

    private static string StripLineComments(string source)
    {
        var lines = source.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var idx = lines[i].IndexOf("//", StringComparison.Ordinal);
            if (idx >= 0)
            {
                lines[i] = lines[i].Substring(0, idx);
            }
        }
        return string.Join('\n', lines);
    }

    private static string ReadSource(string relativePath)
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException("Could not locate repo root from " + AppContext.BaseDirectory);
        return File.ReadAllText(Path.Combine(root, relativePath));
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                if (File.Exists(Path.Combine(dir.FullName, "VyralBot/src/VyralBot.UI/App.xaml.cs")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return null;
    }
}
