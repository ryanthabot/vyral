using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Guard for issue #503 (round-34 tech-debt): WebhooksController.ProcessChatMessage
/// (~175 lines, formerly at WebhooksController.cs:573-747) is dead code.
/// Kick real-time chat arrives via Pusher in KickService while webhooks carry
/// platform events; the "chat.message.sent" switch case explicitly ignores
/// chat messages ("ignoring - using Pusher WebSocket"), so the method had no
/// caller anywhere in src or tests. It was also the file's most brittle
/// parser (bare GetInt32()/GetBoolean() on sender/reply/badge/emote fields),
/// unlike the kind-agnostic idp.ToString() the live follow/unfollow paths use.
///
/// If chat-via-webhook is ever re-enabled, it must be re-added live with
/// tolerant parsing — not by resurrecting this copy. YouTubeChatService's
/// unrelated ProcessChatMessageAsync is a different method and must not
/// false-positive: the forbidden token is "ProcessChatMessage(" (open paren
/// immediately after), which ProcessChatMessageAsync( does not contain.
/// </summary>
public class Issue503DeadProcessChatMessageGuardTests
{
    private const string AnchorRelativePath =
        "VyralBot/src/VyralBot.UI/App.xaml.cs";

    private const string ControllerRelativePath =
        "VyralBot/src/VyralBot.Api/Controllers/WebhooksController.cs";

    // Open paren immediately after the name: matches the declaration and any
    // call site of the dead method, but NOT YouTube's ProcessChatMessageAsync.
    private const string DeadSymbol = "ProcessChatMessage(";

    [Fact]
    public void WebhooksController_HasNoDeadProcessChatMessage()
    {
        var source = ReadRepoFile(ControllerRelativePath);

        Assert.DoesNotContain(DeadSymbol, source);
    }

    [Fact]
    public void WebhooksController_ChatStillIgnoredViaPusher_AndLiveSiblingsRemain()
    {
        var source = ReadRepoFile(ControllerRelativePath);

        // Premises: the deletion above cannot pass vacuously against a moved
        // or gutted controller. The chat.message.sent case must still be the
        // explicit Pusher ignore, and every live sibling Process* method the
        // switch dispatches to must still be present.
        Assert.Contains("case \"chat.message.sent\":", source);
        Assert.Contains("ignoring - using Pusher WebSocket", source);
        Assert.Contains("ProcessFollowAsync", source);
        Assert.Contains("ProcessUnfollowAsync", source);
        Assert.Contains("ProcessSubscriptionAsync", source);
        Assert.Contains("ProcessSubscriptionGiftAsync", source);
        Assert.Contains("ProcessLivestreamStatusAsync", source);
        Assert.Contains("ProcessModerationBanAsync", source);
        Assert.Contains("ProcessGiftAsync", source);
    }

    [Fact]
    public void NoSourceFile_UnderSrc_ReferencesDeadProcessChatMessage()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        var srcDir = Path.Combine(root, "VyralBot", "src");

        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories))
        {
            var normalized = file.Replace(Path.DirectorySeparatorChar, '/');
            if (normalized.Contains("/bin/") || normalized.Contains("/obj/")
                || normalized.Contains("/VerifyBin/"))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            // This guard test itself lives outside src/, so any hit here is a
            // production declaration or call. "ProcessChatMessage(" does not
            // match YouTubeChatService.ProcessChatMessageAsync(.
            if (text.Contains(DeadSymbol, StringComparison.Ordinal))
            {
                offenders.Add($"{Path.GetRelativePath(root, file)} references {DeadSymbol}");
            }
        }

        Assert.True(offenders.Count == 0,
            "Dead #503 symbol remains referenced in src/: " + string.Join(", ", offenders));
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
