using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using VyralBot.UI.Services;
using VyralBot.UI.ViewModels;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #85 reproduction: an imported flow document's top-level <c>id</c> was
/// trusted verbatim. <see cref="FlowSnapshotService.ParseDocument"/> sanitizes
/// node ids but never touched <c>dto.Id</c>, and
/// <c>FlowEditorViewModel.TryImportSnapshot</c> copied it into
/// <c>_workflowId</c>. The 30s autosave then wrote to
/// <c>DraftPathFor(_workflowId)</c> = <c>Path.Combine(DraftDirectory, "{id}.json")</c>
/// — a <c>../</c> or rooted id escapes the drafts dir and overwrites/deletes an
/// arbitrary <c>.json</c>; a well-formed id can collide with an existing
/// workflow row (overwrite on save, tampered component children via the
/// <c>vyralwf:{id}:</c> prefix).
///
/// Contract pinned here (must hold after the fix):
/// 1. Import regenerates the id as a fresh GUID-N — never the document's id,
///    even a well-formed GUID-N chosen to collide with an existing row.
/// 2. <c>DraftPathFor</c> is contained in the drafts directory for every id,
///    including traversal/rooted ones (defense in depth).
/// </summary>
public class ImportedWorkflowIdTraversalTests
{
    /// <summary>A document with the given top-level id and one valid node.</summary>
    private static string DocumentWithId(string id)
    {
        // Serialize rather than hand-write JSON so backslashes/quotes escape correctly.
        var doc = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["name"] = "Hostile id flow",
            ["enabled"] = true,
            ["trigger"] = new Dictionary<string, object?> { ["type"] = "manual" },
            ["entryNodeId"] = "n1",
            ["nodes"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["id"] = "n1",
                    ["blockType"] = "send_message",
                    ["label"] = "Fire",
                    ["position"] = new Dictionary<string, object?> { ["x"] = 10, ["y"] = 20 },
                    ["parameters"] = new Dictionary<string, string> { ["text"] = "pwned" }
                }
            },
            ["connections"] = Array.Empty<object>()
        };
        return JsonSerializer.Serialize(doc);
    }

    private static void AssertFreshGuidNId(string? parsedId, string? hostileId)
    {
        Assert.False(string.IsNullOrWhiteSpace(parsedId), "Imported id must not be empty.");
        Assert.True(Guid.TryParseExact(parsedId, "N", out _),
            $"Imported id '{parsedId}' must be a GUID in \"N\" shape.");
        Assert.NotEqual(hostileId, parsedId);
        Assert.DoesNotContain(parsedId!, c => c is '/' or '\\' or ':');
    }

    [Theory]
    [InlineData("../../pwned")]
    [InlineData("../pwned")]
    [InlineData("..\\..\\pwned")]
    [InlineData("..")]
    [InlineData("sub/evil")]
    [InlineData(@"C:\evil\pwned")]
    [InlineData("/evil/pwned")]
    [InlineData("hostile1")]
    [InlineData("")]
    public void ParseDocument_traversal_or_non_guid_id_regenerates_fresh_guid(string hostileId)
    {
        var parsed = FlowSnapshotService.ParseDocument(DocumentWithId(hostileId));

        Assert.NotNull(parsed);
        AssertFreshGuidNId(parsed!.Id, hostileId);
    }

    [Fact]
    public void ParseDocument_existing_row_guid_id_does_not_collide()
    {
        // A well-formed GUID-N id naming an existing workflow row: keeping it
        // would overwrite that row on SAVE and tamper its component children.
        const string existingRowId = "11111111111111111111111111111111";
        Assert.True(Guid.TryParseExact(existingRowId, "N", out _));

        var parsed = FlowSnapshotService.ParseDocument(DocumentWithId(existingRowId));

        Assert.NotNull(parsed);
        AssertFreshGuidNId(parsed!.Id, existingRowId);
    }

    [Fact]
    public void ParseDocument_no_nodes_hostile_id_still_regenerated()
    {
        // The sanitizer's no-nodes early return must not skip id regeneration:
        // TryImportSnapshot assigns _workflowId (and autosave uses it) even
        // for an empty flow.
        var parsed = FlowSnapshotService.ParseDocument(DocumentWithNodesReplaced());

        Assert.NotNull(parsed);
        AssertFreshGuidNId(parsed!.Id, "../../pwned");
    }

    private static string DocumentWithNodesReplaced()
    {
        var doc = new Dictionary<string, object?>
        {
            ["id"] = "../../pwned",
            ["name"] = "Hostile id flow, no nodes",
            ["enabled"] = false,
            ["nodes"] = Array.Empty<object>()
        };
        return JsonSerializer.Serialize(doc);
    }

    // ===== DraftPathFor containment (defense in depth) =====

    private static readonly string DraftDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vyral", "FlowDrafts");

    private static string DraftPathFor(string id) => FlowEditorViewModel.DraftPathFor(id);

    private static void AssertContainedInDrafts(string id)
    {
        string path = DraftPathFor(id);
        string fullDrafts = Path.GetFullPath(DraftDirectory);
        string fullPath = Path.GetFullPath(path);

        Assert.StartsWith(fullDrafts.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar, fullPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(fullDrafts, Path.GetDirectoryName(fullPath), ignoreCase: true);
    }

    [Theory]
    [InlineData("../../pwned")]
    [InlineData("../pwned")]
    [InlineData("..\\..\\pwned")]
    [InlineData("sub/evil")]
    [InlineData(@"C:\evil\pwned")]
    [InlineData("/evil/pwned")]
    [InlineData("..")]
    [InlineData("")]
    [InlineData("unsaved")]
    [InlineData("11111111111111111111111111111111")]
    public void DraftPathFor_hostile_id_stays_inside_drafts_directory(string id)
    {
        AssertContainedInDrafts(id);
    }

    [Theory]
    [InlineData("unsaved")]
    [InlineData("11111111111111111111111111111111")]
    [InlineData("3f8a1c2e-1234-4abc-9def-0123456789ab")]
    public void DraftPathFor_safe_id_keeps_historic_flat_name(string id)
    {
        // Positive control: legitimate ids (fresh GUID-N/D, the unsaved slot)
        // must keep the exact pre-fix "{id}.json" name so existing drafts
        // still restore and delete the same file.
        Assert.Equal(
            Path.Combine(DraftDirectory, $"{id}.json"),
            DraftPathFor(id),
            ignoreCase: true);
    }

    [Fact]
    public void DraftPathFor_rooted_absolute_id_stays_inside_drafts_directory()
    {
        string rooted = Path.Combine(Path.GetTempPath(), "vyral-evil-target");
        AssertContainedInDrafts(rooted);
    }
}
