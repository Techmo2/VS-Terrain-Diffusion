using System;

namespace TerrainDiffusion.Water;

/// <summary>
/// Configuration of a <see cref="RiverGraph"/>. Every tile of one graph uses the same settings; a different
/// setting means a different world's water.
/// </summary>
public sealed class RiverGraphSettings
{
    /// <summary>Default <see cref="DischargeCap"/>: none. A river's discharge is final only once its whole
    /// watershed is known.</summary>
    public const double DefaultDischargeCap = double.PositiveInfinity;

    /// <summary>Default <see cref="FlatGroundWeight"/>.</summary>
    public const double DefaultFlatGroundWeight = 8.0;

    /// <summary>Tile side in cells (blocks). The mod generates 256 on GPU and 128 on CPU.</summary>
    public int TileSize { get; init; } = 256;

    /// <summary>Chunks per tile side; a chunk is released (handed to the game) once all its cells are final.
    /// 8 gives the game's 32-block chunks on 256-block tiles.</summary>
    public int ChunksPerTileSide { get; init; } = 8;

    /// <summary>How much a river crossing a flat (a lake surface, often only centimetres over the ground) keeps to
    /// the low ground under it: crossing a cell costs 1 over the flat's lowest ground, rising to 1 + this where the
    /// ground reaches the flat's level. 0 crosses by the shortest way, a straight line to the outlet; the default
    /// follows the drowned valley floor, as a channel would.</summary>
    public double FlatGroundWeight { get; init; } = DefaultFlatGroundWeight;

    /// <summary>Discharge (upstream cells) at which a cell is final whatever arrives upstream later, so the
    /// rivers it feeds are drawn without the rest of their watershed; +∞ (the default) for none: every river's
    /// whole watershed is generated before its discharge is final.</summary>
    public double DischargeCap { get; init; } = DefaultDischargeCap;

    /// <summary>Cells around a chunk, within its tile, that must be decided too before the chunk is released
    /// (0, the default: only the chunk's own). A caller that walks up or down rivers from a chunk's cells, inside
    /// their tile, sets it to the longest such walk, so every walk sees final directions and discharge.</summary>
    public int ReleaseMarginCells { get; init; }

    /// <summary>Size of a cell in metres (30 m / the mod's scale).</summary>
    public double CellSizeMetres { get; init; } = 15.0;

    /// <summary>World seed. Only the meander field depends on it.</summary>
    public uint Seed { get; init; }

    /// <summary>Meandering; null routes plain steepest descent.</summary>
    public MeanderSettings? Meander { get; init; } = new();

    /// <summary>The default <see cref="MaxDegreeOfParallelism"/>: half the logical processors (about one per
    /// physical core, leaving their second hardware threads to the terrain generator and the game), at most
    /// 8 (more barely helps: the fill is limited by memory bandwidth), at least 1.</summary>
    public static int DefaultMaxDegreeOfParallelism => Math.Clamp(Environment.ProcessorCount / 2, 1, 8);

    /// <summary>Most threads working at once: the tiles of a batch (see <see cref="RiverGraph.AddTiles"/>) are
    /// reduced to their ports, given their levels and routed in parallel, each thread with its own scratch (a
    /// few MB, kept between arrivals). 1 is sequential. The result never depends on it.</summary>
    public int MaxDegreeOfParallelism { get; init; } = DefaultMaxDegreeOfParallelism;

    /// <summary>Throws if any setting is out of range.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A setting is out of range.</exception>
    public void Validate()
    {
        if (TileSize < 8 || TileSize > 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(TileSize), TileSize, "TileSize must be 8-4096.");
        }
        if (ChunksPerTileSide < 1 || TileSize % ChunksPerTileSide != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ChunksPerTileSide), ChunksPerTileSide,
                "ChunksPerTileSide must be positive and divide TileSize.");
        }
        if (!(FlatGroundWeight >= 0.0) || !double.IsFinite(FlatGroundWeight))
        {
            throw new ArgumentOutOfRangeException(nameof(FlatGroundWeight), FlatGroundWeight,
                "FlatGroundWeight must be finite and at least 0.");
        }
        if (!(DischargeCap >= 1.0))
        {
            throw new ArgumentOutOfRangeException(nameof(DischargeCap), DischargeCap,
                "DischargeCap must be at least 1 (+∞ for none).");
        }
        if (ReleaseMarginCells < 0 || ReleaseMarginCells > TileSize)
        {
            throw new ArgumentOutOfRangeException(nameof(ReleaseMarginCells), ReleaseMarginCells,
                "ReleaseMarginCells must be 0 to TileSize.");
        }
        if (!(CellSizeMetres > 0.0) || !double.IsFinite(CellSizeMetres))
        {
            throw new ArgumentOutOfRangeException(nameof(CellSizeMetres), CellSizeMetres, "CellSizeMetres must be positive.");
        }
        if (MaxDegreeOfParallelism < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxDegreeOfParallelism), MaxDegreeOfParallelism,
                "MaxDegreeOfParallelism must be at least 1.");
        }
        Meander?.Validate();
    }
}
