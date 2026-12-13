using System;
using System.Collections.Generic;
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
///     deleted and /repro_*.py probes are gitignored.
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

        Assert.False(File.Exists(Path.Combine(root, "repro_ki18.py")),
            "repro_ki18.py was a #255 reproduction probe shipped by #275; it must stay deleted (#278)");

        var probesAtRoot = Directory.EnumerateFiles(root, "repro_*.py", SearchOption.TopDirectoryOnly).ToList();
        Assert.True(probesAtRoot.Count == 0,
            "Reproduction probes must not be committed at the repo root: " + string.Join(", ", probesAtRoot));

        var gitignore = ReadRepoFile(".gitignore");
        Assert.Contains("/repro_*.py", gitignore);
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
