using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #266 regression pins for the held #262 follow-ups:
///
///  1. <c>ObsWebSocketClientTests</c> must not probe-and-release ports again
///     (<c>FreePort()</c> and friends) — the fake OBS servers hold
///     listener-assigned port-0 <c>TcpListener</c>s for the whole test.
///  2. Every <c>WebServerService.cs:NN</c> line reference in the shipped
///     AppDocs must still point at the code its sentence describes. #262
///     shifted <c>StartAsync</c> and silently invalidated the old numbers;
///     these checks fail instead of letting the docs drift stale again.
///
/// The parallel-start cleanup half of #266 is pinned in
/// <see cref="TunnelHostGateFlakeProbeTests"/>
/// (<c>ParallelStart_OneFailure_StopsAlreadyStartedServers</c>).
/// </summary>
public class Issue266RegressionTests
{
    private const string WebServerServiceRelativePath =
        "VyralBot/src/VyralBot.Api/Services/WebServerService.cs";

    [Fact]
    public void ObsWebSocketClientTests_HasNoProbeAndReleaseFreePort()
    {
        var source = ReadRepoFile("tests/VyralBot.UI.Tests/ObsWebSocketClientTests.cs");

        Assert.DoesNotContain("FreePort", source, StringComparison.Ordinal);
        // The replacement shape: fake servers bind port 0 and hold the listener.
        Assert.Contains("(IPAddress.Loopback, 0)", source, StringComparison.Ordinal);
    }

    [Theory]
    // doc, anchor sentence, '|'-joined substrings the referenced lines must contain
    [InlineData("VyralBot/AppDocs/architecture/web-server.md", "Shared DI pull-through", "IEventBus|ILoggerFactory")]
    [InlineData("VyralBot/AppDocs/architecture/event-bus.md", "pulled into the embedded Kestrel container", "IEventBus")]
    [InlineData("VyralBot/AppDocs/stream-tools/browser-sources.md", "via `ListenLocalhost`", "ListenLocalhost")]
    [InlineData("VyralBot/AppDocs/stream-tools/browser-sources.md", "pulls shared services", "IEventBus|ILoggerFactory")]
    [InlineData("VyralBot/AppDocs/stream-tools/browser-sources.md", "`UseStaticFiles()` serves everything", "UseStaticFiles")]
    [InlineData("VyralBot/AppDocs/stream-tools/browser-sources.md", "endpoint maps `/audio-ws`", "Map(\"/audio-ws\"")]
    [InlineData("VyralBot/AppDocs/stream-tools/browser-sources.md", "assigns that delegate a lambda", "BroadcastAsync =")]
    [InlineData("VyralBot/AppDocs/stream-tools/browser-sources.md", "// src/VyralBot.Api/Services/WebServerService.cs:", "audioClients|BroadcastAsync =")]
    public void AppDocsWebServerServiceLineRefs_PointAtDescribedCode(string docRelativePath, string anchor, string expectedJoined)
    {
        var doc = ReadRepoFile(docRelativePath);
        var sourceLines = ReadRepoFile(WebServerServiceRelativePath).Split('\n');

        var anchorIndex = doc.IndexOf(anchor, StringComparison.Ordinal);
        Assert.True(anchorIndex >= 0, $"anchor '{anchor}' not found in {docRelativePath}");

        var match = Regex.Match(doc[anchorIndex..], @"WebServerService\.cs:(\d+)(?:-(\d+))?");
        Assert.True(match.Success, $"no WebServerService.cs line ref after '{anchor}' in {docRelativePath}");

        var from = int.Parse(match.Groups[1].Value);
        var to = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : from;
        Assert.True(from >= 1 && to >= from && to <= sourceLines.Length,
            $"{docRelativePath} cites WebServerService.cs:{from}-{to} but the file has {sourceLines.Length} lines");

        var referenced = string.Join("\n", sourceLines[(from - 1)..to]);
        foreach (var expected in expectedJoined.Split('|'))
        {
            Assert.True(referenced.Contains(expected, StringComparison.Ordinal),
                $"{docRelativePath} ('{anchor}') cites WebServerService.cs:{from}-{to}, which does not contain '{expected}'; referenced text: {referenced}");
        }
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
                var candidate = Path.Combine(dir.FullName,
                    WebServerServiceRelativePath.Replace('/', Path.DirectorySeparatorChar));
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
