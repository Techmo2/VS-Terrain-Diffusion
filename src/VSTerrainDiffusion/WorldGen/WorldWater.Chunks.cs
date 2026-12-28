using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Valleys;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Chunks: a chunk's water put together from the solved boxes it lies in.
/// </summary>
public sealed partial class WorldWater
{
    /// <summary>The water of a chunk, if every box it lies in is solved.</summary>
    /// <remarks>Boxes do not line up with chunks (a box starts a block before a chunk does), so a chunk's
    /// columns can come from up to four boxes.</remarks>
    private bool TryAssemble(int chunkX, int chunkZ, out SettledWater water)
    {
        water = null;
        var boxes = new List<BoxWater>(4);
        foreach (BoxCoord box in BoxesUnder(chunkX, chunkZ))
        {
            if (!_boxes.TryGetValue(box, out BoxWater solved)) return false;
            boxes.Add(solved);
        }

        // The chunk's columns' lake tops
        short[] lakeTop = null;
        int x0 = chunkX * ChunkBlocks, z0 = chunkZ * ChunkBlocks;
        foreach (BoxWater box in boxes)
        {
            if (box.LakeTop == null) continue;
            int fromX = Math.Max(x0, box.BlockX), toX = Math.Min(x0 + ChunkBlocks, box.BlockX + box.Size);
            int fromZ = Math.Max(z0, box.BlockZ), toZ = Math.Min(z0 + ChunkBlocks, box.BlockZ + box.Size);
            for (int z = fromZ; z < toZ; z++)
            for (int x = fromX; x < toX; x++)
            {
                int cell = (z - box.BlockZ) * box.Size + x - box.BlockX, column = (z - z0) * ChunkBlocks + x - x0;
                if (box.LakeTop[cell] != 0) (lakeTop ??= new short[ChunkBlocks * ChunkBlocks])[column] = box.LakeTop[cell];
            }
        }

        water = lakeTop == null ? SettledWater.Dry : new SettledWater(lakeTop);
        return true;
    }
}
