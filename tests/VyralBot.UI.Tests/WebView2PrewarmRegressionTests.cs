using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression guard for the dead WebView2EnvironmentManager prewarm (issue #46).
///
/// The manager's GetEnvironmentAsync had zero external callers — every WebView2
/// view creates its own CoreWebView2Environment (or calls EnsureCoreWebView2Async
/// with the default) — so the PreWarmAsync call in the App constructor spun up a
/// real browser environment under %LOCALAPPDATA%\VyralBot\WebView2Data on every
/// startup that nothing ever used, and the singleton was never disposed.
/// Startup must not prewarm it, and the manager file must stay deleted.
/// </summary>
public class WebView2PrewarmRegressionTests
{
    private const string ManagerRelativePath =
        "VyralBot/src/VyralBot.UI/Services/WebView2EnvironmentManager.cs";
    private const string AppRelativePath =
        "VyralBot/src/VyralBot.UI/App.xaml.cs";

    [Fact]
    public void AppStartup_DoesNotPrewarmUnusedWebView2Environment()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root (VyralBot/src) from " + AppContext.BaseDirectory);

        var appPath = Path.Combine(root, AppRelativePath);
        Assert.True(File.Exists(appPath), $"Expected source file at {appPath}");
        var appSource = File.ReadAllText(appPath);

        Assert.DoesNotContain("WebView2EnvironmentManager", appSource);
        Assert.DoesNotContain("PreWarmAsync", appSource);
    }

    [Fact]
    public void WebView2EnvironmentManagerFile_DoesNotExist()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root (VyralBot/src) from " + AppContext.BaseDirectory);

        var managerPath = Path.Combine(root, ManagerRelativePath);
        Assert.False(File.Exists(managerPath),
            $"Dead WebView2EnvironmentManager still present at {managerPath} — " +
            "its environment is prewarmed on every startup but never consumed.");
    }

    [Fact]
    public void NoSourceFile_ReferencesWebView2EnvironmentManager()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root (VyralBot/src) from " + AppContext.BaseDirectory);

        var srcDir = Path.Combine(root, "VyralBot/src");
        Assert.True(Directory.Exists(srcDir), $"Expected source tree at {srcDir}");

        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories))
        {
            // Skip build output noise.
            var normalized = file.Replace('\\', '/');
            if (normalized.Contains("/bin/") || normalized.Contains("/obj/") || normalized.Contains("/VerifyBin/"))
            {
                continue;
            }

            if (File.ReadAllText(file).Contains("WebView2EnvironmentManager"))
            {
                offenders.Add(Path.GetRelativePath(root, file));
            }
        }

        Assert.True(offenders.Count == 0,
            "WebView2EnvironmentManager is still referenced by: " + string.Join(", ", offenders));
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 12 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, AppRelativePath);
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
