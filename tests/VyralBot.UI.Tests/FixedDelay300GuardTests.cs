using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #228 (scout round-11 deferral): no test may use the fixed
/// ~300ms <c>Task.Delay(300)</c> wait that flakes under parallel load.
/// Waits must be signal/deadline polls (TCS signals, gated handlers, or
/// bounded condition polls) as in the #212/#199 deflakes. The 300ms
/// sites present when this guard landed were converted case by case:
/// positive conditions became bounded polls; negative assertions became
/// sentinel-based (FIFO/positive-control ordering) or synchronous
/// (handlers whose decision is made before the invoke returns).
/// </summary>
public class FixedDelay300GuardTests
{
    private static readonly Regex FixedDelay300 = new(
        @"Task\.Delay\(\s*(300|TimeSpan\.FromMilliseconds\(\s*300\s*\))\s*\)",
        RegexOptions.Compiled);

    [Fact]
    public void NoTestUsesFixedTaskDelay300()
    {
        var root = FindRepoRoot();
        Assert.True(root is not null, "could not locate repo root (VyralBot/src) from " + AppContext.BaseDirectory);

        var testsDir = Path.Combine(root!, "tests", "VyralBot.UI.Tests");
        Assert.True(Directory.Exists(testsDir), $"test source dir not found: {testsDir}");

        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(testsDir, "*.cs", SearchOption.AllDirectories))
        {
            // This guard names the banned pattern in its own regex/comment.
            if (string.Equals(Path.GetFileName(file), nameof(FixedDelay300GuardTests) + ".cs", StringComparison.Ordinal))
                continue;

            var normalized = file.Replace('\\', '/');
            if (normalized.Contains("/bin/") || normalized.Contains("/obj/"))
                continue;

            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (FixedDelay300.IsMatch(lines[i]))
                    violations.Add($"{Path.GetRelativePath(root!, file)}:{i + 1}: {lines[i].Trim()}");
            }
        }

        Assert.True(violations.Count == 0,
            "fixed 300ms Task.Delay wait(s) in tests (issue #228) — replace with a signal/deadline poll:\n"
            + string.Join("\n", violations));
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, "VyralBot/src/VyralBot.Integrations/Discord/DiscordService.cs");
                if (File.Exists(candidate))
                    return dir.FullName;

                dir = dir.Parent;
            }
        }

        return null;
    }
}
