using System;
using System.Collections.Generic;
using System.Linq;
using VSTerrainDiffusion.Api;
using VSTerrainDiffusion.Pipeline;
using VSTerrainDiffusion.Scheduling;
using VSTerrainDiffusion.WorldGen.Device;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The draft side of the provider, for the river sources routing on it and for <see cref="Api.DraftMap"/>: the model's
/// draft of the terrain read block by block from anywhere in the world, made by the device's draft line
/// (<see cref="DraftLine"/>) and published, so a made block is read without asking anyone.
///
/// <para>The draft waits on nothing but the device (layer 1, <see cref="SchedulerThreads"/>), so the river drawing
/// workers - and code inside a drawing on any thread - may wait for it; they ask through the river routing consumer,
/// at the urgency of the window being drawn. Everyone else asks through the draft map's, at the urgency of a tile at
/// the block's centre.</para>
/// </summary>
public sealed partial class TerrainDiffusionProvider
{
    /// <summary>Whether the world has a draft: its base model reads rivers.</summary>
    internal bool HasDraft => _draftLine != null;

    /// <summary>Native pixels per latent pixel: the draft's resolution.</summary>
    internal int LatentCompression => _pipeline.LatentCompression;

    /// <summary>
    /// One draft block (<see cref="WorldPipeline.DraftBlockPixels"/> latent pixels square, metres, row-major): at once
    /// if it is published, else made by the device and waited for on the calling thread's own signal.
    /// </summary>
    /// <param name="blockRow">The block's row: its first latent row over <see cref="WorldPipeline.DraftBlockPixels"/>.</param>
    /// <param name="blockColumn">The block's column.</param>
    /// <exception cref="InvalidOperationException">The world has no draft, or the calling thread makes products.</exception>
    internal float[] DraftBlock(int blockRow, int blockColumn)
    {
        DraftLine line = _draftLine ?? throw new InvalidOperationException("This world's model reads no rivers, so it has no draft.");
        long key = DraftLine.KeyOf(blockRow, blockColumn);
        if (line.TryGetPublished(key, out float[] block)) return block;
        return DraftConsumerForCaller().Get(key, DraftUrgency(blockRow, blockColumn));
    }

    /// <summary>
    /// The draft over latent pixels [row0, row1) x [column0, column1), metres, row-major: every block it covers asked
    /// for at once, so the device makes them in the same rounds, then copied out.
    /// </summary>
    /// <param name="row0">First latent row.</param>
    /// <param name="column0">First latent column.</param>
    /// <param name="row1">Latent row after the last.</param>
    /// <param name="column1">Latent column after the last.</param>
    /// <exception cref="InvalidOperationException">The world has no draft, or the calling thread makes products.</exception>
    internal float[] ReadDraft(int row0, int column0, int row1, int column1)
    {
        if (_draftLine == null) throw new InvalidOperationException("This world's model reads no rivers, so it has no draft.");

        List<(int Row, int Column)> blocks = WorldPipeline.DraftBlocksCovering(row0, column0, row1, column1).ToList();
        long[] keys = blocks.Select(block => DraftLine.KeyOf(block.Row, block.Column)).ToArray();
        (int centreRow, int centreColumn) = blocks[blocks.Count / 2];
        float[][] made = DraftConsumerForCaller().ForCurrentThread().GetAll(keys, DraftUrgency(centreRow, centreColumn));

        var byBlock = new Dictionary<(int Row, int Column), float[]>(blocks.Count);
        for (int i = 0; i < blocks.Count; i++) byBlock[blocks[i]] = made[i];
        return WorldPipeline.AssembleDraft(row0, column0, row1, column1, (row, column) => byBlock[(row, column)]);
    }

    /// <summary>
    /// The draft consumer the calling thread asks through: river routing's for a drawing worker or code inside a
    /// drawing, the draft map's otherwise.
    /// </summary>
    private TileConsumer<float[]> DraftConsumerForCaller() =>
        SchedulerThreads.CurrentLayer == SchedulerThreads.Drawer || DrawingGuard.IsDrawing ? _routingDraft : _mapDraft;

    /// <summary>
    /// A draft block's urgency: the window being drawn's inside a drawing, else a tile's at the block's centre;
    /// whichever is sooner.
    /// </summary>
    private long DraftUrgency(int blockRow, int blockColumn)
    {
        const int pixels = WorldPipeline.DraftBlockPixels;
        int blocksPerPixel = _pipeline.LatentCompression * _settings.Scale;
        int centreX = _settings.OriginBlockX + (blockColumn * pixels + pixels / 2) * blocksPerPixel;
        int centreZ = _settings.OriginBlockZ + (blockRow * pixels + pixels / 2) * blocksPerPixel;
        return Math.Min(UrgencyOf(FloorDiv(centreX, _tileSize), FloorDiv(centreZ, _tileSize)), DrawingGuard.Urgency);
    }
}
