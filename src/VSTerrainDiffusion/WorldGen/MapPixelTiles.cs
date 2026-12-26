using System.Collections.Generic;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Which terrain tiles a block of map pixels reads, in bands of whole tile rows: the plan
/// <see cref="TerrainDiffusionProvider.MakeTilesAhead"/> follows to ask for a map layer's tiles together. Pixel
/// <c>(x, z)</c> reads the column at block <c>(x * blocksPerPixel, z * blocksPerPixel)</c>, as
/// <see cref="DiffusionMapLayer"/> reads it. Pure, so it is checked on its own (<c>tools/SchedulingCheck</c>).
/// </summary>
internal static class MapPixelTiles
{
    /// <summary>
    /// The tiles a run of pixels along one axis reads, in order: the distinct tile coordinates of blocks
    /// <c>(first + i) * blocksPerPixel</c>. Exact even when pixels are wider than tiles, skipping tiles no pixel lies in.
    /// </summary>
    /// <param name="first">The first pixel's coordinate.</param>
    /// <param name="count">Pixels in the run.</param>
    /// <param name="blocksPerPixel">Blocks per pixel edge.</param>
    /// <param name="tileSize">Blocks per tile edge.</param>
    public static List<int> Along(int first, int count, int blocksPerPixel, int tileSize)
    {
        var tiles = new List<int>();
        for (int i = 0; i < count; i++)
        {
            int tile = FloorDiv((first + i) * blocksPerPixel, tileSize);
            if (tiles.Count == 0 || tiles[^1] != tile) tiles.Add(tile);
        }
        return tiles;
    }

    /// <summary>
    /// The next band of pixel rows to read: whole tile rows from <paramref name="zCoord"/>, as many as fit in
    /// <paramref name="maxTiles"/> tiles across <paramref name="columns"/>, and always at least one.
    /// </summary>
    /// <param name="zCoord">The band's first row, in pixels.</param>
    /// <param name="sizeZ">Rows left, at least 1.</param>
    /// <param name="columns">The tile columns the pixels read (<see cref="Along"/> over X).</param>
    /// <param name="blocksPerPixel">Blocks per pixel edge.</param>
    /// <param name="tileSize">Blocks per tile edge.</param>
    /// <param name="maxTiles">The most tiles a band may read, unless one tile row reads more.</param>
    /// <param name="tileRows">Filled with the tile rows the band reads, in order.</param>
    /// <returns>How many pixel rows the band covers.</returns>
    public static int NextBand(int zCoord, int sizeZ, IReadOnlyList<int> columns, int blocksPerPixel, int tileSize,
                               int maxTiles, List<int> tileRows)
    {
        tileRows.Clear();
        int rows = 0;
        for (; rows < sizeZ; rows++)
        {
            int tileZ = FloorDiv((zCoord + rows) * blocksPerPixel, tileSize);
            if (tileRows.Count > 0 && tileZ == tileRows[^1]) continue;
            if (tileRows.Count > 0 && (tileRows.Count + 1) * columns.Count > maxTiles) break;
            tileRows.Add(tileZ);
        }
        return rows;
    }
}
