using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Guard for issue #443 (round-24 tech-debt): three dead artifacts removed
/// from the live UI tree —
///  1. DashboardViewModel's zero-stub counter properties
///     (ActiveTriggerCount / TotalActionCount / ConnectedPlatformCount)
///     and the LoadDashboard() method that only zeroed them;
///  2. MainViewModel's NavigateToTriggers / NavigateToActions RelayCommands,
///     whose bodies ended in TODO comments and only set the window Title
///     (their only XAML bindings lived in the stray draft below);
///  3. VyralBot/src/VyralBot.UI/MainWindow.xaml.new, a tracked non-compiled
///     earlier draft of the main window.
/// Real dashboard counts, if ever wanted, must return wired to services
/// with a binding — not as zero stubs. Automation lives behind the
/// Automation/Flow pages, not behind Triggers/Actions nav commands.
/// </summary>
public class Issue443DeadCodeGuardTests
{
    private const string AnchorRelativePath =
        "VyralBot/src/VyralBot.UI/App.xaml.cs";

    // "LoadDashboard()" with parens: DiscordDashboardViewModel's unrelated
    // LoadDashboardDataAsync must not false-positive on the bare prefix.
    private static readonly string[] DeadDashboardSymbols =
    {
        "ActiveTriggerCount",
        "TotalActionCount",
        "ConnectedPlatformCount",
        "LoadDashboard()",
    };

    private static readonly string[] DeadNavSymbols =
    {
        "NavigateToTriggers",
        "NavigateToActions",
    };

    [Fact]
    public void DashboardViewModel_HasNoDeadCounterStubsOrLoadDashboard()
    {
        var source = ReadRepoFile("VyralBot/src/VyralBot.UI/ViewModels/DashboardViewModel.cs");

        foreach (var symbol in DeadDashboardSymbols)
        {
            Assert.DoesNotContain(symbol, source);
        }
    }

    [Fact]
    public void MainViewModel_HasNoDeadTriggersOrActionsNavCommands()
    {
        var source = ReadRepoFile("VyralBot/src/VyralBot.UI/ViewModels/MainViewModel.cs");

        foreach (var symbol in DeadNavSymbols)
        {
            Assert.DoesNotContain(symbol, source);
        }
    }

    [Fact]
    public void StrayMainWindowDraft_Gone_AndCanonicalMainWindow_Remains()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);

        var stray = Path.Combine(root, "VyralBot", "src", "VyralBot.UI", "MainWindow.xaml.new");
        Assert.False(File.Exists(stray),
            "Stray non-compiled MainWindow.xaml.new draft must stay deleted (#443).");

        // Premise: the canonical window the stray duplicated is still there,
        // so the deletion above cannot pass vacuously against a moved tree.
        var canonical = Path.Combine(root, "VyralBot", "src", "VyralBot.UI", "MainWindow.xaml");
        Assert.True(File.Exists(canonical),
            $"Canonical MainWindow.xaml must remain: {canonical}");
    }

    [Fact]
    public void NoSourceFile_UnderSrc_ReferencesDeadSymbols()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        var srcDir = Path.Combine(root, "VyralBot", "src");

        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(srcDir, "*.*", SearchOption.AllDirectories))
        {
            var extension = Path.GetExtension(file);
            if (!extension.Equals(".cs", StringComparison.OrdinalIgnoreCase)
                && !extension.Equals(".xaml", StringComparison.OrdinalIgnoreCase)
                && !extension.Equals(".new", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var normalized = file.Replace(Path.DirectorySeparatorChar, '/');
            if (normalized.Contains("/bin/") || normalized.Contains("/obj/")
                || normalized.Contains("/VerifyBin/"))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            foreach (var symbol in DeadDashboardSymbols.Concat(DeadNavSymbols))
            {
                // This guard test itself lives outside src/, so any hit here
                // is a production reference (binding, declaration, or call).
                if (text.Contains(symbol, StringComparison.Ordinal))
                {
                    offenders.Add($"{Path.GetRelativePath(root, file)} references {symbol}");
                }
            }
        }

        Assert.True(offenders.Count == 0,
            "Dead #443 symbols remain referenced in src/: " + string.Join(", ", offenders));
    }

    [Theory]
    [InlineData("VyralBot/docs/ui/dashboard-viewmodel.md")]
    [InlineData("VyralBot/AppDocs/home/dashboard.md")]
    [InlineData("VyralBot/AppDocs/reference/ui-reference.md")]
    public void LiveDocs_DoNotPresentDeadStubsAsPresent(string relative)
    {
        var source = ReadRepoFile(relative);

        // Docs may mention the removal historically by issue number, but must
        // not list the removed properties/commands as current members.
        Assert.DoesNotContain("`int ActiveTriggerCount`", source);
        Assert.DoesNotContain("`int TotalActionCount`", source);
        Assert.DoesNotContain("`int ConnectedPlatformCount`", source);
        Assert.DoesNotContain("NavigateToTriggersCommand`/`NavigateToActionsCommand` (`MainViewModel.cs", source);
        Assert.DoesNotContain("carries the old counter placeholders", source);
        Assert.DoesNotContain("old counter placeholders remain unbound", source);
        Assert.DoesNotContain("Dead navigation targets with no view behind them: MainViewModel's generated", source);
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
