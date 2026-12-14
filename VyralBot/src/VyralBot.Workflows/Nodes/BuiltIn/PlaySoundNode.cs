using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using VyralBot.Core.Services.Audio;
using VyralBot.Workflows.Models;
using VyralBot.Workflows.Runtime;
using ExecutionContext = VyralBot.Workflows.Runtime.ExecutionContext;

namespace VyralBot.Workflows.Nodes;

/// <summary>
/// Plays a sound from the Sounds library via the Core <see cref="ISoundService"/>.
/// Config: "SoundName" (file name as listed on the Audio &amp; Sounds page,
/// variable-substituted, e.g. "subscribe.wav"), optional "Volume" (0-100,
/// default 100 — mapped onto the service's 0..1 float).
/// Playback honors the streamer/stream sound settings; a missing sound — or
/// one that played nowhere because every output is off — fails the node so
/// the error branch can route around it (see WorkflowRuntime).
/// </summary>
public class PlaySoundNode : INode
{
    public string Type => "play_sound";
    public string Category => "Utility";
    public string Title => "Play Sound";

    public async Task<NodeResult> ExecuteAsync(WorkflowNode node, ExecutionContext ctx)
    {
        var sounds = ctx.Services.GetService<ISoundService>();
        if (sounds is null)
            return NodeResult.Fail("ISoundService is not available");

        var name = ctx.Substitute(NodeConfig.Get(node, "SoundName")).Trim();
        if (string.IsNullOrWhiteSpace(name))
            return NodeResult.Fail("No sound name configured");

        // Volume is configured as 0-100 (block default 100); PlaySoundFileAsync
        // takes a 0..1 float. Out-of-range or unparsable values clamp to the
        // nearest end / fall back to full volume rather than failing the flow.
        var volumeRaw = ctx.Substitute(NodeConfig.Get(node, "Volume", "100"));
        var volumePercent = int.TryParse(volumeRaw, out var parsed)
            ? Math.Clamp(parsed, 0, 100)
            : 100;

        // By-name playback contract: PlaySoundFileAsync returns false when
        // nothing played, but existence is still checked here first so a
        // missing file gets its specific not-found failure (#459).
        if (!sounds.SoundFileExists(name))
        {
            ctx.Logger.LogInformation(
                "[workflow] play_sound: '{SoundName}' is not in the sounds library ({SoundsDirectory})",
                name, sounds.GetSoundsDirectory());
            return NodeResult.Fail($"Sound '{name}' not found in the sounds library");
        }

        try
        {
            var played = await sounds.PlaySoundFileAsync(name, volumePercent / 100f).ConfigureAwait(false);
            if (!played)
            {
                // Existing file, but nothing played: both sound outputs are
                // off, or stream-only playback has no broadcaster available.
                ctx.Logger.LogInformation(
                    "[workflow] play_sound: '{SoundName}' did not play (no enabled sound output)", name);
                return NodeResult.Fail(
                    $"Playing sound '{name}' failed: no sound output played it (streamer/stream sounds disabled, or the audio broadcast is unavailable)");
            }

            return NodeResult.Success(name);
        }
        catch (Exception ex)
        {
            ctx.Logger.LogInformation("[workflow] play_sound: playing '{SoundName}' failed: {Error}", name, ex.Message);
            return NodeResult.Fail($"Playing sound '{name}' failed: {ex.Message}");
        }
    }
}
