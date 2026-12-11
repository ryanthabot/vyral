using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using VyralBot.UI.ViewModels;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #24: ChatMessage badge downloads must not block the caller with
/// sync-over-async HTTP. Setting <see cref="ChatMessage.Badges"/> (or calling
/// <see cref="ChatMessage.InitializeBadges"/>) happens synchronously during
/// chat-message construction on EventBus/UI threads, so resolving a badge
/// image must kick off an async single-flight load and return immediately;
/// the frozen image is published later via PropertyChanged("BadgeImages").
/// A slow/failed download must leave the message usable with its other badges.
/// The badge HttpClient and cache are swapped via reflection (the UI project
/// grants no InternalsVisibleTo to the tests), mirroring Wave12KickEventRoutingTests.
/// </summary>
public class ChatMessageBadgeLoadingTests
{
    // 1x1 transparent PNG.
    private static readonly byte[] PngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8Xw8AAwMCAO+ip1sAAAAASUVORK5CYII=");

    [Fact]
    public void ChatMessageSource_HasNoBlockingWaits()
    {
        var source = File.ReadAllText(FindChatMessageSource());

        // Standing rule (CONTEXT_MASTER): no sync-over-async blocking waits.
        Assert.DoesNotContain(".GetAwaiter().GetResult()", source);
        Assert.DoesNotContain(".Result", source);
        Assert.DoesNotContain(".Wait(", source);
    }

    [Fact]
    public async Task Setter_ReturnsImmediately_AndPublishesBadgeWhenDownloadCompletes()
    {
        using var guard = InstallBadgeHandler(new FakeBadgeHandler(delayMs: 2000));

        var published = new ManualResetEventSlim();
        ChatMessage? message = null;
        var elapsed = TimeSpan.Zero;
        var initiallyEmpty = false;
        InvokeOnSta(() =>
        {
            message = new ChatMessage { Username = "someone", Message = "hello" };
            message.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(ChatMessage.BadgeImages) && message.BadgeImages.Count > 0)
                {
                    published.Set();
                }
            };
            var stopwatch = Stopwatch.StartNew();
            message.Badges = new Dictionary<string, string> { ["broadcaster"] = "1" };
            message.InitializeBadges();
            stopwatch.Stop();
            elapsed = stopwatch.Elapsed;
            initiallyEmpty = message.BadgeImages.Count == 0;
        });

        Assert.True(
            elapsed < TimeSpan.FromSeconds(1),
            $"Badges setter blocked for {elapsed.TotalSeconds:F1}s on a 2s badge download; " +
            "it must return immediately and publish asynchronously.");
        Assert.True(initiallyEmpty, "An uncached badge must start empty, not block for its download.");

        Assert.True(
            published.Wait(TimeSpan.FromSeconds(10)),
            "Badge was never published via PropertyChanged(\"BadgeImages\") after the download.");
        var badge = Assert.Single(message!.BadgeImages);
        Assert.Equal("Broadcaster", badge.Name);
        Assert.NotNull(badge.Image);
        Assert.True(badge.Image.IsFrozen, "Published badge image must be frozen for cross-thread use.");
    }

    [Fact]
    public async Task ConcurrentMessages_NeedingSameUncachedBadge_ShareOneDownload()
    {
        var handler = new FakeBadgeHandler(delayMs: 1500);
        using var guard = InstallBadgeHandler(handler);

        var messages = new ChatMessage[8];
        using var start = new ManualResetEventSlim();
        var creations = Enumerable.Range(0, messages.Length)
            .Select(i => Task.Run(() =>
            {
                start.Wait();
                messages[i] = new ChatMessage
                {
                    Username = "user" + i,
                    Message = "hi",
                    Badges = new Dictionary<string, string> { ["moderator"] = "1" },
                };
            }))
            .ToArray();
        start.Set();
        await Task.WhenAll(creations);

        foreach (var message in messages)
        {
            await WaitForBadgeAsync(message, "Moderator", TimeSpan.FromSeconds(15));
        }

        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task FailedDownload_LeavesMessageUsable_WithRemainingBadges()
    {
        // Moderator badge URL contains this fragment; broadcaster loads fine.
        using var guard = InstallBadgeHandler(
            new FakeBadgeHandler(delayMs: 100, failUrlParts: ["3267646d-33f0-4b17-b3df-f923a41db1d0"]));

        ChatMessage? message = null;
        InvokeOnSta(() =>
        {
            message = new ChatMessage
            {
                Username = "someone",
                Message = "hello",
                Badges = new Dictionary<string, string>
                {
                    ["broadcaster"] = "1",
                    ["moderator"] = "1",
                },
            };
        });

        await WaitForBadgeAsync(message!, "Broadcaster", TimeSpan.FromSeconds(15));
        await Task.Delay(750); // settle: the failed moderator load must not fault the message

        var badge = Assert.Single(message.BadgeImages);
        Assert.Equal("Broadcaster", badge.Name);
        Assert.Equal("someone", message.Username);
        Assert.Equal("hello", message.Message);
    }

    [Fact]
    public async Task SecondMessage_UsesCachedBadgeImmediately_WithoutSecondDownload()
    {
        var handler = new FakeBadgeHandler(delayMs: 50);
        using var guard = InstallBadgeHandler(handler);

        var first = CreateOnSta(new Dictionary<string, string> { ["vip"] = "1" });
        await WaitForBadgeAsync(first, "VIP", TimeSpan.FromSeconds(15));
        Assert.Equal(1, handler.RequestCount);

        var secondCount = -1;
        InvokeOnSta(() =>
        {
            var second = new ChatMessage
            {
                Username = "other",
                Message = "hi",
                Badges = new Dictionary<string, string> { ["vip"] = "1" },
            };
            secondCount = second.BadgeImages.Count;
        });

        Assert.Equal(1, secondCount);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public void BadgesSetter_DoesNotBlockOnBadgeDownload()
    {
        var elapsed = TimeSpan.Zero;
        InvokeOnSta(() =>
        {
            var stopwatch = Stopwatch.StartNew();
            var message = new ChatMessage
            {
                Username = "someone",
                Message = "hello",
                Badges = new Dictionary<string, string> { ["broadcaster"] = "1" },
            };
            message.InitializeBadges();
            stopwatch.Stop();
            elapsed = stopwatch.Elapsed;
        });

        Assert.True(
            elapsed < TimeSpan.FromSeconds(2),
            $"Badges setter blocked for {elapsed.TotalSeconds:F1}s on a badge download; " +
            "it must return immediately and publish the image asynchronously.");
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static ChatMessage CreateOnSta(Dictionary<string, string> badges)
    {
        ChatMessage? message = null;
        InvokeOnSta(() =>
        {
            message = new ChatMessage { Username = "user", Message = "hi", Badges = badges };
        });
        return message!;
    }

    private static async Task WaitForBadgeAsync(ChatMessage message, string name, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (message.BadgeImages.Any(b => b.Name == name))
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Fail(
            $"Badge '{name}' never appeared within {timeout.TotalSeconds:F0}s " +
            $"(BadgeImages contains: {string.Join(", ", message.BadgeImages.Select(b => b.Name))}).");
    }

    private static string FindChatMessageSource()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(
                dir.FullName, "VyralBot", "src", "VyralBot.UI", "ViewModels", "ChatMessage.cs");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException("Could not locate ChatMessage.cs above the test output directory.");
    }

    private static void InvokeOnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "STA work timed out");
        if (error is not null)
        {
            throw error;
        }
    }

    private static BadgeHandlerGuard InstallBadgeHandler(HttpMessageHandler handler)
        => new(handler);

    private static void ClearBadgeCaches()
    {
        foreach (var field in typeof(ChatMessage).GetFields(BindingFlags.Static | BindingFlags.NonPublic))
        {
            if (field.FieldType.IsGenericType &&
                field.FieldType.GetGenericTypeDefinition() == typeof(ConcurrentDictionary<,>))
            {
                var cache = field.GetValue(null);
                cache?.GetType().GetMethod("Clear")?.Invoke(cache, null);
            }
        }
    }

    /// <summary>Swaps ChatMessage's static badge HttpClient for a fake-handler one and clears its cache.</summary>
    private sealed class BadgeHandlerGuard : IDisposable
    {
        private readonly HttpClient _original;
        private bool _disposed;

        public BadgeHandlerGuard(HttpMessageHandler handler)
        {
            var field = typeof(ChatMessage).GetField(
                "_httpClient", BindingFlags.Static | BindingFlags.NonPublic)!;
            _original = (HttpClient)field.GetValue(null)!;
            field.SetValue(null, new HttpClient(handler, disposeHandler: false));
            ClearBadgeCaches();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            var field = typeof(ChatMessage).GetField(
                "_httpClient", BindingFlags.Static | BindingFlags.NonPublic)!;
            field.SetValue(null, _original);
            ClearBadgeCaches();
        }
    }

    private sealed class FakeBadgeHandler : HttpMessageHandler
    {
        private readonly int _delayMs;
        private readonly string[] _failUrlParts;
        private int _requestCount;

        public FakeBadgeHandler(int delayMs, string[]? failUrlParts = null)
        {
            _delayMs = delayMs;
            _failUrlParts = failUrlParts ?? [];
        }

        public int RequestCount => Volatile.Read(ref _requestCount);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            if (_delayMs > 0)
            {
                await Task.Delay(_delayMs, cancellationToken);
            }

            var uri = request.RequestUri?.ToString() ?? "";
            if (_failUrlParts.Any(part => uri.Contains(part, StringComparison.Ordinal)))
            {
                throw new HttpRequestException("Simulated badge CDN failure");
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(PngBytes),
            };
        }
    }
}
