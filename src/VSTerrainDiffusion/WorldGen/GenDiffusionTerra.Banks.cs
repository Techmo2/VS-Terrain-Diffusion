using System;
using Vintagestory.API.Common;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// What the river passes after vanilla's block layers need from the terrain pass: each column's place
/// beside its river (<see cref="RiverBankKey"/>), and its current and boulder
/// (<see cref="RiverWaterRecord"/>). Boulders are planned here because only the terrain pass has every
/// river cell around the chunk.
/// </summary>
public sealed partial class GenDiffusionTerra
{
    /// <summary>
    /// Map chunk mod data, from water version 5: per column, how it lies to the nearest river channel,
    /// read back by <see cref="RiverBanks"/> once vanilla's block layers are down. Raw bytes, 4 per
    /// column (index lz * 32 + lx): see <see cref="RiverBankRecord"/>.
    /// </summary>
    public const string RiverBankKey = "vsterraindiffusion:riverbank";

    /// <summary>Blocks beyond a channel's edge that count as its bank.</summary>
    public const int BankBlocks = 3;

    /// <summary>
    /// How far beside a channel, blocks, the ground is raised to the water where it lies lower, so the river
    /// stays in its banks (<see cref="CutWater"/>).
    /// </summary>
    private const double BankLipBlocks = 2.0;

    /// <summary>
    /// Blocks beyond a channel's edge its banks are sloped over: ground there stands no more than the bank's
    /// slope (<see cref="RiverBedNoise.BankSlope"/>) above the water per block from the edge.
    /// </summary>
    public const int BankSlopeBlocks = RiverGeometry.BankMarginBlocks;

    /// <summary>One river cell in this many in fast water has a boulder.</summary>
    private const int BoulderOdds = 20;

    /// <summary>Lowest current, m/s, on a channel's centreline for boulders: the current tier 3 starts at.</summary>
    private const float BoulderSpeed = 1.0f;

    /// <summary>
    /// Writes <see cref="RiverBankKey"/>: every channel and bank column's place beside its river, the
    /// current over it, and which side of the bend it is on.
    /// </summary>
    private static void WriteRiverBanks(IMapChunk mapChunk, Channels channels, RiverCell[] rivers, bool[] isOcean)
    {
        byte[] bytes = null;
        for (int i = 0; i < ChunkSize * ChunkSize; i++)
        {
            int index = channels.BankCell[i];
            if (index < 0 || isOcean[i]) continue;
            RiverCell cell = rivers[index];

            bool wet = channels.Top[i] != int.MaxValue && channels.Wet[i];
            int place = wet ? 0 : Math.Clamp((int)Math.Ceiling(channels.BankEdge[i]), 1, BankBlocks);
            // Dry banks: the current stops at the water's edge.
            float speed = wet ? channels.Speed[i] : 0f;

            // The side the heading turns towards is the inside of a bend with a positive turn.
            bool inner = channels.BankSide[i] * cell.Turn > 0.0;

            var record = new RiverBankRecord(place, RiverCurrentPalette.Tier(speed), inner,
                Math.Abs(cell.Turn) / Math.PI, channels.BankTop[i]);
            record.Write(bytes ??= new byte[ChunkSize * ChunkSize * RiverBankRecord.Size], i);
        }
        if (bytes != null) mapChunk.SetModdata(RiverBankKey, bytes);
    }

    /// <summary>
    /// Boulders in fast river water: one cell in <see cref="BoulderOdds"/> whose centreline current is
    /// at least <see cref="BoulderSpeed"/> gets a rounded boulder on its bed, 1 or 2 blocks in radius,
    /// standing at most a block above the water. Chosen and shaped by a hash of the world seed and the
    /// cell, so each chunk draws the same boulders from the river cells it shares with its neighbours.
    /// </summary>
    /// <returns>Per column the highest boulder block, 0 where none; null when the chunk has none.</returns>
    private int[] PlanBoulders(RiverCell[] rivers, int chunkX, int chunkZ, int[] groundY, int[] waterTop)
    {
        int[] top = null;
        int x0 = chunkX * ChunkSize, z0 = chunkZ * ChunkSize;
        long seed = _api.WorldManager.Seed;
        foreach (RiverCell cell in rivers)
        {
            if (cell.Dry || cell.InLake || RiverCell.CentreSpeedRatio * cell.Speed < BoulderSpeed) continue;

            ulong hash = Mix((ulong)seed ^ ((ulong)(uint)(int)Math.Round(cell.X * 4f) << 32) ^ (uint)(int)Math.Round(cell.Z * 4f));
            if (hash % BoulderOdds != 0) continue;

            // Across the channel, within the middle eight tenths of its width.
            double across = ((hash >> 8 & 0xFFFF) / 65535.0 - 0.5) * 0.8 * cell.WidthBlocks;
            double cx = cell.X - Math.Sin(cell.Heading) * across, cz = cell.Z + Math.Cos(cell.Heading) * across;
            double radius = 1.0 + (hash >> 24 & 1) + 0.4;
            int bed = cell.TopY - cell.DepthAt(Math.Abs(across));
            int crown = Math.Min(bed + (int)Math.Round(2.0 * radius) - 1, cell.TopY + 1);

            int minX = Math.Max(x0, (int)Math.Ceiling(cx - radius)), maxX = Math.Min(x0 + ChunkSize - 1, (int)Math.Floor(cx + radius));
            int minZ = Math.Max(z0, (int)Math.Ceiling(cz - radius)), maxZ = Math.Min(z0 + ChunkSize - 1, (int)Math.Floor(cz + radius));
            for (int z = minZ; z <= maxZ; z++)
            for (int x = minX; x <= maxX; x++)
            {
                double dx = x - cx, dz = z - cz;
                double rim = radius * (0.85 + 0.15 * ((Mix(hash ^ (ulong)(x * 31 + z)) & 0xFF) / 255.0));
                double across2 = (dx * dx + dz * dz) / (rim * rim);
                if (across2 > 1.0) continue;

                int i = (z - z0) * ChunkSize + x - x0;
                if (waterTop[i] <= groundY[i]) continue;            // only in the river's water
                // Rounded: shorter towards the rim.
                int height = Math.Max(1, (int)Math.Round((crown - groundY[i]) * Math.Sqrt(1.0 - across2)));
                int to = Math.Min(groundY[i] + height, crown);
                if (to <= groundY[i]) continue;
                top ??= new int[ChunkSize * ChunkSize];
                top[i] = Math.Max(top[i], to);
            }
        }
        return top;
    }

    /// <summary>SplitMix64's finaliser: a well-mixed 64-bit hash.</summary>
    private static ulong Mix(ulong z)
    {
        z += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}

/// <summary>
/// How one column lies to its nearest river channel, as <see cref="GenDiffusionTerra.RiverBankKey"/>
/// stores it: 4 bytes per column.
/// </summary>
/// <param name="Place">0 under the channel's water, 1 to <see cref="GenDiffusionTerra.BankBlocks"/> blocks out on its bank.</param>
/// <param name="Tier">The current over it, 0 (still) to 4 (<see cref="RiverCurrentPalette.Tier"/>); 0 on a dry bank, where the current stops.</param>
/// <param name="Inner">Whether it is on the inside of the river's bend.</param>
/// <param name="Bend">How sharp the bend is, 0 (straight) to 1 (a half turn).</param>
/// <param name="RiverTop">The river's water surface block.</param>
public readonly record struct RiverBankRecord(int Place, int Tier, bool Inner, double Bend, int RiverTop)
{
    /// <summary>Bytes per column.</summary>
    public const int Size = 4;

    /// <summary>Marks a column with no river near it.</summary>
    private const byte None = 0xFF;

    /// <summary>Writes the record for column <paramref name="index"/>.</summary>
    /// <param name="bytes">The chunk's records.</param>
    /// <param name="index">The column, lz * 32 + lx.</param>
    public void Write(byte[] bytes, int index)
    {
        int at = index * Size;
        bytes[at] = (byte)Place;
        bytes[at + 1] = (byte)(Math.Clamp(Tier, 0, 7) | (Inner ? 8 : 0) | (Math.Clamp((int)Math.Round(Bend * 15.0), 0, 15) << 4));
        bytes[at + 2] = (byte)RiverTop;
        bytes[at + 3] = (byte)(RiverTop >> 8);
    }

    /// <summary>Reads column <paramref name="index"/>'s record, or null where no river is near.</summary>
    /// <param name="bytes">The chunk's records.</param>
    /// <param name="index">The column, lz * 32 + lx.</param>
    /// <returns>The record, or null.</returns>
    public static RiverBankRecord? Read(byte[] bytes, int index)
    {
        int at = index * Size;
        if (bytes[at] == None || (bytes[at] == 0 && bytes[at + 2] == 0 && bytes[at + 3] == 0)) return null;
        int flags = bytes[at + 1];
        return new RiverBankRecord(bytes[at], flags & 7, (flags & 8) != 0, (flags >> 4) / 15.0, bytes[at + 2] | bytes[at + 3] << 8);
    }
}

/// <summary>
/// Each column's current and boulder, which the terrain pass works out and <see cref="RiverWaterPass"/>
/// places once vanilla's block layers are down. Vanilla's layers take any block but its own water and
/// ice for ground, so river water and boulders placed with the terrain would be buried under soil.
/// </summary>
/// <remarks>
/// Map chunk mod data <see cref="Key"/>, 3 bytes per column (index lz * 32 + lx): the packed current
/// (<see cref="RiverCurrentPalette.Code"/>), then the boulder's top block, 0 where none, low byte
/// first. Removed once placed.
/// </remarks>
public static class RiverWaterRecord
{
    /// <summary>Map chunk mod data key, present only between the terrain and surface passes.</summary>
    public const string Key = "vsterraindiffusion:rivercurrent";

    /// <summary>Bytes per column.</summary>
    public const int Size = 3;

    /// <summary>Columns per chunk.</summary>
    private const int Columns = 32 * 32;

    /// <summary>Saves a chunk's currents and boulders, if it has any.</summary>
    /// <param name="mapChunk">The chunk column's map chunk.</param>
    /// <param name="currents">Packed current per column, or null where all is still.</param>
    /// <param name="boulderTops">Boulder top per column, 0 where none, or null where there are none.</param>
    public static void Write(IMapChunk mapChunk, byte[] currents, int[] boulderTops)
    {
        if (currents == null && boulderTops == null) return;
        var bytes = new byte[Columns * Size];
        for (int i = 0; i < Columns; i++)
        {
            int at = i * Size, top = boulderTops?[i] ?? 0;
            bytes[at] = currents?[i] ?? 0;
            bytes[at + 1] = (byte)top;
            bytes[at + 2] = (byte)(top >> 8);
        }
        mapChunk.SetModdata(Key, bytes);
    }

    /// <summary>Column <paramref name="index"/>'s packed current.</summary>
    /// <param name="bytes">The chunk's records.</param>
    /// <param name="index">The column, lz * 32 + lx.</param>
    /// <returns>The packed current, 0 where the water is still.</returns>
    public static byte Current(byte[] bytes, int index) => bytes[index * Size];

    /// <summary>Column <paramref name="index"/>'s boulder top block.</summary>
    /// <param name="bytes">The chunk's records.</param>
    /// <param name="index">The column, lz * 32 + lx.</param>
    /// <returns>The block, 0 where the column has no boulder.</returns>
    public static int BoulderTop(byte[] bytes, int index) => bytes[index * Size + 1] | bytes[index * Size + 2] << 8;
}
