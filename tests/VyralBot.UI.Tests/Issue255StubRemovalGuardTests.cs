using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression guard for KI-18 / issue #255: the inert stub
/// TriggerEngine/ActionDispatcher/ActionContext set was removed (its event
/// handler matched nothing, ActiveTriggerCount was hard-set to 0, and
/// ActionDispatcher only simulated work with Task.Delay(100)). Real trigger/action
/// behaviour lives in the Workflows engine, so these pins stop the stubs —
/// or their DI/boot wiring — from creeping back:
///
///  1. The five stub source files do not exist.
///  2. No assembled VyralBot.Core type carries the stub names.
///  3. No .cs file under VyralBot/src references the stub types.
///  4. App.xaml.cs has no stub usings, DI registrations, or boot start.
///  5. The live DI/startup docs no longer list the stubs as services.
///  6. (#275 follow-ups, #278) The repro_ki18.py probe shipped with #275 stays
///     deleted and /repro_*.py probes are gitignored. (#295) The probe check
///     covers tracked files only (git ls-files --cached), so a developer's
///     local gitignored repro_*.py scratch probe does not fail the guard,
///     while a committed/staged probe still does. (#310) A successful but
///     empty ls-files result fails the guard instead of passing vacuously.
///  7. (#278) interfaces.md has no orphan empty table header left by the
///     deleted Action/Trigger rows.
///  8. (#278) Tombstone docs attribute the Task.Delay(100) simulation to
///     ActionDispatcher (not TriggerEngine, which was log-only TODO).
/// </summary>
public class Issue255StubRemovalGuardTests
{
    private const string AnchorRelativePath =
        "VyralBot/src/VyralBot.UI/App.xaml.cs";

    private static readonly string[] StubSourceFiles =
    {
        "VyralBot/src/VyralBot.Core/Services/TriggerEngine/TriggerEngine.cs",
        "VyralBot/src/VyralBot.Core/Services/TriggerEngine/ITriggerEngine.cs",
        "VyralBot/src/VyralBot.Core/Services/ActionDispatcher/ActionDispatcher.cs",
        "VyralBot/src/VyralBot.Core/Services/ActionDispatcher/IActionDispatcher.cs",
        "VyralBot/src/VyralBot.Core/Models/ActionContext.cs",
    };

    private static readonly string[] StubTypeNames =
    {
        "TriggerEngine",
        "ITriggerEngine",
        "ActionDispatcher",
        "IActionDispatcher",
        "ActionContext",
    };

    [Theory]
    [InlineData("VyralBot/src/VyralBot.Core/Services/TriggerEngine/TriggerEngine.cs")]
    [InlineData("VyralBot/src/VyralBot.Core/Services/TriggerEngine/ITriggerEngine.cs")]
    [InlineData("VyralBot/src/VyralBot.Core/Services/ActionDispatcher/ActionDispatcher.cs")]
    [InlineData("VyralBot/src/VyralBot.Core/Services/ActionDispatcher/IActionDispatcher.cs")]
    [InlineData("VyralBot/src/VyralBot.Core/Models/ActionContext.cs")]
    public void StubSourceFile_DoesNotExist(string relative)
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

        Assert.False(File.Exists(path),
            $"Inert KI-18 stub file must stay deleted: {relative}");
    }

    [Fact]
    public void CoreAssembly_HasNoStubTypes()
    {
        var core = Assembly.Load("VyralBot.Core");

        foreach (var fullName in new[]
        {
            "VyralBot.Core.Services.TriggerEngine.TriggerEngine",
            "VyralBot.Core.Services.TriggerEngine.ITriggerEngine",
            "VyralBot.Core.Services.ActionDispatcher.ActionDispatcher",
            "VyralBot.Core.Services.ActionDispatcher.IActionDispatcher",
            "VyralBot.Core.Models.ActionContext",
        })
        {
            Assert.Null(core.GetType(fullName));
        }
    }

    [Fact]
    public void NoSourceFile_UnderSrc_ReferencesStubTypes()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        var srcDir = Path.Combine(root, "VyralBot", "src");

        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories))
        {
            var normalized = file.Replace(Path.DirectorySeparatorChar, '/');
            if (normalized.Contains("/bin/") || normalized.Contains("/obj/"))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            foreach (var name in StubTypeNames)
            {
                if (text.Contains(name, StringComparison.Ordinal))
                {
                    offenders.Add($"{Path.GetRelativePath(root, file)} references {name}");
                }
            }
        }

        Assert.True(offenders.Count == 0,
            "Stub type references remain in src/: " + string.Join(", ", offenders));
    }

    [Fact]
    public void AppXamlCs_HasNoStubUsingRegistrationOrBootStart()
    {
        var source = ReadRepoFile("VyralBot/src/VyralBot.UI/App.xaml.cs");

        Assert.DoesNotContain("using VyralBot.Core.Services.ActionDispatcher;", source);
        Assert.DoesNotContain("using VyralBot.Core.Services.TriggerEngine;", source);
        Assert.DoesNotContain("AddSingleton<IActionDispatcher, ActionDispatcher>()", source);
        Assert.DoesNotContain("AddSingleton<ITriggerEngine, TriggerEngine>()", source);
        Assert.DoesNotContain("GetRequiredService<ITriggerEngine>()", source);
    }

    [Theory]
    [InlineData("VyralBot/docs/application/app-entry.md", "`ITriggerEngine`")]
    [InlineData("VyralBot/docs/application/app-entry.md", "`IActionDispatcher`")]
    [InlineData("VyralBot/docs/architecture/dependency-injection.md", "| `ITriggerEngine` |")]
    [InlineData("VyralBot/docs/architecture/dependency-injection.md", "| `IActionDispatcher` |")]
    [InlineData("VyralBot/AppDocs/architecture/startup-lifecycle.md", "start `ITriggerEngine`")]
    [InlineData("VyralBot/AppDocs/architecture/event-bus.md", "currently inert")]
    public void LiveDocs_DoNotListStubsAsPresent(string relative, string forbidden)
    {
        var source = ReadRepoFile(relative);

        Assert.DoesNotContain(forbidden, source);
    }

    [Fact]
    public void ReproProbe_StaysDeleted_AndProbesAreGitignored()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);

        AssertNoCommittedReproProbes(root);

        var gitignore = ReadRepoFile(".gitignore");
        Assert.Contains("/repro_*.py", gitignore);
    }

    // (#295) The probe guard must look at tracked files only: a developer's
    // legitimate local repro_*.py scratch probe is gitignored (see
    // .gitignore) and must not fail the guard, while a committed or staged
    // (force-added) probe still must. git ls-files --cached lists exactly
    // the tracked set; when git is unavailable (e.g. a source tarball) the
    // strict filesystem check remains so the guard is never vacuous.
    // (#310) A successful-but-empty ls-files result (exit 0, no output —
    // e.g. a repo with an empty index) is NOT the tracked set of this repo:
    // it must fail the guard outright instead of vacuously passing with
    // "no tracked probes". Only a null result (git unavailable / not a
    // worktree) takes the strict filesystem fallback below.
    private static void AssertNoCommittedReproProbes(string root)
    {
        var tracked = GetTrackedFiles(root);
        if (tracked is not null)
        {
            Assert.True(tracked.Count > 0,
                $"git ls-files --cached returned no tracked files at '{root}' — empty output must fail the repro-probe guard, not vacuously pass it (#310).");
            var trackedProbes = FindTrackedReproProbes(tracked);
            Assert.True(
                !trackedProbes.Any(p => p.Equals("repro_ki18.py", StringComparison.OrdinalIgnoreCase)),
                "repro_ki18.py was a #255 reproduction probe shipped by #275; it must stay deleted (#278)");
            Assert.True(trackedProbes.Count == 0,
                "Reproduction probes must not be committed at the repo root: " + string.Join(", ", trackedProbes));
            return;
        }

        Assert.False(File.Exists(Path.Combine(root, "repro_ki18.py")),
            "repro_ki18.py was a #255 reproduction probe shipped by #275; it must stay deleted (#278)");

        var probesAtRoot = Directory.EnumerateFiles(root, "repro_*.py", SearchOption.TopDirectoryOnly).ToList();
        Assert.True(probesAtRoot.Count == 0,
            "Reproduction probes must not be committed at the repo root: " + string.Join(", ", probesAtRoot));
    }

    [Theory]
    [InlineData("repro_ki18.py", true)]
    [InlineData("repro_anything.py", true)]
    [InlineData("REPRO_SCRATCH.PY", true)]
    [InlineData("repro_.py", true)]
    [InlineData("docs/repro_x.py", false)]
    [InlineData("sub\\repro_x.py", false)]
    [InlineData("repro_x.py.bak", false)]
    [InlineData("myrepro_x.py", false)]
    [InlineData("readme.py", false)]
    public void IsTopLevelReproProbe_MatchesRootReproPyPatternOnly(string relativePath, bool expected)
    {
        Assert.Equal(expected, IsTopLevelReproProbe(relativePath));
    }

    [Fact]
    public void TrackedReproProbes_Filter_FlagsTrackedRootProbes()
    {
        var flagged = FindTrackedReproProbes(new[]
        {
            "repro_ki18.py",
            "VyralBot/src/VyralBot.sln",
            "tests/VyralBot.UI.Tests/Issue255StubRemovalGuardTests.cs",
            "docs/repro_x.py",
        });

        Assert.Equal(new[] { "repro_ki18.py" }, flagged);
    }

    [Fact]
    public void GitignoredScratchProbeAtRoot_DoesNotFailGuard()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);

        // Unique name so a developer's own scratch probes never collide.
        var scratchName = $"repro_295_guard_scratch_{Guid.NewGuid():N}.py";
        var scratchPath = Path.Combine(root, scratchName);
        try
        {
            File.WriteAllText(scratchPath, "# gitignored scratch probe staged by the #295 guard test\n");

            // Premise: the file really is gitignored local scratch, and the
            // old filesystem enumeration WOULD have flagged it — without
            // both, this test would pass vacuously.
            Assert.NotNull(TryRunGit(root, "check-ignore", "-q", "--", scratchName));
            Assert.Contains(
                scratchPath,
                Directory.EnumerateFiles(root, "repro_*.py", SearchOption.TopDirectoryOnly));

            // The tracked set excludes it, so the guard passes while the
            // scratch probe is present.
            var tracked = GetTrackedFiles(root);
            Assert.True(tracked is not null && tracked.Count > 0,
                "git ls-files unavailable or empty — cannot verify the #295 tracked-files guard path in this environment (#310).");
            Assert.DoesNotContain(scratchName, tracked!, StringComparer.OrdinalIgnoreCase);
            AssertNoCommittedReproProbes(root);
        }
        finally
        {
            if (File.Exists(scratchPath))
            {
                File.Delete(scratchPath);
            }
        }
    }

    // (#310) Empty `git ls-files --cached` output must not pass the guard
    // vacuously: a git repo with an empty index exits 0 with no output, the
    // tracked list is empty, and "no tracked probes" would otherwise pass
    // without checking anything — even with repro_ki18.py sitting at the root.
    [Fact]
    public void EmptyLsFilesOutput_DoesNotVacuouslyPassGuard()
    {
        var fakeRoot = Path.Combine(Path.GetTempPath(), $"vyral_empty_repo_{Guid.NewGuid():N}");
        Directory.CreateDirectory(fakeRoot);
        try
        {
            Assert.True(TryRunGit(fakeRoot, "init", "-q") is not null,
                "git init failed in the fake root — cannot stage the #310 empty-ls-files scenario.");

            // Premise: ls-files succeeds (exit 0) but returns nothing.
            var tracked = GetTrackedFiles(fakeRoot);
            Assert.True(tracked is not null && tracked.Count == 0,
                "Premise failed: expected a successful but empty git ls-files --cached in the fake root.");

            // Empty tracked output alone must already fail the guard...
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(
                () => AssertNoCommittedReproProbes(fakeRoot));

            // ...and it still must when a probe is present at the root.
            File.WriteAllText(Path.Combine(fakeRoot, "repro_ki18.py"), "# staged by the #310 vacuity test\n");

            Assert.ThrowsAny<Xunit.Sdk.XunitException>(
                () => AssertNoCommittedReproProbes(fakeRoot));
        }
        finally
        {
            try { Directory.Delete(fakeRoot, recursive: true); }
            catch (IOException) { /* best-effort temp cleanup */ }
            catch (UnauthorizedAccessException) { /* best-effort temp cleanup */ }
        }
    }

    [Fact]
    public void InterfacesDoc_HasNoOrphanEmptyTableHeader()
    {
        var lines = ReadRepoFile("VyralBot/docs/services/interfaces.md")
            .Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .ToArray();

        var offenders = new List<string>();
        for (var i = 0; i + 2 < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith("|", StringComparison.Ordinal)
                && IsTableSeparatorRow(lines[i + 1])
                && !lines[i + 2].TrimStart().StartsWith("|", StringComparison.Ordinal))
            {
                offenders.Add($"interfaces.md:{i + 1} header row is followed by a separator and then no data rows");
            }
        }

        Assert.True(offenders.Count == 0,
            "Orphan empty table header(s) remain: " + string.Join("; ", offenders));
    }

    [Theory]
    [InlineData("VyralBot/docs/services/action-dispatcher.md")]
    [InlineData("VyralBot/docs/services/trigger-engine.md")]
    [InlineData("VyralBot/AppDocs/chat-features/conditional-rules.md")]
    [InlineData("VyralBot/AppDocs/reference/known-issues.md")]
    public void TombstoneDocs_AttributeTaskDelaySimulationToActionDispatcher(string relative)
    {
        var source = ReadRepoFile(relative);

        // It was ActionDispatcher that simulated work with Task.Delay(100);
        // TriggerEngine's handler was a log-only TODO (#278).
        Assert.DoesNotContain("`TriggerEngine` simulated", source);
        Assert.DoesNotContain("`TriggerEngine` only simulated", source);
        Assert.Contains("Task.Delay(100)", source);
        Assert.True(
            Regex.IsMatch(source, "`ActionDispatcher`[^\\n]{0,80}simulat"),
            $"{relative} must attribute the Task.Delay(100) simulation to ActionDispatcher");
    }

    private static bool IsTopLevelReproProbe(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/');
        return !normalized.Contains('/')
            && normalized.StartsWith("repro_", StringComparison.OrdinalIgnoreCase)
            && normalized.EndsWith(".py", StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> FindTrackedReproProbes(IEnumerable<string> trackedRelativePaths)
    {
        return trackedRelativePaths.Where(IsTopLevelReproProbe).ToList();
    }

    // Tracked (index) files via `git ls-files -z --cached`, or null when git
    // is unavailable / the directory is not a git worktree. -z keeps unusual
    // filenames unquoted; entries are repo-relative with '/' separators.
    private static List<string>? GetTrackedFiles(string root)
    {
        var output = TryRunGit(root, "ls-files", "-z", "--cached");
        if (output is null)
        {
            return null;
        }

        return output.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    private static string? TryRunGit(string root, params string[] arguments)
    {
        try
        {
            var startInfo = new ProcessStartInfo("git")
            {
                WorkingDirectory = root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0 ? output : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            _ = ex.Message;
            return null;
        }
    }

    private static bool IsTableSeparatorRow(string line)
    {
        var trimmed = line.Trim();
        return trimmed.StartsWith("|", StringComparison.Ordinal)
               && trimmed.Contains("---")
               && trimmed.All(c => c == '|' || c == '-' || c == ':' || c is ' ' or '\t');
    }

    private static string ReadRepoFile(string relative)
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"Expected file at {path}");
        return File.ReadAllText(path);
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 12 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, AnchorRelativePath.Replace('/', Path.DirectorySeparatorChar));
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
