namespace TerrainDiffusion.Water.Valleys;

/// <summary>
/// Looks at a box's solve between its steps (<see cref="ValleyRivers.Probe"/>): for debugging and tuning, e.g. the
/// heights before and after the squeeze. Each grid is row-major, the box's side squared; the arrays are the
/// solver's own, so a probe copies what it keeps and changes nothing.
/// </summary>
public interface IValleyProbe
{
    /// <summary>One step's grid of the box being solved.</summary>
    /// <param name="box">The box being solved.</param>
    /// <param name="stage">Which grid (<see cref="ValleyStage"/>).</param>
    /// <param name="values">Metres (levels and heights), D8 codes or kinds, as the stage says.</param>
    void Grid(BoxCoord box, string stage, float[] values);
}

/// <summary>The grids a solve shows its probe (<see cref="IValleyProbe"/>), in the order it shows them.</summary>
public static class ValleyStage
{
    /// <summary>The box's heights as the terrain gave them, metres.</summary>
    public const string Height = "height";

    /// <summary>The heights with the basin lakes standing on them (what floods and seams run over), metres.</summary>
    public const string Surface = "surface";

    /// <summary>The level of the box flooded with its sides open, metres.</summary>
    public const string OpenLevel = "open-level";

    /// <summary>The ground squeezed to the trunks, metres.</summary>
    public const string Squeezed = "squeezed";

    /// <summary>The trunks' water on the passages through the box, metres (NaN off them).</summary>
    public const string TrunkWater = "trunk-water";

    /// <summary>The level of the squeezed box flooded toward its trunks and sides, metres.</summary>
    public const string MergedLevel = "merged-level";

    /// <summary>Standing water once the seam lakes are drawn, metres.</summary>
    public const string Level = "level";

    /// <summary>River kind per cell (<see cref="RiverKind"/>), before the rivers are held in their banks.</summary>
    public const string Kind = "kind";

    /// <summary>River surface per cell before the rivers are held in their banks, metres (NaN off rivers).</summary>
    public const string RiverSurface = "river-surface";

    /// <summary>The final ground, after the banks pass, metres.</summary>
    public const string Ground = "ground";

    /// <summary>The final river surface, metres (NaN off rivers).</summary>
    public const string FinalSurface = "final-surface";
}
