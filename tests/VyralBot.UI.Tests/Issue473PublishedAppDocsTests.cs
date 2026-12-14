using System;
using System.IO;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #473: the published app (Desktop\Vyral\Vyral.exe) must ship AppDocs
/// next to the exe so DocumentationService.Create() finds it via its
/// exe-relative fallback. Neither the csproj (CopyToOutputDirectory) nor
/// publish-exe.ps1 copied AppDocs, so the published Documentation page
/// errored (or served a stale manually-copied folder forever).
/// </summary>
public class Issue473PublishedAppDocsTests
{
    private const string AnchorRelativePath =
        "VyralBot/src/VyralBot.UI/App.xaml.cs";

    [Fact]
    public void Csproj_ShipsAppDocsToOutputDirectory()
    {
        var csproj = ReadRepoFile("VyralBot/src/VyralBot.UI/VyralBot.UI.csproj");

        // Mirrors the BrowserSource pattern: None files outside the project
        // cone linked under AppDocs/ and copied to output on publish/build.
        Assert.Contains("AppDocs", csproj);
        Assert.Contains("LinkBase=\"AppDocs\"", csproj);
        Assert.Contains("CopyToOutputDirectory", csproj);
    }

    [Fact]
    public void PublishScript_ShipsOrRefreshesAppDocsInLiveFolder()
    {
        var script = ReadRepoFile("publish-exe.ps1");

        // The script must ensure Desktop\Vyral\AppDocs is refreshed from the
        // repo (source of truth), not merely whatever loose files staging
        // happened to carry — PublishSingleFile can elide loose content.
        Assert.Contains("AppDocs", script);
    }

    [Fact]
    public void RepoAppDocs_ExistsWithManifest()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);

        var manifest = Path.Combine(root, "VyralBot", "AppDocs", "appdocs.json");
        Assert.True(File.Exists(manifest), $"Expected AppDocs manifest at {manifest}");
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
