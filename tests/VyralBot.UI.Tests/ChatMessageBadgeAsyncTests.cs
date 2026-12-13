using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Xunit;
using VyralBot.UI.ViewModels;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #24: ChatMessage used to download badge images with sync-over-async
/// HTTP inside the Badges setter / InitializeBadges, blocking the caller
/// (EventBus handler / UI thread) on network I/O for the first sighting of
/// each badge URL. The fix loads badges single-flight and asynchronously:
/// uncached remote badges resolve to an initially-empty list and publish
/// via PropertyChanged("BadgeImages") when the download completes, while
/// already-cached badges appear synchronously as before.
/// </summary>
public class ChatMessageBadgeAsyncTests
{
    private const string ChatMessageRelativePath =
        "VyralBot/src/VyralBot.UI/ViewModels/ChatMessage.cs";

    // 1x1 transparent PNG.
    private const string PngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8Xw8AAwMCAO+ip1sAAAAASUVORK5CYII=";

    private const string SubscriberBadgeId = "5d9f2208-5dd8-11e7-8513-2ff4adfae661";
    private const string VipBadgeId = "b817aba4-fad8-49e2-b88a-7cc744dfa6ec";

    private const string SubscriberBadgeUrl =
        "https://static-cdn.jtvnw.net/badges/v1/" + SubscriberBadgeId + "/1";

    [Fact]
    public void ChatMessageSource_HasNoSyncOverAsyncBadgeDownload()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root from " + AppContext.BaseDirectory);

        var path = Path.Combine(root, ChatMessageRelativePath);
        Assert.True(File.Exists(path), $"Expected source file at {path}");
        var source = File.ReadAllText(path);

        // The blocking calls at the heart of issue #24.
        Assert.DoesNotContain("GetAwaiter().GetResult()", source);
        Assert.DoesNotContain(".GetResult()", source);
    }

    [Fact]
    public void BadgesSetter_UncachedRemoteBadge_DoesNotBlockCaller()
    {
        // Issue #147 (Part B): deterministic version of this pre-existing
        // test. It used the real network and a stopwatch bound, so it flaked
        // both ways — a fast CDN/download could populate BadgeImages before
        // the immediate count was read, and a slow machine/network could
        // exceed the elapsed bound. A gated fake handler makes "download
        // still in flight" a fact the test controls instead of a race: the
        // setter cannot have waited for (or observed) the badge, because
        // the gate is only released after those assertions.
        //
        // Issue #201: the proof is signal-based, not elapsed-based. The
        // setter runs on an STA thread that must JOIN (RunOnStaThread)
        // while the gate is still closed, and the handler must have
        // entered and parked on the gate (handlerEntered) with no badge
        // published yet. That ordering — setter returned before the
        // gated handler can complete — holds however long the setter
        // thread is descheduled under full-suite load, so there is no
        // wall-clock bound to flake. (RunOnStaThread's join timeout and
        // the waits below remain only as deadlock guards, like the
        // publish waits elsewhere in this file.)
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async (request, cancellationToken) =>
        {
            handlerEntered.TrySetResult();
            await gate.Task.ConfigureAwait(false);
            return PngResponse();
        });
        // Installing the fake client also clears the single-flight caches,
        // so the subscriber badge is guaranteed uncached (first sighting,
        // the #24 download path).
        var (fakeClient, originalClient) = InstallFakeClient(handler);
        try
        {
            ChatMessage? message = null;
            int immediateCount = -1;
            bool setterReturned = false;

            // BitmapImage creation is STA-friendly in the app (UI thread), so
            // run the probe on an STA thread just like production callers.
            // RunOnStaThread returns only after this action (and therefore
            // the Badges setter) has completed — while the gate below is
            // still closed.
            var error = RunOnStaThread(() =>
            {
                var created = new ChatMessage { Username = "alice", Message = "hi" };
                created.Badges = new Dictionary<string, string>
                {
                    ["subscriber"] = "1",
                };
                immediateCount = created.BadgeImages.Count;
                message = created;
                setterReturned = true;
            });

            Assert.Null(error);
            Assert.True(setterReturned, "Badges setter did not run to completion.");

            // Async loading contract, by ordering alone (#201): the setter
            // has returned, yet the gated handler is still parked on the
            // unreleased gate and no badge has been published. A
            // sync-over-async setter would instead park this STA thread on
            // the gate: RunOnStaThread would time out above and
            // setterReturned would never be set. No elapsed time is
            // measured, so a descheduled-but-correct setter cannot flake.
            Assert.True(
                WaitUntil(() => handlerEntered.Task.IsCompleted),
                "The gated badge handler never entered; the setter started no download.");
            Assert.False(gate.Task.IsCompleted,
                "Test bug: gate released before the non-blocking assertions ran.");

            // The badge cannot be available yet — the fake download is still
            // gated — so the list deterministically starts empty. It is
            // published later via PropertyChanged("BadgeImages").
            Assert.Equal(0, immediateCount);
            Assert.Equal(0, message!.BadgeImages.Count);
            Assert.Equal(1, handler.CallCount);

            gate.SetResult();
            Assert.True(
                WaitUntil(() => message!.BadgeImages.Count == 1),
                "Badge image never published after the gated download completed.");
            Assert.Equal("Subscriber", message!.BadgeImages[0].Name);
            Assert.Equal(1, handler.CallCount);
        }
        finally
        {
            // Release even on assertion failure so a regressed blocking
            // setter thread (parked on the gate) can unwind.
            gate.TrySetResult();
            RestoreFakeClient(fakeClient, originalClient);
        }
    }

    [Fact]
    public void ConcurrentMessages_UncachedBadge_ShareSingleDownload_AndPublishOnCompletion()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async (request, cancellationToken) =>
        {
            await gate.Task.ConfigureAwait(false);
            return PngResponse();
        });
        var (fakeClient, originalClient) = InstallFakeClient(handler);
        try
        {
            const int messageCount = 5;
            var messages = new ChatMessage?[messageCount];
            var immediateCounts = new int[messageCount];
            var notifications = new int[messageCount];
            var notificationsAtReturn = new int[messageCount];
            var errors = new Exception?[messageCount];
            using var barrier = new Barrier(messageCount);
            var threads = new Thread[messageCount];

            for (int i = 0; i < messageCount; i++)
            {
                int index = i;
                threads[i] = new Thread(() =>
                {
                    try
                    {
                        var message = new ChatMessage { Username = "user" + index, Message = "hi" };
                        message.PropertyChanged += (_, e) =>
                        {
                            if (e.PropertyName == "BadgeImages")
                            {
                                Interlocked.Increment(ref notifications[index]);
                            }
                        };
                        // Release all setters at once so they race on the
                        // same uncached badge URL.
                        barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                        message.Badges = new Dictionary<string, string>
                        {
                            ["subscriber"] = "1",
                        };
                        messages[index] = message;
                        immediateCounts[index] = message.BadgeImages.Count;
                        notificationsAtReturn[index] = Volatile.Read(ref notifications[index]);
                    }
                    catch (Exception ex)
                    {
                        errors[index] = ex;
                    }
                });
                threads[i].SetApartmentState(ApartmentState.STA);
                threads[i].Start();
            }

            foreach (var thread in threads)
            {
                Assert.True(thread.Join(TimeSpan.FromSeconds(15)),
                    "A Badges setter did not return while the badge download was still gated " +
                    "(sync-over-async blocking?).");
            }

            for (int i = 0; i < messageCount; i++)
            {
                Assert.Null(errors[i]);
                Assert.Equal(0, immediateCounts[i]);
            }

            // Single-flight: five concurrent first-sightings, one download.
            Assert.Equal(1, handler.CallCount);

            gate.SetResult();

            Assert.True(
                WaitUntil(() => messages.All(m => m != null && m.BadgeImages.Count == 1)),
                "Badge images never published after the gated download completed.");

            for (int i = 0; i < messageCount; i++)
            {
                var message = messages[i]!;
                Assert.True(notifications[i] > notificationsAtReturn[i],
                    $"Message {i} did not raise PropertyChanged(\"BadgeImages\") after its badge download completed.");
                var image = message.BadgeImages[0].Image;
                Assert.Equal("Subscriber", message.BadgeImages[0].Name);
                Assert.True(image.IsFrozen, "Published badge image must be frozen for cross-thread UI use.");
                Assert.Equal(1, image.PixelWidth);
            }

            Assert.Equal(1, handler.CallCount);
        }
        finally
        {
            RestoreFakeClient(fakeClient, originalClient);
        }
    }

    [Fact]
    public void FailedBadgeDownload_LeavesMessageUsableWithOtherBadges()
    {
        // Issue #165: the subscriber failure is gated (released by the test
        // after VIP publishes) instead of racing a Task.Delay, and the
        // negative below waits on the failed load's task completion rather
        // than sleeping. Once that task has completed, its captured result
        // (null — DownloadBadgeImageAsync swallows the failure) is fixed:
        // the Attach continuation, whenever it runs, sees null and returns
        // without publishing, so the subscriber can never appear late.
        var subscriberFailureGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async (request, cancellationToken) =>
        {
            if (request.RequestUri!.ToString().Contains(SubscriberBadgeId))
            {
                await subscriberFailureGate.Task.ConfigureAwait(false);
                throw new HttpRequestException("simulated badge CDN failure");
            }
            return PngResponse();
        });
        var (fakeClient, originalClient) = InstallFakeClient(handler);
        try
        {
            ChatMessage? message = null;
            var error = RunOnStaThread(() =>
            {
                message = new ChatMessage { Username = "alice", Message = "hello" };
                message.Badges = new Dictionary<string, string>
                {
                    ["subscriber"] = "1",
                    ["vip"] = "1",
                };
                // Construction-path callers invoke this too; it must not
                // throw or block on the failed download either.
                message.InitializeBadges();
            });

            Assert.Null(error);
            Assert.NotNull(message);
            Assert.True(
                WaitUntil(() => message!.BadgeImages.Any(b => b.Name == "VIP")),
                "The surviving VIP badge never appeared.");

            subscriberFailureGate.SetResult();
            Assert.True(
                WaitUntil(() => IsBadgeLoadCompleted(SubscriberBadgeUrl), timeoutMs: 5000),
                "The failed subscriber load never completed.");
            var result = message!;
            Assert.Equal("alice", result.Username);
            Assert.Equal("hello", result.Message);
            Assert.Single(result.BadgeImages);
            Assert.Equal("VIP", result.BadgeImages[0].Name);
            Assert.True(result.BadgeImages[0].Image.IsFrozen);
        }
        finally
        {
            subscriberFailureGate.TrySetResult();
            RestoreFakeClient(fakeClient, originalClient);
        }
    }

    [Fact]
    public void TimedOutBadgeDownload_LeavesMessageUsableWithOtherBadges()
    {
        var handler = new StubHandler(async (request, cancellationToken) =>
        {
            if (request.RequestUri!.ToString().Contains(SubscriberBadgeId))
            {
                // Far longer than the fake client's 300ms timeout.
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            }
            return PngResponse();
        });
        var (fakeClient, originalClient) = InstallFakeClient(
            handler, timeout: TimeSpan.FromMilliseconds(300));
        try
        {
            ChatMessage? message = null;
            var error = RunOnStaThread(() =>
            {
                message = new ChatMessage { Username = "bob", Message = "hey" };
                message.Badges = new Dictionary<string, string>
                {
                    ["subscriber"] = "1",
                    ["vip"] = "1",
                };
            });

            Assert.Null(error);
            Assert.NotNull(message);
            Assert.True(
                WaitUntil(() => message!.BadgeImages.Any(b => b.Name == "VIP")),
                "The surviving VIP badge never appeared.");

            // Issue #165: wait on the timed-out load's own completion
            // (the fake client's 300ms timeout cancels the handler's long
            // delay; DownloadBadgeImageAsync swallows it and completes
            // with null) instead of sleeping a guessed grace period. The
            // captured null result is fixed at completion, so the Attach
            // continuation can never publish the subscriber badge late.
            Assert.True(
                WaitUntil(() => IsBadgeLoadCompleted(SubscriberBadgeUrl), timeoutMs: 5000),
                "The timed-out subscriber load never completed.");
            var result = message!;
            Assert.Single(result.BadgeImages);
            Assert.Equal("VIP", result.BadgeImages[0].Name);
        }
        finally
        {
            RestoreFakeClient(fakeClient, originalClient);
        }
    }

    [Fact]
    public void InitializeBadges_UncachedRemoteBadge_DoesNotBlockCaller()
    {
        // Same signal-based proof as BadgesSetter_UncachedRemoteBadge_
        // DoesNotBlockCaller (#201): InitializeBadges must return (STA
        // thread joined) while the handler is still parked on the gate,
        // with nothing published — no elapsed wall-clock bound.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async (request, cancellationToken) =>
        {
            handlerEntered.TrySetResult();
            await gate.Task.ConfigureAwait(false);
            return PngResponse();
        });
        var (fakeClient, originalClient) = InstallFakeClient(handler);
        try
        {
            ChatMessage? message = null;
            int immediateCount = -1;
            bool initializeReturned = false;
            var error = RunOnStaThread(() =>
            {
                var created = new ChatMessage { Username = "carol", Message = "hi" };
                // ChatViewModel populates the backing dictionary and then
                // calls InitializeBadges; mirror that without going through
                // the Badges setter's own resolution.
                var badgesField = typeof(ChatMessage).GetField(
                        "_badges", BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? throw new InvalidOperationException("ChatMessage._badges moved — update the #24 tests");
                badgesField.SetValue(created, new Dictionary<string, string>
                {
                    ["subscriber"] = "1",
                });
                created.InitializeBadges();
                immediateCount = created.BadgeImages.Count;
                message = created;
                initializeReturned = true;
            });

            Assert.Null(error);
            Assert.True(initializeReturned, "InitializeBadges did not run to completion.");
            Assert.True(
                WaitUntil(() => handlerEntered.Task.IsCompleted),
                "The gated badge handler never entered; InitializeBadges started no download.");
            Assert.False(gate.Task.IsCompleted,
                "Test bug: gate released before the non-blocking assertions ran.");
            Assert.Equal(0, immediateCount);
            Assert.Equal(0, message!.BadgeImages.Count);

            gate.SetResult();
            Assert.True(
                WaitUntil(() => message!.BadgeImages.Count == 1),
                "Badge image never published after the gated download completed.");
            Assert.Equal("Subscriber", message!.BadgeImages[0].Name);
        }
        finally
        {
            // Release even on assertion failure so a regressed blocking
            // InitializeBadges thread (parked on the gate) can unwind.
            gate.TrySetResult();
            RestoreFakeClient(fakeClient, originalClient);
        }
    }

    [Fact]
    public async Task DataUriBadge_ResolvesWithoutHttp_AndInvalidDataDoesNotThrow()
    {
        var handler = new StubHandler((request, cancellationToken) =>
            Task.FromResult(PngResponse()));
        var (fakeClient, originalClient) = InstallFakeClient(handler);
        try
        {
            var image = await ChatMessage.LoadBadgeImageAsync(
                "data:image/png;base64," + PngBase64);
            Assert.NotNull(image);
            Assert.True(image!.IsFrozen);
            Assert.Equal(1, image.PixelWidth);
            Assert.Equal(0, handler.CallCount);

            var invalid = await ChatMessage.LoadBadgeImageAsync(
                "data:image/png;base64,!!!not-base64!!!");
            Assert.Null(invalid);
            Assert.Equal(0, handler.CallCount);
        }
        finally
        {
            RestoreFakeClient(fakeClient, originalClient);
        }
    }

    // ------------------------------------------------------------------
    // Issue #116 regressions
    // ------------------------------------------------------------------

    /// <summary>
    /// #116 (1) Lost-publish window: if a badge download completes after
    /// ComputeBadgeImages has built its available list but before the
    /// post-snapshot cache check, the old code saw "now cached", skipped
    /// attaching, and that message permanently lacked the badge. The
    /// synchronous PropertyChanged("BadgeImages") raised between the
    /// snapshot and the cache check is the deterministic seam: completing
    /// the gated download inside that handler lands the completion exactly
    /// in the window.
    /// </summary>
    [Fact]
    public void CompletionBetweenSnapshotAndAttachCheck_StillPublishesBadge()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async (request, cancellationToken) =>
        {
            await gate.Task.ConfigureAwait(false);
            return PngResponse();
        });
        var (fakeClient, originalClient) = InstallFakeClient(handler);
        try
        {
            ChatMessage? victim = null;
            var error = RunOnStaThread(() =>
            {
                // Starter message: first sighting starts the gated download.
                var starter = new ChatMessage { Username = "starter", Message = "hi" };
                starter.Badges = new Dictionary<string, string>
                {
                    ["subscriber"] = "1",
                };

                victim = new ChatMessage { Username = "victim", Message = "hi" };
                int triggered = 0;
                victim.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName != "BadgeImages")
                    {
                        return;
                    }
                    if (Interlocked.Exchange(ref triggered, 1) != 0)
                    {
                        return;
                    }
                    // Lands completion between the victim's snapshot build
                    // and its attach/cache check: wait until the shared
                    // single-flight task has fully completed (the completed
                    // cache is populated before the task completes).
                    gate.SetResult();
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 5000)
                    {
                        if (ChatMessage.LoadBadgeImageAsync(SubscriberBadgeUrl).IsCompleted)
                        {
                            break;
                        }
                        Thread.Sleep(10);
                    }
                };
                victim.Badges = new Dictionary<string, string>
                {
                    ["subscriber"] = "1",
                };
            });

            Assert.Null(error);
            Assert.NotNull(victim);
            Assert.True(
                WaitUntil(() => victim!.BadgeImages.Count == 1, timeoutMs: 5000),
                "Badge completing between snapshot build and attach check never published " +
                "(lost-publish window): the victim message permanently lacks the badge.");
            Assert.Equal("Subscriber", victim!.BadgeImages[0].Name);
            Assert.True(victim.BadgeImages[0].Image.IsFrozen);
            Assert.Equal(1, handler.CallCount);
        }
        finally
        {
            RestoreFakeClient(fakeClient, originalClient);
        }
    }

    /// <summary>
    /// #116 (2) Failed-load eviction discarded a failed entry on the next
    /// sighting but still returned the failed task, so that sighting (and
    /// its message) got null and never retried. The next sighting must
    /// start a fresh load itself.
    /// </summary>
    [Fact]
    public void FailedBadgeLoad_IsRetriedOnNextMessageSighting()
    {
        int subscriberAttempts = 0;
        var handler = new StubHandler(async (request, cancellationToken) =>
        {
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            if (request.RequestUri!.ToString().Contains(SubscriberBadgeId)
                && Interlocked.Increment(ref subscriberAttempts) == 1)
            {
                throw new HttpRequestException("simulated transient badge CDN failure");
            }
            return PngResponse();
        });
        var (fakeClient, originalClient) = InstallFakeClient(handler);
        try
        {
            ChatMessage? first = null;
            var firstError = RunOnStaThread(() =>
            {
                first = new ChatMessage { Username = "first", Message = "hi" };
                first.Badges = new Dictionary<string, string>
                {
                    ["subscriber"] = "1",
                };
            });
            Assert.Null(firstError);
            Assert.NotNull(first);

            // Wait for the failed load to fully complete WITHOUT sighting
            // it again through LoadBadgeImageAsync (that would itself be
            // the retry under test and consume it).
            Assert.True(
                WaitUntil(() => IsBadgeLoadCompleted(SubscriberBadgeUrl), timeoutMs: 5000),
                "The failed badge load never completed.");
            Assert.Empty(first!.BadgeImages);
            Assert.Equal(1, Volatile.Read(ref subscriberAttempts));

            ChatMessage? second = null;
            var secondError = RunOnStaThread(() =>
            {
                second = new ChatMessage { Username = "second", Message = "hi" };
                second.Badges = new Dictionary<string, string>
                {
                    ["subscriber"] = "1",
                };
            });
            Assert.Null(secondError);
            Assert.NotNull(second);

            Assert.True(
                WaitUntil(() => second!.BadgeImages.Count == 1, timeoutMs: 5000),
                "Failed badge load was not retried on the next sighting: " +
                "the second message never got the badge.");
            Assert.Equal("Subscriber", second!.BadgeImages[0].Name);
            Assert.True(second.BadgeImages[0].Image.IsFrozen);
            Assert.Equal(2, Volatile.Read(ref subscriberAttempts));
        }
        finally
        {
            RestoreFakeClient(fakeClient, originalClient);
        }
    }

    /// <summary>
    /// #116 (3) YouTube path (ChatViewModel): the Badges setter runs with an
    /// empty dictionary (parking a non-null, empty computed list), the
    /// dictionary is then mutated directly, and InitializeBadges used to
    /// no-op because the computed list was non-null — badges arriving after
    /// the empty setter never published. Mirror that exact sequence.
    /// </summary>
    [Fact]
    public void BadgesMutatedAfterEmptySetter_InitializeBadgesPublishesLateBadges()
    {
        var handler = new StubHandler((request, cancellationToken) =>
            Task.FromResult(PngResponse()));
        var (fakeClient, originalClient) = InstallFakeClient(handler);
        try
        {
            ChatMessage? message = null;
            var error = RunOnStaThread(() =>
            {
                var created = new ChatMessage
                {
                    Username = "viewer",
                    Message = "hi",
                    Badges = new Dictionary<string, string>(),
                };
                // Moderator (a badge the YouTube path sets this way), not
                // Subscriber: no other test in this class loads it, so a
                // stray completed-cache entry from another test's download
                // cannot satisfy this test without the handler running.
                created.Badges["moderator"] = "1";
                created.InitializeBadges();
                message = created;
            });

            Assert.Null(error);
            Assert.NotNull(message);
            Assert.True(
                WaitUntil(() => message!.BadgeImages.Count == 1, timeoutMs: 5000),
                "Badge added by mutating the dictionary after the empty setter " +
                "never published (InitializeBadges parked as a no-op).");
            Assert.Equal("Moderator", message!.BadgeImages[0].Name);
            Assert.True(message.BadgeImages[0].Image.IsFrozen);
            Assert.Equal(1, handler.CallCount);
        }
        finally
        {
            RestoreFakeClient(fakeClient, originalClient);
        }
    }

    /// <summary>
    /// Issue #147 (Part B): the mirror edge of the test above. The setter
    /// computes with a badge, the dictionary is then mutated to EMPTY, and
    /// InitializeBadges must clear the published badges instead of parking
    /// on the stale computed list. Mutating the same badge back in must
    /// publish again.
    /// </summary>
    [Fact]
    public void BadgeDictMutatedToEmptyAfterSetter_InitializeBadgesClearsPublishedBadges()
    {
        var handler = new StubHandler((request, cancellationToken) =>
            Task.FromResult(PngResponse()));
        var (fakeClient, originalClient) = InstallFakeClient(handler);
        try
        {
            ChatMessage? message = null;
            var error = RunOnStaThread(() =>
            {
                var created = new ChatMessage { Username = "viewer", Message = "hi" };
                created.Badges = new Dictionary<string, string>
                {
                    ["subscriber"] = "1",
                };
                message = created;
            });
            Assert.Null(error);
            Assert.NotNull(message);
            Assert.True(
                WaitUntil(() => message!.BadgeImages.Count == 1, timeoutMs: 5000),
                "Subscriber badge never published from the setter.");
            Assert.Equal("Subscriber", message!.BadgeImages[0].Name);

            int countAfterClear = -1;
            var clearError = RunOnStaThread(() =>
            {
                message!.Badges.Clear();
                message.InitializeBadges();
                countAfterClear = message.BadgeImages.Count;
            });
            Assert.Null(clearError);
            Assert.Equal(0, countAfterClear);
            Assert.Empty(message!.BadgeImages);

            var reAddError = RunOnStaThread(() =>
            {
                message!.Badges["subscriber"] = "1";
                message.InitializeBadges();
            });
            Assert.Null(reAddError);
            Assert.True(
                WaitUntil(() => message!.BadgeImages.Count == 1, timeoutMs: 5000),
                "Subscriber badge never re-published after being re-added " +
                "by mutating the dictionary following the empty clear.");
            Assert.Equal("Subscriber", message!.BadgeImages[0].Name);
            Assert.True(message.BadgeImages[0].Image.IsFrozen);
        }
        finally
        {
            RestoreFakeClient(fakeClient, originalClient);
        }
    }

    /// <summary>
    /// Issue #147 (Part B), pending-load variant: the badge dictionary is
    /// cleared and InitializeBadges runs while the setter's download is
    /// still gated in flight. When the download later completes, the stale
    /// badge must not publish — the empty compute must invalidate the
    /// pending generation / desired set.
    ///
    /// Issue #165: deterministic negative. The pre-#165 version asserted
    /// "not published" after Thread.Sleep(400) once the load task had
    /// completed — but load-task completion does not order the stale
    /// publish attempt (AttachBadgeLoadAsync's continuation), so the
    /// assertion could run before the attempt it claimed to rule out.
    /// Here a queued SynchronizationContext is installed on the setter
    /// thread: AttachBadgeLoadAsync captures it and Posts its
    /// PublishBadgeImages attempt to it when the gated load completes.
    /// The test waits on that Post signal (a positive, gated fact), pumps
    /// exactly that one attempt, and only then asserts empty — the
    /// attempt has provably run and been muted by the generation check.
    /// No wall-clock sleep is involved in the negative.
    /// </summary>
    [Fact]
    public void BadgeDictClearedWhileLoadPending_InitializeBadgesPreventsLateBadgePublish()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async (request, cancellationToken) =>
        {
            await gate.Task.ConfigureAwait(false);
            return PngResponse();
        });
        var (fakeClient, originalClient) = InstallFakeClient(handler);
        var syncContext = new QueuedSyncContext();
        try
        {
            ChatMessage? message = null;
            int immediateCount = -1;
            var error = RunOnStaThread(() =>
            {
                var previous = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(syncContext);
                try
                {
                    var created = new ChatMessage { Username = "viewer", Message = "hi" };
                    created.Badges = new Dictionary<string, string>
                    {
                        ["subscriber"] = "1",
                    };
                    created.Badges.Clear();
                    created.InitializeBadges();
                    immediateCount = created.BadgeImages.Count;
                    message = created;
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(previous);
                }
            });
            Assert.Null(error);
            Assert.NotNull(message);
            Assert.Equal(0, immediateCount);
            Assert.Equal(1, handler.CallCount);
            // Load still gated: no publish attempt can have been posted yet.
            Assert.Equal(0, syncContext.PendingCount);

            gate.SetResult();

            // Deterministic completion-not-published signal: the stale
            // Attach continuation Posts its PublishBadgeImages attempt to
            // the captured context exactly once when the load completes.
            Assert.True(
                syncContext.Posted.Wait(TimeSpan.FromSeconds(10)),
                "The stale publish attempt never posted after the gated load completed.");
            Assert.Equal(1, syncContext.PumpAll());
            Assert.Equal(0, syncContext.PendingCount);

            // The attempt ran and was muted by the emptied generation.
            Assert.Empty(message!.BadgeImages);
            Assert.Equal(1, handler.CallCount);
        }
        finally
        {
            gate.TrySetResult();
            RestoreFakeClient(fakeClient, originalClient);
            syncContext.Dispose();
        }
    }

    /// <summary>
    /// Issue #165 deterministic gate: a SynchronizationContext that queues
    /// Posts instead of running them, signalling <see cref="Posted"/> so a
    /// test can wait until ChatMessage's AttachBadgeLoadAsync has posted
    /// its PublishBadgeImages attempt and then pump that attempt itself.
    /// This gives the pending-load negative a happens-before (attempt
    /// provably enqueued, then provably executed) with no wall-clock sleep.
    /// </summary>
    private sealed class QueuedSyncContext : SynchronizationContext, IDisposable
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();

        /// <summary>Set when the first Post arrives; never reset (one attempt per test).</summary>
        public ManualResetEventSlim Posted { get; } = new(false);

        public int PendingCount => _queue.Count;

        public override void Post(SendOrPostCallback d, object? state)
        {
            _queue.Enqueue((d, state));
            Posted.Set();
        }

        public override void Send(SendOrPostCallback d, object? state)
            => throw new NotSupportedException("QueuedSyncContext does not support synchronous Send.");

        /// <summary>Executes every queued callback on the caller thread; returns how many ran.</summary>
        public int PumpAll()
        {
            var pumped = 0;
            while (_queue.TryDequeue(out var item))
            {
                item.Callback(item.State);
                pumped++;
            }
            return pumped;
        }

        public void Dispose() => Posted.Dispose();
    }

    // ------------------------------------------------------------------
    // Issue #105 pins not covered above
    // ------------------------------------------------------------------

    /// <summary>
    /// #105 AC1: the exact YouTube construction sequence with all three
    /// roles set — empty setter, direct mutation of broadcaster /
    /// moderator / subscriber, then InitializeBadges — must publish all
    /// three badges. (The single-moderator case is pinned above; this
    /// pins the owner+mod+member combination the issue names.)
    /// </summary>
    [Fact]
    public void BadgesMutatedAfterEmptySetter_AllYouTubeRoles_PublishAllBadges()
    {
        var handler = new StubHandler((request, cancellationToken) =>
            Task.FromResult(PngResponse()));
        var (fakeClient, originalClient) = InstallFakeClient(handler);
        try
        {
            ChatMessage? message = null;
            var error = RunOnStaThread(() =>
            {
                var created = new ChatMessage
                {
                    Username = "owner",
                    Message = "hi",
                    Badges = new Dictionary<string, string>(),
                };
                created.Badges["broadcaster"] = "1";
                created.Badges["moderator"] = "1";
                created.Badges["subscriber"] = "1";
                created.InitializeBadges();
                message = created;
            });

            Assert.Null(error);
            Assert.NotNull(message);
            Assert.True(
                WaitUntil(() => message!.BadgeImages.Count == 3, timeoutMs: 5000),
                "Owner/mod/member badges mutated after the empty setter never all published.");
            Assert.Equal(
                new[] { "Broadcaster", "Moderator", "Subscriber" },
                message!.BadgeImages.Select(b => b.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
            Assert.All(message.BadgeImages, b => Assert.True(b.Image.IsFrozen));
            Assert.Equal(3, handler.CallCount);
        }
        finally
        {
            RestoreFakeClient(fakeClient, originalClient);
        }
    }

    /// <summary>
    /// #105 AC3 (direct loader seam): the sighting that detects a
    /// completed-failed load must itself start/return a fresh load, not
    /// merely observe the failed (null) result.
    /// </summary>
    [Fact]
    public async Task LoadBadgeImageAsync_DetectingSightingAfterFailure_Retries()
    {
        int attempts = 0;
        var handler = new StubHandler(async (request, cancellationToken) =>
        {
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new HttpRequestException("simulated transient badge CDN failure");
            }
            return PngResponse();
        });
        var (fakeClient, originalClient) = InstallFakeClient(handler);
        try
        {
            var first = await ChatMessage.LoadBadgeImageAsync(SubscriberBadgeUrl);
            Assert.Null(first);
            Assert.Equal(1, Volatile.Read(ref attempts));

            var retry = ChatMessage.LoadBadgeImageAsync(SubscriberBadgeUrl);
            var image = await retry;
            Assert.NotNull(image);
            Assert.True(image!.IsFrozen);
            Assert.Equal(2, Volatile.Read(ref attempts));
        }
        finally
        {
            RestoreFakeClient(fakeClient, originalClient);
        }
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static HttpResponseMessage PngResponse()
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Convert.FromBase64String(PngBase64)),
        };
    }

    private static (HttpClient Fake, HttpClient Original) InstallFakeClient(
        HttpMessageHandler handler, TimeSpan? timeout = null)
    {
        var original = ChatMessage.HttpClientForTests;
        var fake = new HttpClient(handler)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(5),
        };
        ChatMessage.HttpClientForTests = fake;
        ChatMessage.ClearBadgeImageCacheForTests();
        return (fake, original);
    }

    private static void RestoreFakeClient(HttpClient fake, HttpClient original)
    {
        ChatMessage.HttpClientForTests = original;
        ChatMessage.ClearBadgeImageCacheForTests();
        fake.Dispose();
    }

    private static Exception? RunOnStaThread(Action action, int timeoutMs = 15000)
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
        if (!thread.Join(timeoutMs))
        {
            return new TimeoutException("STA action did not finish within " + timeoutMs + "ms.");
        }
        return error;
    }

    private static bool WaitUntil(Func<bool> condition, int timeoutMs = 10000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition())
            {
                return true;
            }
            Thread.Sleep(20);
        }
        return condition();
    }

    /// <summary>
    /// Polls the single-flight cache directly (without sighting the URL
    /// again through LoadBadgeImageAsync, which would itself be a fresh
    /// sighting) until the load for <paramref name="url"/> has completed.
    /// </summary>
    private static bool IsBadgeLoadCompleted(string url)
    {
        var field = typeof(ChatMessage).GetField(
                "_badgeImageCache", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("ChatMessage._badgeImageCache moved — update the #116 tests");
        var cache = field.GetValue(null)
            as ConcurrentDictionary<string, Lazy<Task<BitmapImage?>>>;
        if (cache == null || !cache.TryGetValue(url, out var lazy))
        {
            return false;
        }
        return lazy.Value.IsCompleted;
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 12 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, ChatMessageRelativePath);
                if (File.Exists(candidate))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        return null;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond;
        private int _callCount;

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        {
            _respond = respond;
        }

        public int CallCount => Volatile.Read(ref _callCount);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            return _respond(request, cancellationToken);
        }
    }
}
