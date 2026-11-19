using System;
using Vintagestory.API.Common;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The water block for a column's current: vanilla still water when slow, otherwise river water
/// (<c>vsterraindiffusion:riverwater-{tier}-{direction}</c>) whose surface moves the way the current
/// goes, faster the higher its tier.
/// </summary>
public sealed class RiverCurrentPalette
{
    /// <summary>
    /// Lowest current, m/s, of each tier from 1. Below the first the water is still. A channel's current
    /// runs from 1.46x its mean on the centreline to nothing at the banks (<see cref="RiverCell.SpeedAcross"/>),
    /// so a river is still along its edges.
    /// </summary>
    private static readonly float[] TierSpeeds = { 0.15f, 0.5f, 1.0f, 2.0f };

    /// <summary>Flow directions in octant order from east, turning towards south (+Z), as headings run.</summary>
    private static readonly string[] Directions = { "e", "se", "s", "sw", "w", "nw", "n", "ne" };

    /// <summary>River water block ids by tier (1-4) and octant; 0 where the block is missing.</summary>
    private readonly int[,] _ids = new int[TierSpeeds.Length + 1, Directions.Length];

    /// <summary>Whether every river water block resolved.</summary>
    public bool Complete { get; }

    /// <summary>Resolves the river water blocks.</summary>
    /// <param name="world">The world, after block types have loaded.</param>
    public RiverCurrentPalette(IWorldAccessor world)
    {
        bool complete = true;
        for (int tier = 1; tier <= TierSpeeds.Length; tier++)
        for (int octant = 0; octant < Directions.Length; octant++)
        {
            Block block = world.GetBlock(new AssetLocation("vsterraindiffusion", $"riverwater-{tier}-{Directions[octant]}"));
            _ids[tier, octant] = block?.BlockId ?? 0;
            complete &= block != null;
        }
        Complete = complete;
    }

    /// <summary>The tier of a current: 0 (still) to 4.</summary>
    /// <param name="speed">The current, m/s.</param>
    /// <returns>The tier.</returns>
    public static int Tier(float speed)
    {
        int tier = 0;
        while (tier < TierSpeeds.Length && speed >= TierSpeeds[tier]) tier++;
        return tier;
    }

    /// <summary>The octant nearest a heading, 0 (east) to 7, turning towards south.</summary>
    /// <param name="heading">Radians, atan2(dz, dx).</param>
    /// <returns>The octant.</returns>
    public static int Octant(float heading)
    {
        int octant = (int)Math.Round(heading / (Math.PI / 4.0));
        return ((octant % 8) + 8) % 8;
    }

    /// <summary>
    /// A current packed in a byte: 0 where the water is still, otherwise tier &lt;&lt; 3 | octant, so
    /// 8 to 39.
    /// </summary>
    /// <param name="speed">The current, m/s.</param>
    /// <param name="heading">Its direction, radians, atan2(dz, dx).</param>
    /// <returns>The code.</returns>
    public static byte Code(float speed, float heading)
    {
        int tier = Tier(speed);
        return tier == 0 ? (byte)0 : (byte)(tier << 3 | Octant(heading));
    }

    /// <summary>The river water block for a packed current (<see cref="Code"/>), or 0 where the water is still.</summary>
    /// <param name="code">The packed current.</param>
    /// <returns>The block id, or 0 for vanilla still water.</returns>
    public int BlockFor(byte code)
    {
        int tier = code >> 3;
        return tier is >= 1 and <= 4 ? _ids[tier, code & 7] : 0;
    }
}
