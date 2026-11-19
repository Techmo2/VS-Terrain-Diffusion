namespace TerrainDiffusion.Water;

/// <summary>A snapshot of what a <see cref="RiverGraph"/> has done so far.</summary>
public sealed class RiverGraphStatistics
{
    /// <summary>Tile arrivals so far (<see cref="RiverGraph.Step"/>).</summary>
    public int Step { get; init; }

    /// <summary>Tiles held.</summary>
    public int TilesKnown { get; init; }

    /// <summary>Tiles every level of which is final.</summary>
    public int TilesFilled { get; init; }

    /// <summary>Tiles prepared: their directions and discharge are being decided, or are.</summary>
    public int TilesRouted { get; init; }

    /// <summary>Perimeter cells (ports) whose level still depends on tiles not generated yet.</summary>
    public long OpenPorts { get; init; }

    /// <summary>Lakes (flats) known whole and given their distances.</summary>
    public long Lakes { get; init; }

    /// <summary>Cells of the largest of those lakes.</summary>
    public long LargestLakeCells { get; init; }

    /// <summary>Land cells prepared with no way down, and lakes found with no outlet. Never expected: every
    /// level is filled from the sea.</summary>
    public long LandSinks { get; init; }

    /// <summary>Sweeps of a tile deciding its directions and discharge.</summary>
    public long Sweeps { get; init; }

    /// <summary>Always 0: a decided cell is never revisited (kept for compatibility).</summary>
    public long Violations { get; init; }

    /// <summary>Mean target sinuosity over prepared land cells; null without meandering or before any.</summary>
    public double? MeanSinuosity { get; init; }

    /// <summary>Wall time spent on levels and lakes (spill graphs, the flood, cell levels, lake distances), ms.</summary>
    public double FillMilliseconds { get; init; }

    /// <summary>Wall time spent preparing tiles' flow (headings included), ms.</summary>
    public double RouteMilliseconds { get; init; }

    /// <summary>Time spent on meander headings, summed over threads, ms.</summary>
    public double MeanderMilliseconds { get; init; }

    /// <summary>Wall time spent deciding directions and discharge, and releasing, ms.</summary>
    public double DischargeMilliseconds { get; init; }

    /// <summary>Wall time of the last <see cref="RiverGraph.AddTiles"/>, ms.</summary>
    public double LastAddMilliseconds { get; init; }

    /// <summary>Memory held by the tiles, bytes (approximate).</summary>
    public long Bytes { get; init; }
}
