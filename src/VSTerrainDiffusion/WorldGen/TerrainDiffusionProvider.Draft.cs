using System;
using VSTerrainDiffusion.Api;
using VSTerrainDiffusion.Pipeline;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The draft side of the provider, for <see cref="Api.DraftMap"/> and routes reading beyond their draft: the model's
/// draft of the terrain read block by block from anywhere in the world, computed on the device where it is not kept.
/// </summary>
public sealed partial class TerrainDiffusionProvider
{
    /// <summary>Whether the world has a draft: its base model reads rivers.</summary>
    internal bool HasDraft => _pipeline.HasDraft;

    /// <summary>Native pixels per latent pixel: the draft's resolution.</summary>
    internal int LatentCompression => _pipeline.LatentCompression;

    /// <summary>
    /// One draft block (<see cref="WorldPipeline.DraftBlockPixels"/> latent pixels square, metres, row-major): at
    /// once if it is kept, which needs no turn on the device (the one read of the pipeline outside the scheduler:
    /// a kept block never changes); otherwise computed on the device as served work
    /// (<see cref="InferenceScheduler.RunServed"/>): at once on a thread holding the device, else waiting its turn as a
    /// tile at the block's centre would, or as the window being drawn would if that is sooner, unless the tile
    /// holding the device waits on the caller and runs it first. Any thread may ask, drawings included.
    /// </summary>
    /// <param name="blockRow">The block's row: its first latent row over <see cref="WorldPipeline.DraftBlockPixels"/>.</param>
    /// <param name="blockColumn">The block's column.</param>
    internal float[] DraftBlock(int blockRow, int blockColumn)
    {
        float[] kept = _pipeline.KeptDraftBlock(blockRow, blockColumn);
        if (kept != null) return kept;

        const int pixels = WorldPipeline.DraftBlockPixels;
        int blocksPerPixel = _pipeline.LatentCompression * _settings.Scale;
        int centreX = _settings.OriginBlockX + (blockColumn * pixels + pixels / 2) * blocksPerPixel;
        int centreZ = _settings.OriginBlockZ + (blockRow * pixels + pixels / 2) * blocksPerPixel;
        long urgency = Math.Min(UrgencyOf(FloorDiv(centreX, _tileSize), FloorDiv(centreZ, _tileSize)), DrawingGuard.Urgency);
        return _scheduler.RunServed(urgency, () => _pipeline.DraftBlock(blockRow, blockColumn));
    }
}
