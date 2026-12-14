using System.Collections.Generic;
using System.IO;
using System.Linq;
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
///  3. The same pinning for the <c>SoundService.cs:NN</c> references in
///     <c>browser-sources.md</c> (#285) — the broadcast block in
///     <c>PlaySoundFileAsync</c>, not the pre-fix <c>AudioEvent</c> lines —
///     and in <c>audio.md</c> / <c>sounds.md</c> (#300), the same stale-range
///     follow-up for the rest of the shipped audio docs.
///  4. (#310) Semantic pins for the <c>WebServerService.cs</c> refs: every
///     cited range's first/last lines must contain the block-start/end code
///     its sentence describes, and — by symbol-name search over
///     <c>WebServerService.cs</c> rather than raw line numbers — every
///     described symbol line must be covered by some AppDocs cited range
///     while every cited range must contain a described symbol, so a future
///     shift fails by name instead of silently pointing at unrelated code.
///  5. (#346) The same semantic treatment for the remaining raw
///     <c>SoundService.cs</c> line refs in the failing doc
///     (<c>browser-sources.md</c>, the broadcast-bridge ranges): boundary
///     pins plus a two-way symbol cover over that one doc, so a shift there
///     fails by payload/broadcast name instead of by line number alone.
///     (#342's lifecycle changes had renamed the broadcast lambda from
///     <c>_audioBroadcast = async …</c> to a local <c>broadcast</c> kept in
///     <c>_audioBroadcast</c>; the WebServer pins above are re-pointed at
///     the current symbols.)
///  6. (#516) The same semantic treatment for the
///     <c>ChatViewModel.cs</c>, <c>DapperDataService.cs</c>,
///     <c>App.xaml.cs</c>, <c>AppDataRoot.cs</c> and
///     <c>ProfileService.cs</c> refs in <c>auto-replies.md</c>,
///     <c>event-reactions.md</c>, <c>data-layer.md</c> and
///     <c>profiles.md</c>, whose line citations had drifted (event
///     handlers, schema creation, the startup decision tree and the
///     AppDataRoot path resolution).
///
/// The parallel-start cleanup half of #266 is pinned in
/// <see cref="TunnelHostGateFlakeProbeTests"/>
/// (<c>ParallelStart_OneFailure_StopsAlreadyStartedServers</c>).
/// </summary>
public class Issue266RegressionTests
{
    private const string WebServerServiceRelativePath =
        "VyralBot/src/VyralBot.Api/Services/WebServerService.cs";

    private const string SoundServiceRelativePath =
        "VyralBot/src/VyralBot.Core/Services/Audio/SoundService.cs";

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
    [InlineData("VyralBot/AppDocs/stream-tools/browser-sources.md", "installs its fan-out lambda (kept in `_audioBroadcast`", "broadcast = async (string message) =>|_audioBroadcast = broadcast;|BroadcastAsync = broadcast;")]
    [InlineData("VyralBot/AppDocs/stream-tools/browser-sources.md", "// src/VyralBot.Api/Services/WebServerService.cs:", "audioClients|BroadcastAsync =")]
    public void AppDocsWebServerServiceLineRefs_PointAtDescribedCode(string docRelativePath, string anchor, string expectedJoined)
    {
        AssertDocLineRefPointsAtDescribedCode(
            docRelativePath, anchor, WebServerServiceRelativePath, "WebServerService.cs", expectedJoined);
    }

    // (#310) Boundary pins: the substring-in-range checks above pass even if
    // a cited range drifts within a wide block. These rows pin the first
    // and last cited lines themselves to the block-start/end code each
    // sentence describes (verified line-by-line against WebServerService.cs).
    [Theory]
    [InlineData("VyralBot/AppDocs/architecture/web-server.md", "Shared DI pull-through", "IEventBus", "ILoggerFactory")]
    [InlineData("VyralBot/AppDocs/architecture/event-bus.md", "pulled into the embedded Kestrel container", "IEventBus", "IEventBus")]
    [InlineData("VyralBot/AppDocs/stream-tools/browser-sources.md", "via `ListenLocalhost`", "options.ListenLocalhost(port", "});")]
    [InlineData("VyralBot/AppDocs/stream-tools/browser-sources.md", "pulls shared services", "IEventBus", "ILoggerFactory")]
    [InlineData("VyralBot/AppDocs/stream-tools/browser-sources.md", "`UseStaticFiles()` serves everything", "_app.UseStaticFiles(new StaticFileOptions", "});")]
    [InlineData("VyralBot/AppDocs/stream-tools/browser-sources.md", "endpoint maps `/audio-ws`", "var audioClients = ", "});")]
    [InlineData("VyralBot/AppDocs/stream-tools/browser-sources.md", "installs its fan-out lambda (kept in `_audioBroadcast`", "broadcast = async (string message) =>", "BroadcastAsync = broadcast;")]
    [InlineData("VyralBot/AppDocs/stream-tools/browser-sources.md", "// src/VyralBot.Api/Services/WebServerService.cs:", "var audioClients = ", "BroadcastAsync = broadcast;")]
    public void AppDocsWebServerServiceLineRefs_BoundariesPointAtDescribedCode(string docRelativePath, string anchor, string firstLineExpected, string lastLineExpected)
    {
        var doc = ReadRepoFile(docRelativePath);
        var sourceLines = ReadRepoFile(WebServerServiceRelativePath).Split('\n');
        var (from, to) = FindCitedRange(doc, anchor, "WebServerService.cs", docRelativePath, sourceLines.Length);

        var firstLine = sourceLines[from - 1];
        var lastLine = sourceLines[to - 1];
        Assert.True(firstLine.Contains(firstLineExpected, StringComparison.Ordinal),
            $"{docRelativePath} ('{anchor}') cites WebServerService.cs:{from}-{to}; first cited line does not contain '{firstLineExpected}': {firstLine.Trim()}");
        Assert.True(lastLine.Contains(lastLineExpected, StringComparison.Ordinal),
            $"{docRelativePath} ('{anchor}') cites WebServerService.cs:{from}-{to}; last cited line does not contain '{lastLineExpected}': {lastLine.Trim()}");
    }

    // (#310) Semantic pins, found by symbol-name search instead of trusting
    // raw numbers: enumerate EVERY WebServerService.cs:NN ref in AppDocs,
    // locate each described symbol's current line(s) in WebServerService.cs,
    // and require a two-way cover — every symbol occurrence lies inside
    // some cited range, and every cited range contains a described symbol.
    // A future code shift therefore fails here (symbol no longer covered /
    // stale range pointing at unrelated code) instead of drifting silently.
    [Fact]
    public void AppDocsWebServerServiceRefs_SemanticallyCoverDescribedSymbols()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);
        var sourceLines = ReadRepoFile(WebServerServiceRelativePath).Split('\n');
        var appDocsDir = Path.Combine(root, "VyralBot", "AppDocs");

        var refs = new List<(string Doc, int From, int To)>();
        foreach (var file in Directory.EnumerateFiles(appDocsDir, "*.md", SearchOption.AllDirectories))
        {
            var doc = File.ReadAllText(file);
            foreach (Match match in Regex.Matches(doc, @"WebServerService\.cs:(\d+)(?:-(\d+))?"))
            {
                var from = int.Parse(match.Groups[1].Value);
                var to = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : from;
                var relative = Path.GetRelativePath(root, file);
                Assert.True(from >= 1 && to >= from && to <= sourceLines.Length,
                    $"{relative} cites WebServerService.cs:{from}-{to} but the file has {sourceLines.Length} lines");
                refs.Add((relative, from, to));
            }
        }

        Assert.True(refs.Count >= 8,
            $"Expected at least the 8 known AppDocs WebServerService.cs refs, found {refs.Count} — enumeration must not pass vacuously (#310).");

        string[] describedSymbols =
        {
            "options.ListenLocalhost(port",
            "GetRequiredService<VyralBot.Core.Services.EventBus.IEventBus>()",
            "GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>()",
            "_app.UseStaticFiles(new StaticFileOptions",
            "_app.Map(\"/audio-ws\"",
            "var audioClients = ",
            "broadcast = async (string message) =>",
            "_audioBroadcast = broadcast;",
            "AudioWebSocketBroadcaster.BroadcastAsync = broadcast;",
        };

        var symbolLines = new HashSet<int>();
        foreach (var symbol in describedSymbols)
        {
            var lines = sourceLines
                .Select((line, index) => (line, index: index + 1))
                .Where(x => x.line.Contains(symbol, StringComparison.Ordinal))
                .Select(x => x.index)
                .ToList();
            Assert.True(lines.Count > 0,
                $"Described WebServerService symbol '{symbol}' not found by name search in WebServerService.cs — docs describing it are stale (#310).");
            foreach (var line in lines)
            {
                symbolLines.Add(line);
                Assert.True(refs.Any(r => line >= r.From && line <= r.To),
                    $"Symbol '{symbol}' is now at WebServerService.cs:{line}, which no AppDocs cited range covers — re-pin the AppDocs refs (#310 semantic pin). Cited ranges: " +
                    string.Join(", ", refs.Select(r => $"{r.Doc}:{r.From}-{r.To}")));
            }
        }

        foreach (var (doc, from, to) in refs)
        {
            Assert.True(symbolLines.Any(line => line >= from && line <= to),
                $"{doc} cites WebServerService.cs:{from}-{to}, which contains no described WebServerService symbol — stale pin (#310).");
        }
    }

    // (#346) Boundary pins for the remaining raw SoundService.cs refs in
    // browser-sources.md (the doc whose WebServerService refs drifted):
    // first/last cited lines pinned to the broadcast block they describe,
    // verified line-by-line against SoundService.cs.
    [Theory]
    [InlineData("VyralBot/AppDocs/stream-tools/browser-sources.md", "wants to play a sound browser-side", "// Send to browser source for stream", "}")]
    [InlineData("VyralBot/AppDocs/stream-tools/browser-sources.md", "What the server now sends", "// Send to browser source for stream", "}")]
    [InlineData("VyralBot/AppDocs/stream-tools/browser-sources.md", "payload SoundService broadcasts today", "var payload = new", "};")]
    public void AppDocsBrowserSourcesSoundServiceLineRefs_BoundariesPointAtDescribedCode(string docRelativePath, string anchor, string firstLineExpected, string lastLineExpected)
    {
        var doc = ReadRepoFile(docRelativePath);
        var sourceLines = ReadRepoFile(SoundServiceRelativePath).Split('\n');
        var (from, to) = FindCitedRange(doc, anchor, "SoundService.cs", docRelativePath, sourceLines.Length);

        var firstLine = sourceLines[from - 1];
        var lastLine = sourceLines[to - 1];
        Assert.True(firstLine.Contains(firstLineExpected, StringComparison.Ordinal),
            $"{docRelativePath} ('{anchor}') cites SoundService.cs:{from}-{to}; first cited line does not contain '{firstLineExpected}': {firstLine.Trim()}");
        Assert.True(lastLine.Contains(lastLineExpected, StringComparison.Ordinal),
            $"{docRelativePath} ('{anchor}') cites SoundService.cs:{from}-{to}; last cited line does not contain '{lastLineExpected}': {lastLine.Trim()}");
    }

    // (#346) Semantic two-way cover for EVERY SoundService.cs ref in
    // browser-sources.md (the #310 pattern, scoped to the failing doc):
    // enumerate the doc's refs, locate each described broadcast symbol by
    // name search in SoundService.cs, and require every symbol occurrence
    // to lie inside some cited range and every cited range to contain a
    // described symbol. A future shift fails here by name, not silently.
    [Fact]
    public void AppDocsBrowserSourcesSoundServiceRefs_SemanticallyCoverDescribedSymbols()
    {
        const string docRelativePath = "VyralBot/AppDocs/stream-tools/browser-sources.md";
        var doc = ReadRepoFile(docRelativePath);
        var sourceLines = ReadRepoFile(SoundServiceRelativePath).Split('\n');

        var refs = new List<(int From, int To)>();
        foreach (Match match in Regex.Matches(doc, @"SoundService\.cs:(\d+)(?:-(\d+))?"))
        {
            var from = int.Parse(match.Groups[1].Value);
            var to = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : from;
            Assert.True(from >= 1 && to >= from && to <= sourceLines.Length,
                $"{docRelativePath} cites SoundService.cs:{from}-{to} but the file has {sourceLines.Length} lines");
            refs.Add((from, to));
        }

        Assert.True(refs.Count >= 3,
            $"Expected at least the 3 known browser-sources.md SoundService.cs refs, found {refs.Count} — enumeration must not pass vacuously (#346).");

        string[] describedSymbols =
        {
            "if (settings.StreamSoundsEnabled)",
            "var broadcastVolume = Math.Clamp",
            "var payload = new",
            "type = \"play\",",
            "sound = soundFile,",
            "volume = broadcastVolume",
            "var broadcastAsync = AudioWebSocketBroadcaster.BroadcastAsync;",
            "await broadcastAsync(json);",
            "No AudioWebSocketBroadcaster available to broadcast audio event",
        };

        var symbolLines = new HashSet<int>();
        foreach (var symbol in describedSymbols)
        {
            var lines = sourceLines
                .Select((line, index) => (line, index: index + 1))
                .Where(x => x.line.Contains(symbol, StringComparison.Ordinal))
                .Select(x => x.index)
                .ToList();
            Assert.True(lines.Count > 0,
                $"Described SoundService symbol '{symbol}' not found by name search in SoundService.cs — docs describing it are stale (#346).");
            foreach (var line in lines)
            {
                symbolLines.Add(line);
                Assert.True(refs.Any(r => line >= r.From && line <= r.To),
                    $"Symbol '{symbol}' is now at SoundService.cs:{line}, which no browser-sources.md cited range covers — re-pin the doc refs (#346 semantic pin). Cited ranges: " +
                    string.Join(", ", refs.Select(r => $"{r.From}-{r.To}")));
            }
        }

        foreach (var (from, to) in refs)
        {
            Assert.True(symbolLines.Any(line => line >= from && line <= to),
                $"{docRelativePath} cites SoundService.cs:{from}-{to}, which contains no described SoundService symbol — stale pin (#346).");
        }
    }

    [Theory]
    // #285: the SoundService.cs refs in browser-sources.md described the
    // pre-fix AudioEvent broadcast (lines 162-180 / 287-293 in the old file);
    // the current broadcast is the anonymous camelCase payload in
    // PlaySoundFileAsync. Pin the new ranges the same way as above.
    [InlineData("VyralBot/AppDocs/stream-tools/browser-sources.md", "wants to play a sound browser-side", "StreamSoundsEnabled|BroadcastAsync")]
    [InlineData("VyralBot/AppDocs/stream-tools/browser-sources.md", "What the server now sends", "type = \"play\"|sound = soundFile|volume = broadcastVolume")]
    [InlineData("VyralBot/AppDocs/stream-tools/browser-sources.md", "payload SoundService broadcasts today", "var payload = new|type = \"play\"|sound = soundFile|volume = broadcastVolume")]
    // #300: the same stale-range drift in audio.md / sounds.md — every
    // SoundService.cs:NN ref in those two pages, pinned to the method or
    // block its sentence describes in the current SoundService.cs.
    [InlineData("VyralBot/AppDocs/stream-tools/audio.md", "if both are off, sound playback is skipped entirely", "StreamerSoundsEnabled|StreamSoundsEnabled")]
    [InlineData("VyralBot/AppDocs/stream-tools/audio.md", "`SoundService.GetAudioSettingsAsync` reads the same Configs key", "GetAudioSettingsAsync|GetConfigValueAsync|AudioSettings")]
    [InlineData("VyralBot/AppDocs/stream-tools/audio.md", "Playback decisions in `SoundService.PlaySoundFileAsync`", "PlaySoundFileAsync|StreamerSoundsEnabled")]
    [InlineData("VyralBot/AppDocs/stream-tools/audio.md", "a per-playback WPF `MediaPlayer` on its own short-lived STA thread", "PlayLocalSoundAsync|PlayWithMediaPlayer|SetApartmentState(ApartmentState.STA)")]
    [InlineData("VyralBot/AppDocs/stream-tools/audio.md", "Volume math", "MasterVolume / 100f|volume *= eventVolume")]
    [InlineData("VyralBot/AppDocs/stream-tools/audio.md", "defines the `AudioSettings` DTO", "class AudioSettings|StreamerSoundsEnabled|WebSocketPort")]
    [InlineData("VyralBot/AppDocs/stream-tools/audio.md", "The DTO is defined alongside SoundService", "class AudioSettings|8080")]
    [InlineData("VyralBot/AppDocs/stream-tools/audio.md", "// SoundService.cs:", "GetAudioSettingsAsync|StreamerSoundsEnabled|StreamSoundsEnabled|var broadcastAsync")]
    [InlineData("VyralBot/AppDocs/stream-tools/audio.md", "old wav-only `System.Media.SoundPlayer` path is gone", "PlayWithMediaPlayer|System.Media.SoundPlayer")]
    [InlineData("VyralBot/AppDocs/stream-tools/sounds.md", "`SoundService.UploadSoundAsync` validates the extension", "UploadSoundAsync|IsSupportedAudioFile|MaxDedupeAttempts")]
    [InlineData("VyralBot/AppDocs/stream-tools/sounds.md", "which merely checks for five conventional file names", "follow.wav|subscribe.wav|raid.wav|cheer.wav|giftsub.wav|Default sound missing")]
    [InlineData("VyralBot/AppDocs/stream-tools/sounds.md", "// SoundService.cs:", "PlayEventSoundAsync|GetAudioSettingsAsync|MasterVolume / 100f")]
    public void AppDocsSoundServiceLineRefs_PointAtDescribedCode(string docRelativePath, string anchor, string expectedJoined)
    {
        AssertDocLineRefPointsAtDescribedCode(
            docRelativePath, anchor, SoundServiceRelativePath, "SoundService.cs", expectedJoined);
    }

    // (#516) Semantic two-way covers for the remaining drifted AppDocs
    // citations: enumerate EVERY ref to the source file in the scoped
    // docs, locate each described symbol's current line(s) by name
    // search, and require every symbol occurrence to lie inside some
    // cited range while every cited range contains a described symbol.
    [Fact]
    public void AppDocsChatViewModelRefs_SemanticallyCoverDescribedSymbols() =>
        AssertAppDocsSemanticCover(
            "VyralBot/src/VyralBot.UI/ViewModels/ChatViewModel.cs",
            "ChatViewModel.cs",
            new[]
            {
                "VyralBot/AppDocs/chat-features/auto-replies.md",
                "VyralBot/AppDocs/chat/event-reactions.md",
            },
            new[]
            {
                "Task InitializeAsync()",
                "SubscribeAsync<KickFollowEvent>(OnKickFollowAsync)",
                "SubscribeAsync<TwitchFollowEvent>(OnTwitchFollowAsync)",
                "Task OnKickFollowAsync(",
                "Task OnTwitchFollowAsync(",
                "Task<string> BuildAutoReplyTextAsync(",
                "Task AddSystemMessageAsync(",
                "Task ShowEventAlertAsync(",
            },
            minRefs: 10);

    [Fact]
    public void AppDocsDapperDataServiceRefs_SemanticallyCoverDescribedSymbols() =>
        AssertAppDocsSemanticCover(
            "VyralBot/src/VyralBot.Data/DapperDataService.cs",
            "DapperDataService.cs",
            new[]
            {
                "VyralBot/AppDocs/chat-features/auto-replies.md",
                "VyralBot/AppDocs/architecture/data-layer.md",
            },
            new[]
            {
                "public async Task EnsureDatabaseCreatedAsync()",
                "pragma_table_info('Platforms') WHERE name='KickChatEnabled'",
                "// Seed default ChatEventSettings if none exist",
            },
            minRefs: 4);

    [Fact]
    public void AppDocsAppRefs_SemanticallyCoverDescribedSymbols() =>
        AssertAppDocsSemanticCover(
            "VyralBot/src/VyralBot.UI/App.xaml.cs",
            "App.xaml.cs",
            new[] { "VyralBot/AppDocs/getting-started/profiles.md" },
            new[]
            {
                "protected override async void OnStartup",
                "profiles.Count() == 0",
                "VyralBot_SingleInstance_Mutex",
                "AddTransient<ProfileSelectorViewModel>()",
            },
            minRefs: 5);

    [Fact]
    public void AppDocsAppDataRootRefs_SemanticallyCoverDescribedSymbols() =>
        AssertAppDocsSemanticCover(
            "VyralBot/src/VyralBot.Core/Services/AppDataRoot.cs",
            "AppDataRoot.cs",
            new[]
            {
                "VyralBot/AppDocs/architecture/data-layer.md",
                "VyralBot/AppDocs/getting-started/profiles.md",
            },
            new[] { "Environment.SpecialFolder.LocalApplicationData" },
            minRefs: 2);

    [Fact]
    public void AppDocsProfileServiceRefs_SemanticallyCoverDescribedSymbols() =>
        AssertAppDocsSemanticCover(
            "VyralBot/src/VyralBot.Core/Services/Profiles/ProfileService.cs",
            "ProfileService.cs",
            new[]
            {
                "VyralBot/AppDocs/architecture/data-layer.md",
                "VyralBot/AppDocs/getting-started/profiles.md",
            },
            new[] { "AppDataRoot.GetRoot()" },
            minRefs: 2);

    private static void AssertAppDocsSemanticCover(
        string sourceRelativePath,
        string sourceFileName,
        string[] docRelativePaths,
        string[] describedSymbols,
        int minRefs)
    {
        var sourceLines = ReadRepoFile(sourceRelativePath).Split('\n');

        var refs = new List<(string Doc, int From, int To)>();
        foreach (var docRelativePath in docRelativePaths)
        {
            var doc = ReadRepoFile(docRelativePath);
            foreach (Match match in Regex.Matches(doc, Regex.Escape(sourceFileName) + @":(\d+)(?:-(\d+))?"))
            {
                var from = int.Parse(match.Groups[1].Value);
                var to = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : from;
                Assert.True(from >= 1 && to >= from && to <= sourceLines.Length,
                    $"{docRelativePath} cites {sourceFileName}:{from}-{to} but the file has {sourceLines.Length} lines");
                refs.Add((docRelativePath, from, to));
            }
        }

        Assert.True(refs.Count >= minRefs,
            $"Expected at least {minRefs} known {sourceFileName} refs in {string.Join(", ", docRelativePaths)}, found {refs.Count} — enumeration must not pass vacuously (#516).");

        var symbolLines = new HashSet<int>();
        foreach (var symbol in describedSymbols)
        {
            var lines = sourceLines
                .Select((line, index) => (line, index: index + 1))
                .Where(x => x.line.Contains(symbol, StringComparison.Ordinal))
                .Select(x => x.index)
                .ToList();
            Assert.True(lines.Count > 0,
                $"Described {sourceFileName} symbol '{symbol}' not found by name search in {sourceFileName} — docs describing it are stale (#516).");
            foreach (var line in lines)
            {
                symbolLines.Add(line);
                Assert.True(refs.Any(r => line >= r.From && line <= r.To),
                    $"Symbol '{symbol}' is now at {sourceFileName}:{line}, which no AppDocs cited range covers — re-pin the AppDocs refs (#516 semantic pin). Cited ranges: " +
                    string.Join(", ", refs.Select(r => $"{r.Doc}:{r.From}-{r.To}")));
            }
        }

        foreach (var (doc, from, to) in refs)
        {
            Assert.True(symbolLines.Any(line => line >= from && line <= to),
                $"{doc} cites {sourceFileName}:{from}-{to}, which contains no described symbol — stale pin (#516).");
        }
    }

    private static void AssertDocLineRefPointsAtDescribedCode(
        string docRelativePath, string anchor, string sourceRelativePath, string sourceFileName, string expectedJoined)
    {
        var doc = ReadRepoFile(docRelativePath);
        var sourceLines = ReadRepoFile(sourceRelativePath).Split('\n');
        var (from, to) = FindCitedRange(doc, anchor, sourceFileName, docRelativePath, sourceLines.Length);

        var referenced = string.Join("\n", sourceLines[(from - 1)..to]);
        foreach (var expected in expectedJoined.Split('|'))
        {
            Assert.True(referenced.Contains(expected, StringComparison.Ordinal),
                $"{docRelativePath} ('{anchor}') cites {sourceFileName}:{from}-{to}, which does not contain '{expected}'; referenced text: {referenced}");
        }
    }

    private static (int From, int To) FindCitedRange(
        string doc, string anchor, string sourceFileName, string docRelativePath, int sourceLineCount)
    {
        var anchorIndex = doc.IndexOf(anchor, StringComparison.Ordinal);
        Assert.True(anchorIndex >= 0, $"anchor '{anchor}' not found in {docRelativePath}");

        var match = Regex.Match(doc[anchorIndex..], Regex.Escape(sourceFileName) + @":(\d+)(?:-(\d+))?");
        Assert.True(match.Success, $"no {sourceFileName} line ref after '{anchor}' in {docRelativePath}");

        var from = int.Parse(match.Groups[1].Value);
        var to = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : from;
        Assert.True(from >= 1 && to >= from && to <= sourceLineCount,
            $"{docRelativePath} cites {sourceFileName}:{from}-{to} but the file has {sourceLineCount} lines");
        return (from, to);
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
