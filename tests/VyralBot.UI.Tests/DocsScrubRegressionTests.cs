using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression guard for the docs scrub sweep (issue #118). Pins the four
/// held follow-ups so they do not drift back:
///
///  1. No stale references to the deleted WebView2EnvironmentManager remain
///     in live docs, the historical docs that were scrubbed, or the
///     tools/context-db seed script. (The frozen _backup_before_fixes
///     snapshot and WebView2PrewarmRegressionTests deliberately keep the
///     name and are out of scope here.)
///  2. discord-bot-runtime.md describes publishing via the
///     SafePublishAsync helper (#60), not inline PublishAsync calls.
///  3. No stray '&lt;' characters at line starts in flow-editor-canvas.md /
///     interfaces.md (merge-artifact remnants from the #68 rebase).
///  4. event-system.md lists CurrencyRewardRedeemedEvent among Core events.
/// </summary>
public class DocsScrubRegressionTests
{
    private const string AnchorRelativePath =
        "VyralBot/src/VyralBot.UI/App.xaml.cs";

    private static readonly string[] WebViewDocsOrScripts =
    {
        "VyralAppReview1.md",
        "VyralBot/updated_performance_upgrade.md",
        "VyralBot/KICK_CHAT_SYSTEM_COMPREHENSIVE_AUDIT.md",
        "VyralBot/KICKLIB_MIGRATION_PLAN.md",
        "VyralBot/tools/context-db/populate_all.py",
    };

    [Fact]
    public void NoLiveOrHistoricalDoc_ReferencesDeletedWebView2EnvironmentManager()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);

        var offenders = new List<string>();

        foreach (var dirRelative in new[] { "VyralBot/docs", "VyralBot/AppDocs" })
        {
            var dir = Path.Combine(root, dirRelative.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(dir, "*.md", SearchOption.AllDirectories))
            {
                if (File.ReadAllText(file).Contains("WebView2EnvironmentManager"))
                {
                    offenders.Add(Path.GetRelativePath(root, file));
                }
            }
        }

        foreach (var relative in WebViewDocsOrScripts)
        {
            var file = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(file), $"Expected scrubbed file at {file}");
            if (File.ReadAllText(file).Contains("WebView2EnvironmentManager"))
            {
                offenders.Add(relative);
            }
        }

        Assert.True(offenders.Count == 0,
            "Stale WebView2EnvironmentManager references remain in: " + string.Join(", ", offenders));
    }

    [Fact]
    public void DiscordBotRuntime_DescribesSafePublishAsync_NotInlinePublish()
    {
        var source = ReadRepoFile("VyralBot/docs/services/discord-bot-runtime.md");

        Assert.Contains("SafePublishAsync(evt, eventName)", source);
        Assert.DoesNotContain("inline `IEventBus.PublishAsync`", source);
    }

    [Theory]
    [InlineData("VyralBot/docs/features/flow-editor-canvas.md")]
    [InlineData("VyralBot/docs/services/interfaces.md")]
    [InlineData("VyralBot/docs/services/stream-effects-lights.md")]
    public void ScrubbedDocs_HaveNoStrayAngleBracketAtLineStart(string relative)
    {
        var lines = ReadRepoFile(relative).Split('\n');
        var offenders = lines
            .Select((line, index) => (line, index))
            .Where(x => x.line.StartsWith("<"))
            .Select(x => $"{relative}:{x.index + 1}")
            .ToList();

        Assert.True(offenders.Count == 0,
            "Stray '<' at line start in: " + string.Join(", ", offenders));
    }

    [Fact]
    public void EventSystemDocs_ListCurrencyRewardRedeemedEvent()
    {
        var source = ReadRepoFile("VyralBot/docs/features/event-system.md");

        Assert.Contains("`record CurrencyRewardRedeemedEvent : EventBase`", source);
        Assert.Contains("CurrencyRewardRedeemedEvent.cs", source);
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
