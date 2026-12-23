using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Valleys;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Footprint: the terrain the water reads, so that pregeneration can store it and
/// <see cref="StoredTerrainGate"/> can tell whether a chunk's water would run the model.
///
/// It reaches much further than the chunk's own footprint (<see cref="TerrainFootprint"/>). A chunk's
/// water is taken from the boxes it lies in, and solving one box reads the fine terrain of every box
/// within the water reach of it (<see cref="ValleyRivers.Reads"/>): with 512-block boxes and reach
/// 3, about 1,800 blocks out.
/// </summary>
public sealed partial class WorldWater
{
    /// <summary>
    /// The block rectangles whose terrain the water of chunk column (<paramref name="chunkX"/>,
    /// <paramref name="chunkZ"/>) reads, one per box. Reads nothing and generates nothing.
    /// </summary>
    public List<BlockRect> TerrainReadForChunk(int chunkX, int chunkZ)
    {
        var solved = new HashSet<BoxCoord>(BoxesUnder(chunkX, chunkZ));
        return ReadRectangles(solved);
    }

    /// <summary>
    /// The block rectangles whose terrain the water of every chunk column within
    /// <paramref name="bounds"/> reads, one per box, keeping only the boxes
    /// <paramref name="solvedHere"/> accepts as being solved for the area: for a pregeneration over a
    /// shape, the boxes it reaches.
    /// </summary>
    /// <param name="bounds">A rectangle around the area, maximum exclusive.</param>
    /// <param name="solvedHere">Whether a box solved for some column of <paramref name="bounds"/>
    /// belongs to the area; given the box's block rectangle.</param>
    public List<BlockRect> TerrainReadForArea(BlockRect bounds, Func<BlockRect, bool> solvedHere)
    {
        (int i0, int j0) = _provider.CoarseCellOfBlock(bounds.MinX, bounds.MinZ);
        (int i1, int j1) = _provider.CoarseCellOfBlock(bounds.MaxX - 1, bounds.MaxZ - 1);

        var solved = new HashSet<BoxCoord>();
        for (int i = i0; i <= i1; i++)
        for (int j = j0; j <= j1; j++)
        {
            if (solvedHere(BoxRectangle(new BoxCoord(i, j)))) solved.Add(new BoxCoord(i, j));
        }
        return ReadRectangles(solved);
    }

    /// <summary>The rectangles <see cref="ReadInput"/> reads to solve each of <paramref name="solved"/>.</summary>
    private List<BlockRect> ReadRectangles(HashSet<BoxCoord> solved)
    {
        var read = new HashSet<BoxCoord>();
        foreach (BoxCoord box in solved)
        foreach (BoxCoord neighbour in _solver.Reads(box))
            read.Add(neighbour);

        var rectangles = new List<BlockRect>(read.Count);
        foreach (BoxCoord box in read) rectangles.Add(ReadRectangle(box));
        return rectangles;
    }

    /// <summary>A box's blocks, maximum exclusive.</summary>
    private BlockRect BoxRectangle(BoxCoord box)
    {
        (int x0, int z0) = _provider.CoarseCellBox(box.Row, box.Column);
        return new BlockRect(x0, z0, x0 + _box, z0 + _box);
    }

    /// <summary>
    /// What <see cref="ReadInput"/> reads of a box: the box, widened to whole chunks when Rivers'
    /// valleys are lowered into it, since those are sampled chunk by chunk. Its hollows are found within that
    /// square alone (<see cref="OpenSea.HollowsWithin"/>), so they read nothing further.
    /// </summary>
    private BlockRect ReadRectangle(BoxCoord box)
    {
        BlockRect rect = BoxRectangle(box);
        if (_valleys == null) return rect;
        return new BlockRect(FloorDiv(rect.MinX, ChunkBlocks) * ChunkBlocks, FloorDiv(rect.MinZ, ChunkBlocks) * ChunkBlocks,
            (FloorDiv(rect.MaxX - 1, ChunkBlocks) + 1) * ChunkBlocks, (FloorDiv(rect.MaxZ - 1, ChunkBlocks) + 1) * ChunkBlocks);
    }
}
