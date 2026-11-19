using System;
using System.Collections.Generic;

namespace TerrainDiffusion.Water.Channels;

/// <summary>
/// Where a trunk river crosses the edge of a routing box: the cell inside the box, and the step across the edge
/// (to the cell outside it for an exit; from the cell outside it for an entry).
/// </summary>
/// <param name="Row">Box row of the cell inside.</param>
/// <param name="Column">Box column of the cell inside.</param>
/// <param name="Code">Direction code (<see cref="Grid.D8"/>) of the step across: out of the box at an exit, into
/// the box at an entry.</param>
public readonly record struct BoxCrossing(int Row, int Column, int Code);

/// <summary>A trunk river entering the routing box.</summary>
/// <param name="Crossing">Where it crosses into the box.</param>
/// <param name="Level">Its water surface at the crossing, metres (<see cref="TrunkCrossings.Level"/>).</param>
/// <param name="Area">Its drainage area there, in fine cells.</param>
/// <param name="Flow">Its basin's runoff there, in the units of <see cref="TileWater.RiverFlow"/>.</param>
public readonly record struct TrunkEntry(BoxCrossing Crossing, float Level, double Area, double Flow);

/// <summary>A cell of a routed trunk river, in box coordinates.</summary>
/// <param name="Row">Box row.</param>
/// <param name="Column">Box column.</param>
/// <param name="Direction">Direction code (<see cref="Grid.D8"/>) of its step to the next cell of the river: inside
/// the box, out across the exit, or into the sea.</param>
/// <param name="Level">Its water surface, metres: never higher than the cells upstream of it, above 0.</param>
/// <param name="Area">Its drainage area, fine cells.</param>
/// <param name="Flow">Its basin's runoff, in the units of the entries' <see cref="TrunkEntry.Flow"/>.</param>
public readonly record struct RoutedCell(int Row, int Column, sbyte Direction, float Level, double Area, double Flow);

/// <summary>How trunk rivers bend (<see cref="TrunkMeander"/>).</summary>
public sealed class TrunkMeanderSettings
{
    /// <summary>Sinuosity a free river bends to (path length over straight length), from 1 (straight) up.</summary>
    public double Sinuosity { get; init; } = 1.5;

    /// <summary>A river's bend wavelength in cells, from its drainage area in cells.</summary>
    public Func<double, double> WavelengthCells { get; init; } = _ => 40.0;

    /// <summary>How far above the valley floor a bend may climb, metres: bends shrink where the valley is
    /// narrower.</summary>
    public double ReliefMetres { get; init; } = 8.0;

    /// <summary>The world seed (each river's starting phase).</summary>
    public uint Seed { get; init; }
}

/// <summary>
/// Everything a trunk river's course through one routing box depends on: the box's terrain, where the river
/// enters and leaves, and how much it carries. Routing it (<see cref="TrunkRouter.Route"/>) depends on nothing
/// else, so every caller that builds the same request gets the same river.
/// </summary>
public sealed class TrunkRequest
{
    /// <summary>Box side in cells.</summary>
    public required int Size { get; init; }

    /// <summary>The box's terrain, metres, row-major (<c>Size²</c>); at or below 0 is sea.</summary>
    public required float[] Heights { get; init; }

    /// <summary>World row of the box's first row (seeds the bends' phases).</summary>
    public required long OriginRow { get; init; }

    /// <summary>World column of the box's first column.</summary>
    public required long OriginColumn { get; init; }

    /// <summary>The rivers entering the box (at most 8; they join on the way to the exit).</summary>
    public required IReadOnlyList<TrunkEntry> Entries { get; init; }

    /// <summary>Where the river leaves the box; null where it ends in the sea inside the box.</summary>
    public BoxCrossing? Exit { get; init; }

    /// <summary>Its water surface at the exit crossing, metres (0 with no exit).</summary>
    public float ExitLevel { get; init; }

    /// <summary>The drainage area it carries out of the box, fine cells (the box's own included).</summary>
    public required double ExitArea { get; init; }

    /// <summary>The runoff it carries out of the box.</summary>
    public required double ExitFlow { get; init; }

    /// <summary>How the river bends; null for no bends.</summary>
    public TrunkMeanderSettings? Meander { get; init; }

    /// <summary>Radius of the valley floor around a cell, cells: the lowest ground within it is the floor the
    /// cell's height is measured from.</summary>
    public int ValleyRadiusCells { get; init; } = 24;

    /// <summary>Height above the valley floor at which a cell costs twice as much to cross, metres: the river keeps
    /// to the floor.</summary>
    public double ValleyReliefMetres { get; init; } = 10.0;

    /// <summary>How far apart the hills and hollows of the wander are, cells (<see cref="ValleyTerrain"/>).</summary>
    public int WanderCells { get; init; } = 40;

    /// <summary>How much dearer the wander makes the dearest ground than the cheapest: 0 for none.</summary>
    public double WanderStrength { get; init; } = 1.5;

    /// <summary>How far above the lowest ridge between where a river enters and where it can go a course may climb,
    /// metres: a little room to keep to a valley rather than trace the ridge's lowest contour.</summary>
    public double RidgeSlackMetres { get; init; } = 2.0;

    /// <summary>Checks the request.</summary>
    /// <exception cref="ArgumentException">A size, cell or value is out of range.</exception>
    public void Validate()
    {
        if (Size < 2 || Heights.Length != Size * Size)
        {
            throw new ArgumentException("The heights must be Size² values, Size at least 2.");
        }
        if (Entries.Count > 8)
        {
            throw new ArgumentException("At most 8 entries.");
        }
        foreach (TrunkEntry entry in Entries)
        {
            CheckCell(entry.Crossing);
        }
        if (Exit is { } exit)
        {
            CheckCell(exit);
        }
    }

    /// <summary>Throws unless a crossing's cell lies in the box and its code is a step.</summary>
    private void CheckCell(BoxCrossing crossing)
    {
        if ((uint)crossing.Row >= (uint)Size || (uint)crossing.Column >= (uint)Size || !Grid.D8.IsStep(crossing.Code))
        {
            throw new ArgumentException($"Crossing {crossing} is outside the box or has no step.");
        }
    }
}
