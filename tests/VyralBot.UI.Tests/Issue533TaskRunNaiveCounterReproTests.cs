using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #533 — regression coverage for migrating
/// <c>EventBusPublishOrderingTests.TaskRunPublishLines</c> from its naive
/// brace counter to <see cref="SourcePin.ExtractBalancedBlock"/>.
///
/// Reproduced before the migration (both directions): a close brace in a
/// string literal before <c>PublishAsync(</c> truncated the Task.Run
/// block so the wrapped publish was missed (false negative — the pin
/// vacuously passed over a real enqueue-order violation), and an open
/// brace in a string overran the block and attributed an outside direct
/// publish to the Task.Run (false positive). Against SourcePin-backed
/// extraction both shapes resolve correctly; these tests are the
/// mutation-sensitive counterparts of the migrated pin (the pin itself
/// must still fail when a real chat service wraps a publish in Task.Run).
///
/// The same #533 grep migrated the other raw-source naive helpers
/// (<c>Issue333…IsInsideStateLockBlock</c>, <c>Issue413…IsInsideLockBlock</c>,
/// <c>TwitchIrcSerializedSends492…ExtractBody</c> slice-to-next-signature).
/// Justified exceptions, left in place: <c>CurrencyFake…FindMatching</c>
/// and the <c>FixedDelay300GuardTests</c>/<c>ReasonPhraseScrubbing189Tests</c>
/// paren/masking helpers all run on already string-stripped/masked text
/// (or are the string-aware maskers themselves); SourcePin offers no
/// paren matching and they need position-preserving masked output.
/// </summary>
public class Issue533TaskRunNaiveCounterReproTests
{
    private static List<int> TaskRunPublishLines(string source)
        => EventBusPublishOrderingTests.TaskRunPublishLines(source);

    private static int TaskRunLine(string source)
        => source.Split('\n')
            .Select((l, i) => (Line: i + 1, Text: l))
            .Single(l => l.Text.Contains("Task.Run(", StringComparison.Ordinal)).Line;

    [Fact]
    public void CloseBraceInString_BeforePublishAsync_IsStillDetected()
    {
        var source = """
            class C
            {
                void M()
                {
                    _ = Task.Run(async () => {
                        var marker = "}";
                        await bus.PublishAsync(evt);
                    });
                }
            }
            """;

        var lines = TaskRunPublishLines(source);

        Assert.Contains(TaskRunLine(source), lines);
    }

    [Fact]
    public void OpenBraceInString_DoesNotPullOutsidePublishIntoTaskRun()
    {
        var source = """
            class C
            {
                void M()
                {
                    _ = Task.Run(async () => {
                        var marker = "{";
                        DoNotPublish();
                    });
                    await bus.PublishAsync(evt);
                }
            }
            """;

        var lines = TaskRunPublishLines(source);

        Assert.Empty(lines);
    }

    [Fact]
    public void CloseBraceInComment_BeforePublishAsync_IsStillDetected()
    {
        var source = """
            class C
            {
                void M()
                {
                    _ = Task.Run(async () => {
                        // a stray } in a comment must not end the block
                        await bus.PublishAsync(evt);
                    });
                }
            }
            """;

        var lines = TaskRunPublishLines(source);

        Assert.Contains(TaskRunLine(source), lines);
    }

    [Fact]
    public void BracedPublishWithoutTricks_IsDetected()
    {
        var source = """
            class C
            {
                void M()
                {
                    _ = Task.Run(async () => {
                        await bus.PublishAsync(evt);
                    });
                }
            }
            """;

        var lines = TaskRunPublishLines(source);

        Assert.Contains(TaskRunLine(source), lines);
    }

    [Fact]
    public void SafePublishAsyncCallInsideTaskRun_IsNotFlagged()
    {
        // The pre-existing exclusion is preserved: SafePublishAsync(...)
        // call sites invoke the helper, they are not the wrapper being
        // hunted (its name contains the "PublishAsync(" substring).
        var source = """
            class C
            {
                void M()
                {
                    _ = Task.Run(async () => {
                        _ = SafePublishAsync(evt, nameof(Evt));
                    });
                }
            }
            """;

        var lines = TaskRunPublishLines(source);

        Assert.Empty(lines);
    }
}
