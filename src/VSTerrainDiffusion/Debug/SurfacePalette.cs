using System;
using Vintagestory.API.Common;

namespace VSTerrainDiffusion.Debug;

/// <summary>What the top of a block column shows from above, once vegetation is looked through.</summary>
public enum SurfaceKind : byte
{
    /// <summary>Not sampled (the column never finished generating).</summary>
    Unknown = 0,
    /// <summary>Salt water: the sea.</summary>
    Sea,
    /// <summary>Still fresh water: lakes and ponds.</summary>
    Lake,
    /// <summary>The mod's moving river water.</summary>
    River,
    /// <summary>Ice on water.</summary>
    Ice,
    /// <summary>Snow cover or snow blocks.</summary>
    Snow,
    /// <summary>Sand.</summary>
    Sand,
    /// <summary>Gravel.</summary>
    Gravel,
    /// <summary>Soil with grass on it.</summary>
    Grass,
    /// <summary>Bare soil.</summary>
    Soil,
    /// <summary>Rock and ore.</summary>
    Stone,
    /// <summary>Plants, leaves and wood (only when vegetation is drawn).</summary>
    Vegetation,
    /// <summary>Anything else.</summary>
    Other,
}

/// <summary>
/// Classifies blocks into <see cref="SurfaceKind"/> and colours a column for a top-down render: water by its
/// kind and depth, ground by its kind under a hillshade.
/// </summary>
public static class SurfacePalette
{
    /// <summary>Depth, blocks, at which water reaches its deepest colour.</summary>
    private const double FullDepthBlocks = 24.0;

    /// <summary>Whether a block is vegetation that a ground render looks through.</summary>
    /// <param name="block">A solid-layer block.</param>
    /// <returns>True for plants, leaves and wood.</returns>
    public static bool IsVegetation(Block block) =>
        block.BlockMaterial is EnumBlockMaterial.Plant or EnumBlockMaterial.Leaves or EnumBlockMaterial.Wood;

    /// <summary>The kind of a fluid-layer block (water or ice); <see cref="SurfaceKind.Unknown"/> for none.</summary>
    /// <param name="fluid">A fluid-layer block.</param>
    /// <returns>The kind.</returns>
    public static SurfaceKind OfFluid(Block fluid)
    {
        if (fluid == null || fluid.Id == 0) return SurfaceKind.Unknown;
        if (fluid.BlockMaterial == EnumBlockMaterial.Ice) return SurfaceKind.Ice;
        string path = fluid.Code?.Path ?? "";
        if (path.StartsWith("riverwater", StringComparison.Ordinal)) return SurfaceKind.River;
        if (path.StartsWith("saltwater", StringComparison.Ordinal)) return SurfaceKind.Sea;
        return fluid.BlockMaterial == EnumBlockMaterial.Water ? SurfaceKind.Lake : SurfaceKind.Unknown;
    }

    /// <summary>The kind of a solid-layer block at the surface.</summary>
    /// <param name="block">The block (not air).</param>
    /// <returns>The kind.</returns>
    public static SurfaceKind OfSolid(Block block)
    {
        string path = block.Code?.Path ?? "";
        switch (block.BlockMaterial)
        {
            case EnumBlockMaterial.Snow:
                return SurfaceKind.Snow;
            case EnumBlockMaterial.Ice:
                return SurfaceKind.Ice;
            case EnumBlockMaterial.Sand:
                return SurfaceKind.Sand;
            case EnumBlockMaterial.Gravel:
                return SurfaceKind.Gravel;
            case EnumBlockMaterial.Soil:
                // soil-{fertility}-{grass cover}: any cover but "none" is grassland
                return path.StartsWith("soil-", StringComparison.Ordinal) && !path.EndsWith("-none", StringComparison.Ordinal)
                    ? SurfaceKind.Grass
                    : SurfaceKind.Soil;
            case EnumBlockMaterial.Stone:
            case EnumBlockMaterial.Ore:
            case EnumBlockMaterial.Mantle:
                return SurfaceKind.Stone;
            case EnumBlockMaterial.Plant:
            case EnumBlockMaterial.Leaves:
            case EnumBlockMaterial.Wood:
                return SurfaceKind.Vegetation;
            default:
                return SurfaceKind.Other;
        }
    }

    /// <summary>A column's colour.</summary>
    /// <param name="kind">What it shows.</param>
    /// <param name="depth">Water depth over the ground, blocks (water and ice).</param>
    /// <param name="shade">Hillshade factor for ground, about 1 on the level (ignored for water).</param>
    /// <returns>Red, green and blue.</returns>
    public static (byte R, byte G, byte B) Colour(SurfaceKind kind, int depth, double shade)
    {
        double deep = Math.Clamp(depth / FullDepthBlocks, 0.0, 1.0);
        return kind switch
        {
            SurfaceKind.Sea => Mix((70, 130, 200), (18, 45, 110), deep),
            SurfaceKind.Lake => Mix((70, 150, 225), (25, 70, 165), deep),
            SurfaceKind.River => Mix((70, 215, 235), (15, 130, 185), deep),
            SurfaceKind.Ice => (205, 230, 245),
            SurfaceKind.Snow => Shade((240, 244, 250), shade),
            SurfaceKind.Sand => Shade((210, 195, 140), shade),
            SurfaceKind.Gravel => Shade((150, 145, 135), shade),
            SurfaceKind.Grass => Shade((105, 148, 68), shade),
            SurfaceKind.Soil => Shade((135, 105, 72), shade),
            SurfaceKind.Stone => Shade((130, 130, 130), shade),
            SurfaceKind.Vegetation => Shade((55, 100, 45), shade),
            SurfaceKind.Other => Shade((180, 150, 180), shade),
            _ => (255, 0, 255),
        };
    }

    /// <summary>Linear mix of two colours, <paramref name="t"/> from the first to the second.</summary>
    private static (byte, byte, byte) Mix((int R, int G, int B) a, (int R, int G, int B) b, double t) =>
        ((byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    /// <summary>A colour scaled by a hillshade factor, clamped to the byte range.</summary>
    private static (byte, byte, byte) Shade((int R, int G, int B) c, double shade) =>
        ((byte)Math.Clamp(Math.Round(c.R * shade), 0, 255), (byte)Math.Clamp(Math.Round(c.G * shade), 0, 255),
         (byte)Math.Clamp(Math.Round(c.B * shade), 0, 255));
}
