using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Regression guard for issue #65: per-chat-message Information logging.
///
/// Serilog in App.xaml.cs is MinimumLevel.Information() with a plain
/// synchronous WriteTo.File (no async sink), so every Information line is a
/// synchronous file/console flush. Twitch logged each chat message twice at
/// Information on the IRC read loop (OnMessageReceived) and YouTube once per
/// message on the poll thread (ProcessChatMessageAsync) — pure overhead under
/// chat flood, since the same content is already in the chat history store/UI.
///
/// These tests pin the scoped fix: no LogInformation call remains inside
/// either per-message handler (removal or demotion to Debug both satisfy
/// this). Connection-lifecycle / error / warning Information logs elsewhere
/// in the same files are out of scope and must stay.
/// </summary>
public class PerMessageChatLoggingTests
{
    private const string TwitchRelativePath =
        "VyralBot/src/VyralBot.Integrations/Twitch/TwitchService.cs";
    private const string YouTubeRelativePath =
        "VyralBot/src/VyralBot.Integrations/YouTube/YouTubeChatService.cs";

    [Fact]
    public void TwitchMessageHandler_DoesNotLogInformationPerMessage()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);

        var path = Path.Combine(root, TwitchRelativePath);
        Assert.True(File.Exists(path), $"Expected source file at {path}");
        var source = File.ReadAllText(path);

        var block = ExtractMethodBlock(source, "void OnMessageReceived");

        var violations = new List<string>();
        if (block.Contains("LogInformation("))
        {
            violations.Add(
                $"{TwitchRelativePath}: OnMessageReceived (IRC read loop) still logs " +
                "at Information per chat message — each line is a synchronous " +
                "file/console flush against the MinimumLevel.Information() sink.");
        }

        Assert.True(violations.Count == 0,
            "per-message Information logging remains:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void YouTubeMessageHandler_DoesNotLogInformationPerMessage()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);

        var path = Path.Combine(root, YouTubeRelativePath);
        Assert.True(File.Exists(path), $"Expected source file at {path}");
        var source = File.ReadAllText(path);

        var block = ExtractMethodBlock(source, "Task ProcessChatMessageAsync");

        var violations = new List<string>();
        if (block.Contains("LogInformation("))
        {
            violations.Add(
                $"{YouTubeRelativePath}: ProcessChatMessageAsync (poll thread) still logs " +
                "at Information per chat message — each line is a synchronous " +
                "file/console flush against the MinimumLevel.Information() sink.");
        }

        Assert.True(violations.Count == 0,
            "per-message Information logging remains:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void LifecycleAndErrorInformationLogs_RemainInBothFiles()
    {
        // Guard against an over-broad fix: connection lifecycle and
        // error/warning Information logs outside the per-message handlers
        // are explicitly out of scope for #65 and must stay unchanged.
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);

        var twitchPath = Path.Combine(root, TwitchRelativePath);
        Assert.True(File.Exists(twitchPath), $"Expected source file at {twitchPath}");
        var twitch = File.ReadAllText(twitchPath);
        Assert.Contains("LogInformation(", twitch);
        Assert.Contains("LogError(", twitch);

        var youTubePath = Path.Combine(root, YouTubeRelativePath);
        Assert.True(File.Exists(youTubePath), $"Expected source file at {youTubePath}");
        var youTube = File.ReadAllText(youTubePath);
        Assert.Contains("YouTube chat poll loop started", youTube);
        Assert.Contains("LogInformation(", youTube);
    }

    /// <summary>Extracts a method body via brace matching from its signature.</summary>
    private static string ExtractMethodBlock(string source, string signature)
    {
        var at = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(at >= 0, $"Method '{signature}' not found — update the #65 tests");
        var openBrace = source.IndexOf('{', at);
        Assert.True(openBrace >= 0, $"Method '{signature}' has no body opening brace");
        var depth = 0;
        for (var i = openBrace; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}' && --depth == 0)
            {
                return source[openBrace..(i + 1)];
            }
        }

        throw new InvalidOperationException($"Unbalanced braces in '{signature}'");
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 12 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, TwitchRelativePath);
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
