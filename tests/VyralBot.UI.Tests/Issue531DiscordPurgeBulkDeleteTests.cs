using System;
using System.IO;
using System.Linq;
using VyralBot.Integrations.Discord;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #531 reproduction / regression tests for Discord purge.
///
/// Discord rejects a bulk-delete request wholesale when any message in
/// the batch is 14 days old or older (bulk deletion is <14-day only,
/// documented on IDiscordService.PurgeMessagesAsync). The pre-fix
/// implementation fetched the newest <c>count</c> messages and passed
/// the entire list to <c>DeleteMessagesAsync</c> (single-delete only
/// when exactly one message), with no age partitioning — so in a slow
/// channel whose newest messages straddle the 14-day line, Discord
/// rejected the whole batch and NOTHING was deleted.
///
/// Correct behaviour pinned here (source-pin, because
/// <c>PurgeMessagesAsync</c> drives a concrete Discord.Net
/// <c>SocketTextChannel</c>/gateway that cannot be faked in-process):
///   1. messages are partitioned by the 14-day bulk-delete cutoff
///      (a <c>TimeSpan.FromDays(14)</c> cutoff against each message's
///      creation timestamp) BEFORE any bulk delete;
///   2. the unpartitioned fetched list is never handed to
///      <c>DeleteMessagesAsync</c>;
///   3. the too-old remainder is handled per-message (single-delete)
///      and the result reports deleted vs skipped counts honestly,
///      instead of claiming the full fetched count was deleted;
///   4. the existing count-range and empty-channel guards stay.
/// </summary>
public class Issue531DiscordPurgeBulkDeleteTests
{
    private static string ReadDiscordServiceSource()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root (VyralBot/src/VyralBot.Integrations/Discord/DiscordService.cs) from " +
                AppContext.BaseDirectory);
        var path = Path.Combine(root, "VyralBot/src/VyralBot.Integrations/Discord/DiscordService.cs");
        Assert.True(File.Exists(path), $"Expected source file at {path}");
        return File.ReadAllText(path);
    }

    private static string ReadPurgeBody(string source)
        => SourcePin.ExtractMethodBody(source, "public async Task<string> PurgeMessagesAsync");

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, "VyralBot/src/VyralBot.Integrations/Discord/DiscordService.cs");
                if (File.Exists(candidate))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        return null;
    }

    [Fact]
    public void Purge_MixedAgeBatch_UnpartitionedListMustNotGoToBulkDelete()
    {
        var source = ReadDiscordServiceSource();
        var body = ReadPurgeBody(source);

        // The 14-day cutoff must be encoded in production code.
        Assert.True(source.Contains("FromDays(14)", StringComparison.Ordinal),
            "Purge must partition by Discord's 14-day bulk-delete cutoff " +
            "(TimeSpan.FromDays(14) against each message's creation timestamp). " +
            "Pre-fix the cutoff exists only in the IDiscordService doc comment.");

        // The whole fetched list must never be handed to bulk-delete:
        // a single >=14-day message in it makes Discord reject the
        // entire batch and nothing is deleted (#531).
        Assert.False(body.Contains("DeleteMessagesAsync(messages)", StringComparison.Ordinal),
            "Purge passed the entire unpartitioned fetched list to DeleteMessagesAsync. " +
            "A batch straddling the 14-day line is rejected wholesale by Discord, " +
            "so nothing is deleted. Bulk-delete only the <14-day subset.");

        Assert.Contains("DeleteMessagesAsync(", body);
    }

    [Fact]
    public void Purge_PartitionPrecedesBulkDelete_OldRemainderSingleDeletedOrReportedSkipped()
    {
        var source = ReadDiscordServiceSource();
        var body = ReadPurgeBody(source);

        // Partitioning (by creation time, or a Partition/eligible helper
        // invoked with the messages) must happen before the bulk call.
        var partitionMarkers = new[] { "CreatedAt", "eligible", "Partition" };
        var partitionAt = partitionMarkers
            .Select(m => body.IndexOf(m, StringComparison.Ordinal))
            .Where(i => i >= 0)
            .DefaultIfEmpty(-1)
            .Min();
        var bulkAt = body.IndexOf("DeleteMessagesAsync(", StringComparison.Ordinal);

        Assert.True(partitionAt >= 0,
            "PurgeMessagesAsync never partitions fetched messages by age " +
            "(no CreatedAt / eligible / Partition reference in the method body).");
        Assert.True(bulkAt > partitionAt,
            "Age partitioning must precede the bulk-delete call.");

        // Too-old remainder: per-message single-delete path must exist
        // (DeleteMessageAsync) beyond the old exactly-one-message case,
        // looping over the old subset.
        Assert.Contains("DeleteMessageAsync(", body);

        // Honest reporting: the result must distinguish deleted from
        // skipped (too-old / failed) instead of always claiming the
        // full fetched count was deleted.
        Assert.True(body.Contains("skipped", StringComparison.OrdinalIgnoreCase),
            "Purge result must honestly report skipped (too-old or failed) " +
            "counts separately from deleted counts.");
    }

    [Theory]
    // Younger than 14 days -> bulk-deletable.
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(13)]
    public void IsBulkDeletableMessage_YoungerThan14Days_IsEligible(int ageDays)
    {
        var now = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        Assert.True(DiscordService.IsBulkDeletableMessage(now.AddDays(-ageDays), now));
    }

    [Fact]
    public void IsBulkDeletableMessage_JustUnder14Days_IsEligible()
    {
        var now = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        var justUnder = now - TimeSpan.FromDays(14) + TimeSpan.FromSeconds(1);
        Assert.True(DiscordService.IsBulkDeletableMessage(justUnder, now));
    }

    [Theory]
    // Exactly 14 days is NOT younger than 14 days; older is not either.
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(30)]
    public void IsBulkDeletableMessage_14DaysOrOlder_IsNotEligible(int ageDays)
    {
        var now = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        Assert.False(DiscordService.IsBulkDeletableMessage(now.AddDays(-ageDays), now));
    }

    [Fact]
    public void IsBulkDeletableMessage_MixedAgeBatch_PartitionsToEligibleSubsetOnly()
    {
        // The #531 scenario: newest messages of a slow channel straddle
        // the 14-day line. Only the eligible subset may go to bulk-delete;
        // the rest take the single-delete path instead of sinking it.
        var now = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        var agesDays = new[] { 0, 3, 13, 14, 21 };
        var eligible = agesDays
            .Select(age => now.AddDays(-age))
            .Where(created => DiscordService.IsBulkDeletableMessage(created, now))
            .ToList();

        Assert.Equal(3, eligible.Count);
        Assert.DoesNotContain(eligible, c => c <= now - TimeSpan.FromDays(14));
    }

    [Fact]
    public void Purge_ExistingGuards_StillPresent()
    {
        // Control pin: these pass pre- and post-fix and guard against
        // the fix breaking the surrounding contract.
        var body = ReadPurgeBody(ReadDiscordServiceSource());

        Assert.Contains("count is < 1 or > 100", body);
        Assert.Contains("No messages found to delete", body);
        // Bulk-delete requires at least 2 messages: a solo eligible
        // message must go through single-delete, not bulk.
        Assert.Contains("DeleteMessageAsync(", body);
    }
}
