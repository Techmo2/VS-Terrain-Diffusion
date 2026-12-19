using System;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.WorldGen;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// How a world's blocks line up with the model: the size of its pixels and coarse cells in blocks, where
/// they start, and how metres of elevation become block heights. Answers at once, from anywhere, without
/// the model.
///
/// <para><b>Across.</b> The model works on a grid of native pixels, each <see cref="BlocksPerPixel"/>
/// blocks square and 30 m of real terrain across, starting at block (<see cref="OriginBlockX"/>,
/// <see cref="OriginBlockZ"/>). Its first stage, the coarse map, has cells of 256 pixels
/// (<see cref="CoarseCellBlocks"/>). Rows run along Z and columns along X.</para>
///
/// <para><b>Up.</b> Elevations are metres above the model's sea level, which is the world's sea level
/// (<see cref="SeaLevelY"/>). The world maps metres to block heights with its own curve
/// (<see cref="ElevationToBlockY"/>), which a world calibrated to its spawn settles only after the spawn
/// search: until <see cref="DiffusionWorld.Ready"/> completes, the two conversions may still change.</para>
/// </summary>
public sealed class WorldGrid
{
    /// <summary>The world's terrain, whose settings and coarse grid these are.</summary>
    private readonly TerrainDiffusionProvider _provider;

    /// <summary>Wraps a world's terrain.</summary>
    /// <param name="provider">The world's terrain.</param>
    internal WorldGrid(TerrainDiffusionProvider provider)
    {
        _provider = provider;
    }

    /// <summary>The world's settings, read live: calibration changes the height mapping in place.</summary>
    private DiffusionWorldSettings Settings => _provider.Settings;

    /// <summary>Blocks along one edge of a native pixel: the world's scale, 2 by default.</summary>
    public int BlocksPerPixel => Math.Max(1, Settings.Scale);

    /// <summary>Metres of real terrain one block stands for, across: 15 at the default scale.</summary>
    public float MetresPerBlock => Settings.MetersPerBlock;

    /// <summary>The block X native pixel column 0 starts at.</summary>
    public int OriginBlockX => Settings.OriginBlockX;

    /// <summary>The block Z native pixel row 0 starts at.</summary>
    public int OriginBlockZ => Settings.OriginBlockZ;

    /// <summary>The world's sea level, as a block Y: elevation 0 m.</summary>
    public int SeaLevelY => Settings.SeaLevel;

    /// <summary>The world's height in blocks.</summary>
    public int MapSizeY => Settings.MapSizeY;

    /// <summary>Blocks along one edge of a coarse cell: 512 at the default scale.</summary>
    public int CoarseCellBlocks => _provider.CoarseCellBlocks;

    /// <summary>
    /// The coarse cell a column belongs to: the one whose centre is nearest, whose box
    /// (<see cref="CoarseCellBox"/>) holds it.
    /// </summary>
    /// <param name="blockX">The column's X.</param>
    /// <param name="blockZ">The column's Z.</param>
    public CoarseCell CoarseCellAt(int blockX, int blockZ)
    {
        (int row, int column) = _provider.CoarseCellOfBlock(blockX, blockZ);
        return new CoarseCell(row, column);
    }

    /// <summary>
    /// The columns of a coarse cell: those nearer its centre than any other's, <see cref="CoarseCellBlocks"/>
    /// square. The boxes tile the world.
    /// </summary>
    /// <param name="cell">The cell.</param>
    public BlockArea CoarseCellBox(CoarseCell cell)
    {
        (int x, int z) = _provider.CoarseCellBox(cell.Row, cell.Column);
        int size = CoarseCellBlocks;
        return new BlockArea(x, z, x + size, z + size);
    }

    /// <summary>A coarse cell's centre, as a block position.</summary>
    /// <param name="cell">The cell.</param>
    public (double X, double Z) CoarseCellCentre(CoarseCell cell) => _provider.CoarseCellCentre(cell.Row, cell.Column);

    /// <summary>
    /// The coarse cells whose boxes hold an area's columns. Sampling between cell centres anywhere in the
    /// area also needs the ring of cells around them: <see cref="CoarseArea.Grow"/> by one, as
    /// <see cref="CoarseMap.Read(BlockArea, System.Threading.CancellationToken)"/> does.
    /// </summary>
    /// <param name="area">The columns.</param>
    /// <returns>The cells; empty for an empty area.</returns>
    public CoarseArea CoarseAreaCovering(BlockArea area)
    {
        if (area.IsEmpty) return default;
        CoarseCell first = CoarseCellAt(area.MinX, area.MinZ), last = CoarseCellAt(area.MaxX - 1, area.MaxZ - 1);
        return new CoarseArea(first.Row, first.Column, last.Row - first.Row + 1, last.Column - first.Column + 1);
    }

    /// <summary>
    /// The top block of a column whose ground is at <paramref name="metres"/> above sea level, by the
    /// world's height mapping. Final once <see cref="DiffusionWorld.Ready"/> completes.
    /// </summary>
    /// <param name="metres">Elevation, metres above sea level.</param>
    public int ElevationToBlockY(float metres) => Settings.ElevationToBlockY(metres);

    /// <summary>
    /// The inverse of <see cref="ElevationToBlockY"/>: the lowest elevation, metres, whose column's top is
    /// at <paramref name="blockY"/> or above. Final once <see cref="DiffusionWorld.Ready"/> completes.
    /// </summary>
    /// <param name="blockY">A block height.</param>
    public float BlockYToElevation(int blockY) => Settings.ElevationOfBlockY(blockY);

    /// <summary>
    /// The coarse cell whose centre is at or before a position on both axes, and how far the position lies
    /// on towards the next centres (0 to 1): the four cells to blend for a value there, and their weights.
    /// </summary>
    /// <param name="blockX">Position X, blocks (a column's centre is at its X + 0.5).</param>
    /// <param name="blockZ">Position Z, blocks.</param>
    internal (CoarseCell Corner, float AlongRows, float AlongColumns) CoarseCorner(double blockX, double blockZ)
    {
        _provider.CoarseCellAt(blockX, blockZ, out int row, out int column, out float alongRows, out float alongColumns);
        return (new CoarseCell(row, column), alongRows, alongColumns);
    }
}
