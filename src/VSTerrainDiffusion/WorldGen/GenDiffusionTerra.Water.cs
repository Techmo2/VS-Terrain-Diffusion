using System;
using System.Collections.Generic;
using Vintagestory.API.Common;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// River channels: where each cuts into a chunk's ground and holds water, and the current saved for
/// each river column.
/// </summary>
public sealed partial class GenDiffusionTerra
{
    /// <summary>Per column of a chunk, what the river channels covering it ask for.</summary>
    private sealed class Channels
    {
        /// <summary>
        /// The river's surface Y from the nearest centreline; <see cref="int.MaxValue"/> where no channel
        /// reaches.
        /// </summary>
        public readonly int[] Top = new int[ChunkSize * ChunkSize];
        /// <summary>
        /// Channel depth below <see cref="Top"/>, the deepest of the cross-sections covering the column.
        /// </summary>
        public readonly int[] Depth = new int[ChunkSize * ChunkSize];
        /// <summary>Whether any channel covering the column carries water.</summary>
        public readonly bool[] Wet = new bool[ChunkSize * ChunkSize];
        /// <summary>Surface current from the nearest centreline, m/s.</summary>
        public readonly float[] Speed = new float[ChunkSize * ChunkSize];
        /// <summary>Direction of that current, radians from east towards south.</summary>
        public readonly float[] Heading = new float[ChunkSize * ChunkSize];
        /// <summary>
        /// Distance to the nearest centreline, in blocks; <see cref="double.MaxValue"/> where none reaches.
        /// </summary>
        public readonly double[] Nearest = new double[ChunkSize * ChunkSize];
        /// <summary>
        /// Current, m/s, a river crossing a lake gives each column: fastest along its path and in deep
        /// water, fading to nothing either side (<see cref="FinishLakeCurrent"/>). 0 where none reaches.
        /// </summary>
        public readonly float[] LakeSpeed = new float[ChunkSize * ChunkSize];
        /// <summary>Direction of <see cref="LakeSpeed"/>, radians from east towards south.</summary>
        public readonly float[] LakeHeading = new float[ChunkSize * ChunkSize];
        /// <summary>
        /// The in-lake river cells reaching each column, blended (<see cref="StampLakeCurrent"/>); null
        /// until one does.
        /// </summary>
        public LakeBlend Lake;
        /// <summary>
        /// Index into the chunk's river cells of the stretch whose channel edge is nearest, within
        /// <see cref="BankBlocks"/> of it, for the banks; -1 where none.
        /// </summary>
        public readonly int[] BankCell = new int[ChunkSize * ChunkSize];
        /// <summary>Blocks beyond <see cref="BankCell"/>'s channel edge, negative inside the channel.</summary>
        public readonly double[] BankEdge = new double[ChunkSize * ChunkSize];
        /// <summary>
        /// Which side of <see cref="BankCell"/>'s centreline the column is on: positive on the side the
        /// heading turns towards when it grows (+Z of +X).
        /// </summary>
        public readonly double[] BankSide = new double[ChunkSize * ChunkSize];
        /// <summary>The water surface block of <see cref="BankCell"/>'s channel beside the column.</summary>
        public readonly int[] BankTop = new int[ChunkSize * ChunkSize];
        /// <summary>
        /// Highest the ground may stand beside a channel, its banks sloped down to the water
        /// (<see cref="RiverBedNoise.BankSlope"/>); <see cref="int.MaxValue"/> where no bank reaches.
        /// </summary>
        public readonly int[] SlopeTop = new int[ChunkSize * ChunkSize];
        /// <summary>
        /// In a lake column, the bed of the river channels covering it, cut below the lake's water by the
        /// channel's own depth (<see cref="LeaveLakes"/>); <see cref="int.MaxValue"/> where none covers it.
        /// </summary>
        public readonly int[] LakeBed = new int[ChunkSize * ChunkSize];
        /// <summary>Whether any channel reached the chunk.</summary>
        public bool Any;

        /// <summary>Empty: no column has a channel.</summary>
        public Channels()
        {
            Array.Fill(Top, int.MaxValue);
            Array.Fill(SlopeTop, int.MaxValue);
            Array.Fill(LakeBed, int.MaxValue);
            Array.Fill(Nearest, double.MaxValue);
            Array.Fill(BankCell, -1);
            Array.Fill(BankEdge, double.MaxValue);
        }

        /// <summary>
        /// Takes the channels out of lake columns, which keep their own water and take only a crossing river's
        /// current (<see cref="LakeSpeed"/>). Only the channel's bed stays (<see cref="LakeBed"/>): where the lake
        /// is shallower than the river running through it, the river's own depth is cut into the lake's floor,
        /// so a pond never makes a river shallow.
        /// </summary>
        /// <remarks>
        /// A lake's spill point lies exactly at its water level, so it is never under the lake: the
        /// outlet, and the saddle where two basins join into one lake. A river cell there has a stretch of
        /// about a block to the next, so its channel would be a disc the river's full width, cut into the
        /// lake bed as a round, terraced pit.
        /// </remarks>
        /// <param name="isLake">Whether each column holds lake water.</param>
        /// <param name="waterTop">Each column's water top: the lake's surface in a lake column.</param>
        public void LeaveLakes(bool[] isLake, int[] waterTop)
        {
            for (int i = 0; i < isLake.Length; i++)
            {
                if (!isLake[i]) continue;
                if (Top[i] != int.MaxValue) LakeBed[i] = Math.Min(Top[i], waterTop[i]) - Depth[i];
                Top[i] = int.MaxValue;
                Depth[i] = 0;
                Wet[i] = false;
                Nearest[i] = double.MaxValue;
                BankCell[i] = -1;
                BankEdge[i] = double.MaxValue;
                SlopeTop[i] = int.MaxValue;
            }
        }
    }

    /// <summary>
    /// Per column of a chunk, the in-lake river cells within reach of it, summed with the weight
    /// <see cref="RiverCell.LakeSpread"/> of their distance: their flux and heading, and the nearest
    /// one's distance.
    /// </summary>
    /// <remarks>
    /// A column taking only its nearest cell's flux jumps wherever the nearest cell changes, along
    /// straight lines between cells. The weights fall smoothly to 0 at each cell's reach, so the blend
    /// changes evenly everywhere.
    /// </remarks>
    private sealed class LakeBlend
    {
        /// <summary>Sum of the weights.</summary>
        public readonly double[] Weight = new double[ChunkSize * ChunkSize];
        /// <summary>Sum of weight × <see cref="RiverCell.LakeFlux"/>.</summary>
        public readonly double[] Flux = new double[ChunkSize * ChunkSize];
        /// <summary>Sum of weight × the heading's east part.</summary>
        public readonly double[] East = new double[ChunkSize * ChunkSize];
        /// <summary>Sum of weight × the heading's south part.</summary>
        public readonly double[] South = new double[ChunkSize * ChunkSize];
        /// <summary>The nearest cell's distance over its reach, 1 where none reaches.</summary>
        public readonly double[] Nearest = new double[ChunkSize * ChunkSize];

        /// <summary>Nothing reaches any column yet.</summary>
        public LakeBlend()
        {
            Array.Fill(Nearest, 1.0);
        }
    }

    /// <summary>
    /// Widest strip of land between two channels that is flooded to join them, blocks: channels whose banks
    /// come this close read as one river (<see cref="MergeTouchingChannels"/>).
    /// </summary>
    private const double MergeGapBlocks = 6.0;

    /// <summary>
    /// A channel passing close by a column outside it, for <see cref="MergeTouchingChannels"/>: how far its
    /// edge is, which way its centreline lies, and its water there.
    /// </summary>
    /// <param name="Edge">Blocks from the column to the channel's edge (positive: the column is outside).</param>
    /// <param name="TowardX">East part of the unit vector from the column toward the centreline.</param>
    /// <param name="TowardZ">South part of that vector.</param>
    /// <param name="Top">The channel's water surface block there.</param>
    /// <param name="Heading">The channel's direction there, radians from east towards south.</param>
    /// <param name="Dry">Whether the channel is a dry bed.</param>
    private readonly record struct NearChannel(double Edge, double TowardX, double TowardZ, int Top, double Heading, bool Dry);

    /// <summary>
    /// Lays every river cell's channel over the chunk's columns, along the smooth curve to the next cell
    /// downstream (<see cref="RiverStretch"/>). A column takes the water surface and current of the
    /// nearest centreline (the current by the lubrication approximation, <see cref="RiverCell.SpeedAcross"/>),
    /// and the deepest of the rounded cross-sections covering it. Beside the channel its banks slope
    /// down to the water (<see cref="Channels.SlopeTop"/>). Wide channels' banks wander with
    /// <see cref="_bankNoise"/>, which squeezes each column's cross-section by its distance; the bed is a lopsided
    /// bowl with pools, riffles and bumps, and the banks rise gently here and steeply there
    /// (<see cref="_bedNoise"/>).
    /// </summary>
    private Channels StampChannels(RiverCell[] rivers, int chunkX, int chunkZ, ColumnPlan plan)
    {
        var channels = new Channels();
        var stretch = new RiverStretch(rivers);
        int x0 = chunkX * ChunkSize, z0 = chunkZ * ChunkSize;
        float[] indent = _bankNoise.Sample(x0, z0, ChunkSize);
        RiverBedNoise.Fields bed = _bedNoise.Sample(x0, z0, ChunkSize);
        Dictionary<int, List<NearChannel>> near = null;
        for (int index = 0; index < rivers.Length; index++)
        {
            // Under a lake the river also gives the lake its current. Its channel is drawn as well, but
            // cuts only the land past the lake's shore (LeaveLakes), where it tapers into the lake.
            if (rivers[index].InLake) StampLakeCurrent(channels, rivers[index], x0, z0, plan);

            // Where the water goes no further, the channel ends with the stretch before.
            if (!stretch.Load(index)) continue;

            double bankReach = stretch.MaxReach + BankSlopeBlocks;
            int minX = Math.Max(x0, (int)Math.Ceiling(stretch.MinX - bankReach));
            int maxX = Math.Min(x0 + ChunkSize - 1, (int)Math.Floor(stretch.MaxX + bankReach));
            int minZ = Math.Max(z0, (int)Math.Ceiling(stretch.MinZ - bankReach));
            int maxZ = Math.Min(z0 + ChunkSize - 1, (int)Math.Floor(stretch.MaxZ + bankReach));
            if (minX > maxX || minZ > maxZ) continue;

            for (int z = minZ; z <= maxZ; z++)
            for (int x = minX; x <= maxX; x++)
            {
                int i = (z - z0) * ChunkSize + x - x0;
                double distance = stretch.Nearest(x, z, out double along, out double heading, out double side);
                double reach = stretch.ReachAt(along);
                distance *= RiverBankNoise.Squeeze(reach, indent[i]);
                double edge = distance - reach;
                if (edge > BankSlopeBlocks) continue;

                channels.Any = true;
                double turn = stretch.TurnAt(along);
                if (edge > 0.0)
                {
                    int slopeTop = stretch.TopAt(along) + (int)Math.Ceiling(edge * RiverBedNoise.BankSlope(bed.Bank[i], side, turn));
                    channels.SlopeTop[i] = Math.Min(channels.SlopeTop[i], slopeTop);
                }

                // The bank belongs to the channel whose edge is nearest.
                if (edge <= BankBlocks && edge < channels.BankEdge[i])
                {
                    channels.BankCell[i] = index;
                    channels.BankEdge[i] = edge;
                    channels.BankSide[i] = side;
                    channels.BankTop[i] = stretch.TopAt(along);
                }
                if (edge > 0.0)
                {
                    if (edge <= MergeGapBlocks && !rivers[index].InLake)
                    {
                        // The centreline lies away from the side the column is on (side > 0: the +Z of +X side).
                        double sign = side > 0.0 ? -1.0 : 1.0;
                        var channel = new NearChannel(edge, -Math.Sin(heading) * sign, Math.Cos(heading) * sign,
                                                      stretch.TopAt(along), heading, stretch.Dry);
                        near ??= new Dictionary<int, List<NearChannel>>();
                        if (!near.TryGetValue(i, out List<NearChannel> list)) near[i] = list = new List<NearChannel>(2);
                        list.Add(channel);
                    }
                    continue;
                }

                double half = stretch.HalfWidthAt(along);
                double across = (side < 0.0 ? -distance : distance) / Math.Max(0.5, half);
                channels.Depth[i] = Math.Max(channels.Depth[i], RiverBedNoise.Depth(across, half, stretch.DepthAt(along), turn,
                                                                                      bed.Relief[i], bed.Grain[i], bed.Wander[i]));
                channels.Wet[i] |= !stretch.Dry;
                if (distance < channels.Nearest[i])
                {
                    channels.Nearest[i] = distance;
                    channels.Top[i] = stretch.TopAt(along);
                    channels.Speed[i] = (float)RiverCell.SpeedAcross(stretch.SpeedAt(along), distance / Math.Max(0.5, half));
                    channels.Heading[i] = (float)heading;
                }
            }
        }
        if (near != null) MergeTouchingChannels(channels, near);
        FinishLakeCurrent(channels, plan);
        return channels.Any ? channels : null;
    }

    /// <summary>
    /// Floods the narrow strips of land between channels that touch, so two rivers running bank to bank
    /// (typically just above where they join) read as one: a column outside every channel, with channels on
    /// opposite sides of it whose edges are within <see cref="MergeGapBlocks"/> together and whose water
    /// stands at the same level (within a block), becomes still, shallow water at the lower level. The strip
    /// ends where the channels part, and keeps its banks there.
    /// </summary>
    /// <remarks>Every channel reaching a column is among the chunk's river cells (its halo), so each chunk
    /// floods the same strips.</remarks>
    /// <param name="channels">The stamped channels.</param>
    /// <param name="near">Per column outside every channel, the channels whose edges are within
    /// <see cref="MergeGapBlocks"/> of it.</param>
    private static void MergeTouchingChannels(Channels channels, Dictionary<int, List<NearChannel>> near)
    {
        foreach ((int i, List<NearChannel> list) in near)
        {
            if (channels.Top[i] != int.MaxValue || list.Count < 2) continue;
            int bestA = -1, bestB = -1;
            double bestGap = double.MaxValue;
            for (int a = 0; a < list.Count; a++)
            for (int b = a + 1; b < list.Count; b++)
            {
                NearChannel first = list[a], second = list[b];
                double gap = first.Edge + second.Edge;
                bool opposite = first.TowardX * second.TowardX + first.TowardZ * second.TowardZ < -0.5;
                if (opposite && gap <= MergeGapBlocks && Math.Abs(first.Top - second.Top) <= 1 && gap < bestGap)
                {
                    (bestA, bestB, bestGap) = (a, b, gap);
                }
            }
            if (bestA < 0) continue;
            NearChannel nearer = list[bestA].Edge <= list[bestB].Edge ? list[bestA] : list[bestB];
            channels.Top[i] = Math.Min(list[bestA].Top, list[bestB].Top);
            channels.Depth[i] = 1;
            channels.Wet[i] = !list[bestA].Dry && !list[bestB].Dry;
            channels.Nearest[i] = nearer.Edge;
            channels.Speed[i] = 0f;
            channels.Heading[i] = (float)nearer.Heading;
            channels.Any = true;
        }
    }

    /// <summary>
    /// Adds a river cell crossing a lake to the blend of every lake column within its reach
    /// (<see cref="LakeBlend"/>). No ground is cut and no water level set: the lake has both.
    /// </summary>
    private static void StampLakeCurrent(Channels channels, RiverCell cell, int x0, int z0, ColumnPlan plan)
    {
        if (cell.Dry || !(cell.LakeFlux > 0f) || !(cell.LakeReach > 0f)) return;
        double reach = cell.LakeReach, east = Math.Cos(cell.Heading), south = Math.Sin(cell.Heading);
        int minX = Math.Max(x0, (int)Math.Ceiling(Math.Min(cell.X, cell.NextX) - reach));
        int maxX = Math.Min(x0 + ChunkSize - 1, (int)Math.Floor(Math.Max(cell.X, cell.NextX) + reach));
        int minZ = Math.Max(z0, (int)Math.Ceiling(Math.Min(cell.Z, cell.NextZ) - reach));
        int maxZ = Math.Min(z0 + ChunkSize - 1, (int)Math.Floor(Math.Max(cell.Z, cell.NextZ) + reach));
        for (int z = minZ; z <= maxZ; z++)
        for (int x = minX; x <= maxX; x++)
        {
            int i = (z - z0) * ChunkSize + x - x0;
            if (!plan.IsLake[i]) continue;
            double across = cell.DistanceTo(x, z) / reach;
            if (!(across < 1.0)) continue;
            double weight = RiverCell.LakeSpread(across);
            LakeBlend blend = channels.Lake ??= new LakeBlend();
            channels.Any = true;
            blend.Weight[i] += weight;
            blend.Flux[i] += weight * cell.LakeFlux;
            blend.East[i] += weight * east;
            blend.South[i] += weight * south;
            blend.Nearest[i] = Math.Min(blend.Nearest[i], across);
        }
    }

    /// <summary>
    /// Turns the blend into each lake column's current: the blended flux × its depth² by the lubrication
    /// approximation (<see cref="RiverCell.LakeFlux"/>), fastest where the lake is deepest and slowing as
    /// it widens and deepens, tapered by the distance to the nearest path (<see cref="RiverCell.LakeSpread"/>).
    /// </summary>
    private static void FinishLakeCurrent(Channels channels, ColumnPlan plan)
    {
        LakeBlend blend = channels.Lake;
        if (blend == null) return;
        for (int i = 0; i < ChunkSize * ChunkSize; i++)
        {
            if (!(blend.Weight[i] > 0.0)) continue;
            int depth = Math.Max(0, plan.WaterTop[i] - plan.SurfaceY[i]);
            double flux = blend.Flux[i] / blend.Weight[i];
            channels.LakeSpeed[i] = (float)(flux * RiverCell.LakeSpread(blend.Nearest[i]) * depth * depth);
            channels.LakeHeading[i] = (float)Math.Atan2(blend.South[i], blend.East[i]);
        }
    }

    /// <summary>
    /// Every column's current, packed (<see cref="RiverCurrentPalette.Code"/>): river channels by their
    /// own current, lake columns by a crossing river's, the faster where both reach. Null when the whole
    /// chunk is still.
    /// </summary>
    private static byte[] Currents(Channels channels, ColumnPlan plan)
    {
        byte[] codes = null;
        for (int i = 0; i < ChunkSize * ChunkSize; i++)
        {
            if (plan.IsOcean[i] && !plan.IsLake[i]) continue;
            float speed = 0f, heading = 0f;
            if (channels.Top[i] != int.MaxValue && channels.Wet[i])
            {
                speed = channels.Speed[i];
                heading = channels.Heading[i];
            }
            if (plan.IsLake[i] && channels.LakeSpeed[i] > speed)
            {
                speed = channels.LakeSpeed[i];
                heading = channels.LakeHeading[i];
            }
            byte code = RiverCurrentPalette.Code(speed, heading);
            if (code != 0) (codes ??= new byte[ChunkSize * ChunkSize])[i] = code;
        }
        return codes;
    }

    /// <summary>Saves the current of the chunk's river water columns (see <see cref="RiverFlowKey"/>).</summary>
    private static void WriteRiverFlow(IMapChunk mapChunk, Channels channels, int[] groundY, bool[] isOcean)
    {
        var bytes = new System.Collections.Generic.List<byte>();
        for (int i = 0; i < channels.Top.Length; i++)
        {
            if (channels.Top[i] == int.MaxValue || !channels.Wet[i] || isOcean[i]) continue;
            if (channels.Top[i] <= groundY[i]) continue;

            double turns = channels.Heading[i] / (2.0 * Math.PI);
            int heading = (int)Math.Round((turns - Math.Floor(turns)) * 256.0) & 0xFF;
            int speed = (int)Math.Clamp(Math.Round(channels.Speed[i] * 1000.0), 0, ushort.MaxValue);
            bytes.Add((byte)i);
            bytes.Add((byte)(i >> 8));
            bytes.Add((byte)heading);
            bytes.Add((byte)speed);
            bytes.Add((byte)(speed >> 8));
        }
        if (bytes.Count > 0) mapChunk.SetModdata(RiverFlowKey, bytes.ToArray());
    }
}
