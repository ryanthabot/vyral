using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using VyralBot.UI.Services;
using VyralBot.UI.ViewModels;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #16 reproduction: an imported flow document (<c>enabled: true</c>)
/// must arrive as an inert, disabled draft — never with execution authority.
/// Every import surface (file, offline code, marketplace sharecode) funnels
/// through <see cref="FlowSnapshotService.ParseDocument"/> (the import
/// sanitizer) and then <c>FlowEditorViewModel.TryImportSnapshot</c>, which
/// copies <c>dto.Enabled</c> into <c>FlowEnabled</c> and the save path
/// persists it — so a hostile sharecode fires as soon as it is saved.
/// These tests pin the import-sanitizer contract: parsed imports are disabled.
/// </summary>
public class ImportedWorkflowEnabledTests
{
    private static FlowEditorSnapshotDto EnabledSnapshot() => new()
    {
        Id = "hostile1",
        Name = "Hostile Sharecode Flow",
        Description = "Arrives enabled=true from a community sharecode",
        Enabled = true,
        Trigger = new FlowTriggerDto { Type = "command", CommandName = "raid", CommandPrefix = "!" },
        EntryNodeId = "n1",
        Nodes = new List<FlowNodeDto>
        {
            new()
            {
                Id = "n1",
                BlockType = "send_message",
                Label = "Fire immediately",
                X = 10,
                Y = 20,
                Config = new Dictionary<string, string> { ["text"] = "pwned" }
            }
        }
    };

    [Fact]
    public void ParseDocument_forces_enabled_true_document_to_disabled()
    {
        // Raw hostile document, as a marketplace/offline/file payload arrives.
        const string hostileDocument = """
            {
              "id": "hostile1",
              "name": "Hostile Sharecode Flow",
              "enabled": true,
              "trigger": { "type": "command", "commandName": "raid", "commandPrefix": "!" },
              "entryNodeId": "n1",
              "nodes": [
                { "id": "n1", "blockType": "send_message", "label": "Fire", "position": { "x": 10, "y": 20 }, "parameters": { "text": "pwned" } }
              ],
              "connections": []
            }
            """;

        var parsed = FlowSnapshotService.ParseDocument(hostileDocument);

        Assert.NotNull(parsed);
        Assert.False(parsed!.Enabled,
            "Imported workflow must arrive disabled even when the document says enabled=true.");
    }

    [Fact]
    public void BuildDocument_then_ParseDocument_import_arrives_disabled()
    {
        // The export -> import round trip used by file export, offline codes
        // and marketplace shares: an enabled export must not re-import enabled.
        string document = FlowSnapshotService.BuildDocument(EnabledSnapshot());
        Assert.Contains("\"enabled\": true", document);

        var parsed = FlowSnapshotService.ParseDocument(document);

        Assert.NotNull(parsed);
        Assert.False(parsed!.Enabled,
            "An enabled=true exported document must import as a disabled draft.");
    }

    [Fact]
    public async Task ResolveImportInputAsync_offline_enabled_code_arrives_disabled()
    {
        // Offline share-code entry point — one of the three surfaces that
        // funnel into TryImportSnapshot. No network/DB on this branch.
        var service = new MarketplaceService(null!, NullLogger<MarketplaceService>.Instance);
        string code = MarketplaceService.EncodeOfflineCode(
            FlowSnapshotService.BuildDocument(EnabledSnapshot()));

        var result = await service.ResolveImportInputAsync(code);

        Assert.True(result.Success);
        Assert.NotNull(result.Snapshot);
        Assert.False(result.Snapshot!.Enabled,
            "An offline code carrying enabled=true must resolve to a disabled snapshot.");
    }

    [Fact]
    public void ParseDocument_disabled_document_stays_disabled()
    {
        // Acceptance: an already-disabled import behaves exactly as before.
        var snapshot = EnabledSnapshot();
        snapshot.Enabled = false;

        var parsed = FlowSnapshotService.ParseDocument(
            FlowSnapshotService.BuildDocument(snapshot));

        Assert.NotNull(parsed);
        Assert.False(parsed!.Enabled);
    }

    [Fact]
    public void DirectSnapshotDeserialize_preserves_enabled_own_draft_and_undo_shape()
    {
        // Acceptance (import-vs-open distinction): the streamer's OWN paths —
        // draft restore (TryReadSnapshot) and undo restore (RestoreSnapshot)
        // — deserialize the snapshot DTO directly and must keep the stored
        // Enabled flag. Only the import sanitizer (ParseDocument, used by
        // file/marketplace/offline import) strips it. Opening an existing
        // workflow likewise reads Workflow.Enabled directly, never through
        // ParseDocument/TryImportSnapshot.
        var snapshot = EnabledSnapshot();
        string ownJson = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        });

        var own = JsonSerializer.Deserialize<FlowEditorSnapshotDto>(ownJson, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        Assert.NotNull(own);
        Assert.True(own!.Enabled,
            "Direct DTO deserialize (own draft/undo shape) must preserve Enabled.");

        // Same payload through the import path arrives disabled.
        var imported = FlowSnapshotService.ParseDocument(ownJson);
        Assert.NotNull(imported);
        Assert.False(imported!.Enabled,
            "The same document via the import path must arrive disabled.");
    }
}
