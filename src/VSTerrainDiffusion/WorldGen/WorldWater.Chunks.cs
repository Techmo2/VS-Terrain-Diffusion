using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Valleys;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Chunks: a chunk's water put together from the solved boxes it lies in, and the current a river carries
/// through a lake.
/// </summary>
public sealed partial class WorldWater
{
    /// <summary>
    /// The water of a chunk and the river cells of the chunks within <paramref name="halo"/> of it, if every box
    /// they lie in is solved.
    /// </summary>
    /// <remarks>Boxes do not line up with chunks (a box starts a block before a chunk does), so a chunk's
    /// columns can come from up to four boxes.</remarks>
    private bool TryAssemble(int chunkX, int chunkZ, int halo, out SettledWater water)
    {
        water = null;
        var boxes = new List<BoxWater>(4);
        foreach (BoxCoord box in BoxesUnder(chunkX, chunkZ, halo))
        {
            if (!_boxes.TryGetValue(box, out BoxWater solved)) return false;
            boxes.Add(solved);
        }

        // The chunk's own columns: lake tops and ground moved to fit the trunks
        short[] lakeTop = null, shift = null;
        int x0 = chunkX * ChunkBlocks, z0 = chunkZ * ChunkBlocks;
        foreach (BoxWater box in boxes)
        {
            if (box.LakeTop == null && box.GroundShift == null) continue;
            int fromX = Math.Max(x0, box.BlockX), toX = Math.Min(x0 + ChunkBlocks, box.BlockX + box.Size);
            int fromZ = Math.Max(z0, box.BlockZ), toZ = Math.Min(z0 + ChunkBlocks, box.BlockZ + box.Size);
            for (int z = fromZ; z < toZ; z++)
            for (int x = fromX; x < toX; x++)
            {
                int cell = (z - box.BlockZ) * box.Size + x - box.BlockX, column = (z - z0) * ChunkBlocks + x - x0;
                if (box.LakeTop != null && box.LakeTop[cell] != 0)
                    (lakeTop ??= new short[ChunkBlocks * ChunkBlocks])[column] = box.LakeTop[cell];
                if (box.GroundShift != null && box.GroundShift[cell] != 0)
                    (shift ??= new short[ChunkBlocks * ChunkBlocks])[column] = box.GroundShift[cell];
            }
        }

        // The river cells of the chunk and those around it
        List<RiverCell> rivers = null;
        for (int dz = -halo; dz <= halo; dz++)
        for (int dx = -halo; dx <= halo; dx++)
        {
            long key = ChunkKey(chunkX + dx, chunkZ + dz);
            foreach (BoxWater box in boxes)
            {
                if (box.Rivers.TryGetValue(key, out RiverCell[] cells)) (rivers ??= new List<RiverCell>()).AddRange(cells);
            }
        }

        water = lakeTop == null && shift == null && rivers == null
            ? SettledWater.Dry
            : new SettledWater(lakeTop, rivers?.ToArray() ?? Array.Empty<RiverCell>(), shift);
        return true;
    }

    /// <summary>A chunk's key among a box's river cells: X in the high half, Z in the low.</summary>
    /// <param name="chunkX">Chunk column.</param>
    /// <param name="chunkZ">Chunk row.</param>
    /// <returns>The key.</returns>
    public static long ChunkKey(int chunkX, int chunkZ) => ((long)chunkX << 32) | (uint)chunkZ;

    /// <summary>Cells either way along the river whose lake sections are averaged (<see cref="BoxBuild.LakeFlow"/>).</summary>
    private const int LakeSectionSteps = 8;

    /// <summary>
    /// How far either side of its path a river's current spreads through a lake, blocks
    /// (<see cref="RiverCell.LakeSpread"/>): just past the widest channel's reach, so it stays within the
    /// halo every chunk is given.
    /// </summary>
    private static double LakeSpreadBlocks => Math.Floor(RiverCell.ReachOf(RiverGeometry.MaxWidthBlocks)) + 1.0;

    private sealed partial class BoxBuild
    {
        /// <summary>
        /// How a river's water moves through a lake at one of its cells, by the lubrication approximation
        /// (<see cref="RiverCell.SpeedAcross"/>): the river's discharge spread over the lake's section across
        /// its path, u = Q w h² / ∫ w h³ dy, depths in blocks and w the taper away from the path
        /// (<see cref="RiverCell.LakeSpread"/>).
        /// </summary>
        /// <remarks>
        /// <para>Each section runs square to the river's heading from shore to shore, at most
        /// <see cref="LakeSpreadBlocks"/> either way and no further than the box, so every chunk around draws
        /// the same current from what the cell's own box holds. Its depths are the lake's top less the ground,
        /// as placed.</para>
        /// <para>∫ h³ is averaged over the sections through the cells within <see cref="LakeSectionSteps"/> of
        /// this one along the river, so the current changes evenly through the lake instead of jumping
        /// wherever one section catches a shoal.</para>
        /// <para>A lake narrower or shallower than the river's own channel counts as that channel, which the
        /// river would have cut there, so water in a lake never runs faster than in the river feeding it.</para>
        /// </remarks>
        /// <param name="cell">The cell, row-major within the box.</param>
        /// <param name="river">The cell's river, for its discharge and heading.</param>
        /// <returns>Current per square block of depth on the path, and how far either way it spreads, blocks.</returns>
        private (float Flux, float Reach) LakeFlow(int cell, in RiverCell river)
        {
            if (river.Dry) return (0f, 0f);
            double spread = LakeSpreadBlocks;
            double acrossX = -Math.Sin(river.Heading), acrossZ = Math.Cos(river.Heading);
            int top = _lakeTop[cell];

            double sum = LakeSection(cell, top, acrossX, acrossZ, spread);
            if (!(sum > 0.0)) return (0f, 0f);
            int sections = 1;
            int down = cell, up = cell;
            Span<int> ends = stackalloc int[2];
            for (int step = 0; step < LakeSectionSteps; step++)
            {
                if (down >= 0) down = _net.Downstream(down);
                if (up >= 0) up = _net.MainInflow(up);
                ends[0] = down;
                ends[1] = up;
                foreach (int at in ends)
                {
                    if (at < 0) continue;
                    double more = LakeSection(at, top, acrossX, acrossZ, spread);
                    if (!(more > 0.0)) continue;
                    sum += more;
                    sections++;
                }
            }

            double mean = Math.Max(sum / sections, river.ChannelDepthCubed);
            return ((float)(river.DischargeBlocks / mean), (float)spread);
        }

        /// <summary>
        /// ∫ w h³ dy, blocks⁴, over the lake's section through a cell along a direction, w the taper
        /// <see cref="RiverCell.LakeSpread"/>: from shore to shore of the lake at <paramref name="top"/>, short
        /// of <paramref name="spread"/> either way and within the box. 0 where the cell is not in that lake.
        /// </summary>
        private double LakeSection(int cell, int top, double acrossX, double acrossZ, double spread)
        {
            int row0 = cell / _size, column0 = cell % _size;
            double depthCubed = 0.0;
            for (int side = -1; side <= 1; side += 2)
            for (int step = side < 0 ? 0 : 1; step < spread; step++)
            {
                int row = row0 + (int)Math.Round(side * step * acrossZ), column = column0 + (int)Math.Round(side * step * acrossX);
                if ((uint)row >= (uint)_size || (uint)column >= (uint)_size) break;
                int at = row * _size + column;
                if (_lakeTop[at] != top) break;
                double depth = top - _groundY[at];
                depthCubed += RiverCell.LakeSpread(step / spread) * depth * depth * depth;
            }
            return depthCubed;
        }

        /// <summary>
        /// How far a lake reaches either side of a river's path through a cell, square to the path: the
        /// distance to the nearer shore, cells. 0 where the cell is not under a lake.
        /// </summary>
        /// <remarks>
        /// The path's direction is the chord from the main inflow to the next cell downstream. The walk
        /// stays within the box and on the cell's own lake, like the lake sections (<see cref="LakeSection"/>).
        /// </remarks>
        /// <param name="cell">The cell, row-major within the box.</param>
        /// <returns>The reach, cells.</returns>
        private int LakeAcross(int cell)
        {
            int top = _lakeTop[cell];
            if (top == 0) return 0;

            int from = _net.MainInflow(cell), to = _net.Downstream(cell);
            if (from < 0) from = cell;
            if (to < 0) to = cell;
            double alongX = to % _size - from % _size, alongZ = to / _size - from / _size;
            double length = Math.Sqrt(alongX * alongX + alongZ * alongZ);
            if (!(length > 0.0)) return 0;
            double acrossX = -alongZ / length, acrossZ = alongX / length;

            int row0 = cell / _size, column0 = cell % _size, nearer = MaxLakeAcross;
            for (int side = -1; side <= 1; side += 2)
            {
                int reach = 0;
                for (int step = 1; step <= nearer; step++, reach++)
                {
                    int row = row0 + (int)Math.Round(side * step * acrossZ), column = column0 + (int)Math.Round(side * step * acrossX);
                    if ((uint)row >= (uint)_size || (uint)column >= (uint)_size) break;
                    if (_lakeTop[row * _size + column] != top) break;
                }
                nearer = Math.Min(nearer, reach);
            }
            return nearer;
        }

        /// <summary>Furthest a lake's shore is looked for either side of a river's path, cells.</summary>
        private const int MaxLakeAcross = 128;
    }
}
