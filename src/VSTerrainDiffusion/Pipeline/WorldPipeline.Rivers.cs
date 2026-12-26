using System.Collections.Generic;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Pipeline.Rivers;
using VSTerrainDiffusion.Tensors;

namespace VSTerrainDiffusion.Pipeline;

/// <summary>
/// River control: the latent steps of a base model that reads rivers
/// (<see cref="BaseModelSpec.CarvesRivers"/>) steered along the rivers other mods draw for it: the
/// drawing of the world's river input sources (<see cref="Api.RiverInputs"/>: Rivers' network, Watersheds'
/// streams, any mod's own), handed in as <see cref="RiverInputs"/>. Both steps are steered from the start,
/// or only the second when the first is the draft sources route on (<see cref="Api.DraftFinish.Refine"/>); with
/// <see cref="Api.DraftFinish.Redraw"/> the unsteered first step runs once more, as the draft alone. Nothing is
/// routed here. The decoder then decodes the steered latents as
/// usual.
/// </summary>
/// <remarks>
/// This mod used to route rivers of its own and steer the model along them (on the model's own draft or on
/// the coarse map, with curves, levels and shaped valleys). That code was moved out on 2026-12-19, to become
/// a separate mod one day (the VSDiffusionRivers project); such a mod would draw its rivers through the
/// river input API like any other.
/// </remarks>
public sealed partial class WorldPipeline
{
    /// <summary>The river-aware base, steered; null when river control is off.</summary>
    private readonly IModelRunner _controlledModel;

    /// <summary>How strongly the world's river model follows the rivers (its <c>control_scale</c>).</summary>
    private readonly float _riverStrength;

    /// <summary>Whether the latent steps are steered along rivers (the world's base model reads them).</summary>
    internal bool RiverControlOn => _controlledModel != null;

    /// <summary>
    /// The world's river input sources' drawing, which steers the latent steps; null for none, which draws
    /// nothing (every window's control image empty: the model is told nothing and makes the terrain it
    /// would unsteered).
    /// </summary>
    public IRiverControlSource RiverInputs { private get; init; }

    /// <summary>
    /// The control images of a batch of latent windows and the strength each is steered at: the rivers
    /// under each window's 64 latent pixels, which are 64 x <see cref="_latentCompression"/> native
    /// pixels from its first, from the world's river input sources.
    /// </summary>
    /// <param name="windowIndices">The windows (channel, I, J).</param>
    /// <param name="scratch">Where the images come from; the caller's model step.</param>
    /// <param name="drawn">Whether to read the drawing; false leaves every image empty (the draft).</param>
    /// <returns>[batch, <see cref="ControlImage.Channels"/>, size, size] and [batch].</returns>
    private (float[] Control, float[] Scale) RiverControlBatch(IReadOnlyList<int[]> windowIndices, Scratch scratch,
                                                               bool drawn = true)
    {
        int size = LatentTileSize * _latentCompression;
        int batch = windowIndices.Count, image = ControlImage.Channels * size * size;
        float[] control = scratch.Floats(batch * image);
        float[] scale = scratch.Floats(batch);
        float[] levels = scratch.Floats(size * size);
        byte[] streams = scratch.Bytes(size * size), cover = scratch.Bytes(size * size);

        for (int b = 0; b < batch; b++)
        {
            (int i0, int j0, _) = RiverWindowOf(windowIndices[b]);
            scale[b] = _riverStrength;
            if (RiverInputs == null || !drawn) continue; // the window's image stays all zeros: nothing drawn, nothing said
            RiverInputs.Window(i0, j0, size, streams, levels, cover);
            ControlImage.Encode(streams, levels, cover, size, control, b * image);
        }
        return (control, scale);
    }

    /// <summary>
    /// The river window a latent window is steered by: <see cref="IRiverControlSource.Window"/>'s first native
    /// row and column, and its side, 64 x <see cref="_latentCompression"/> native pixels.
    /// </summary>
    /// <param name="windowIndex">The latent window (channel, I, J).</param>
    private (int Row, int Column, int Size) RiverWindowOf(int[] windowIndex) =>
        (windowIndex[1] * LatentTileStride * _latentCompression,
         windowIndex[2] * LatentTileStride * _latentCompression,
         LatentTileSize * _latentCompression);

    /// <summary>The controlled model's timings and the rivers' progress, for <see cref="ModelTimingSummary"/>; empty when off.</summary>
    private string RiverTimingSummary => !RiverControlOn
        ? ""
        : $", river control [{_controlledModel.Backend}] {_controlledModel.RunCount} calls/{_controlledModel.RunItems} items/" +
          $"{_controlledModel.RunMilliseconds} ms{DraftTimingSummary}, {RiverInputs?.Status ?? "no river inputs"}";

    /// <summary>
    /// Forgets the drawings (the world or its seed changed). The draft blocks they may be routed on are kept by the
    /// provider's draft line, which forgets them with the caches it clears.
    /// </summary>
    private void ResetRivers() => RiverInputs?.Reset();
}
