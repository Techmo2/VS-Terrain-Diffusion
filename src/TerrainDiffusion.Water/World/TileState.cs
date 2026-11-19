using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Grid;
using TerrainDiffusion.Water.Lakes;

namespace TerrainDiffusion.Water.World;

/// <summary>
/// Everything known about one generated tile: its terrain, its water, and how far it is through the stages
/// (levels, then directions and discharge decided together).
/// </summary>
internal sealed class TileState
{
    /// <summary>A newly arrived tile: its elevation, provisional water (dry ground that may still flood) and no
    /// chunk released.</summary>
    /// <param name="tile">The tile.</param>
    /// <param name="elevation">Its elevation (copied).</param>
    /// <param name="chunkCount">Chunks per tile.</param>
    /// <param name="arrivalStep">Index of its arrival.</param>
    /// <param name="runoff">Its runoff per cell (copied), or empty for 1 per cell.</param>
    /// <param name="channels">Its channel cells (<see cref="ChannelCell"/>), or null or empty for none.</param>
    public TileState(TileCoord tile, ReadOnlySpan<float> elevation, int chunkCount, int arrivalStep,
                     ReadOnlySpan<float> runoff = default, ChannelCell[]? channels = null)
    {
        Tile = tile;
        Elevation = elevation.ToArray();
        Runoff = runoff.IsEmpty ? null : runoff.ToArray();
        if (channels is { Length: > 0 })
        {
            ChannelDirection = new sbyte[elevation.Length];
            Array.Fill(ChannelDirection, D8.Undecided);
            ChannelDischarge = new float[elevation.Length];
            ChannelFlow = new float[elevation.Length];
            foreach (ChannelCell channel in channels)
            {
                ChannelDirection[channel.Cell] = channel.Direction;
                ChannelDischarge[channel.Cell] = channel.Discharge;
                ChannelFlow[channel.Cell] = channel.RiverFlow;
            }
        }
        RiverFlow = new float[elevation.Length];
        Level = elevation.ToArray();
        IsLevelFinal = new bool[elevation.Length];
        OpenCells = elevation.Length;
        Discharge = new float[elevation.Length];
        IsFinal = new bool[elevation.Length];
        ChunkReleaseStep = new int[chunkCount];
        Array.Fill(ChunkReleaseStep, -1);
        ArrivalStep = arrivalStep;
    }

    /// <summary>The tile.</summary>
    public TileCoord Tile { get; }

    /// <summary>Index of the arrival that brought it.</summary>
    public int ArrivalStep { get; }

    /// <summary>Terrain height in metres per cell, row-major.</summary>
    public float[] Elevation { get; }

    /// <summary>Water surface per cell (metres): the exact fill level where <see cref="IsLevelFinal"/>, else the
    /// highest level known to be reached so far (a lower bound, at least the ground).</summary>
    public float[] Level { get; }

    /// <summary>Whether each cell's <see cref="Level"/> is exact and final.</summary>
    public bool[] IsLevelFinal { get; }

    /// <summary>Cells whose level is not final yet.</summary>
    public int OpenCells { get; set; }

    /// <summary>Whether every cell's level is final.</summary>
    public bool IsFilled => OpenCells == 0;

    /// <summary>The tile reduced to its ports (see <see cref="TileSpillGraph"/>); dropped once every level of
    /// the tile is final.</summary>
    public TileSpillGraph? Spill { get; set; }

    /// <summary>Per port, its height (kept after <see cref="Spill"/> is dropped: neighbours' seams need it).</summary>
    public float[] PortHeight { get; set; } = Array.Empty<float>();

    /// <summary>Per port, its exact water level once final, NaN while open.</summary>
    public float[] PortLevel { get; set; } = Array.Empty<float>();

    /// <summary>The bounds on the open ports' levels from the last flood; null once every port is final.</summary>
    public PortBounds? Bounds { get; set; }

    /// <summary>Ports whose level is not final yet.</summary>
    public int OpenPorts { get; set; }

    /// <summary>Per cell, its least-cost distance across its lake (flat) to the lake's outlets, NaN off lakes and
    /// until the lake is known whole (see <see cref="FlatResolver"/>); null while the tile has none.</summary>
    public float[]? FlatDistance { get; set; }

    /// <summary>Whether every flat cell of the tile has its distance.</summary>
    public bool FlatsResolved { get; set; }

    /// <summary>The tiles that held up this tile's flats at the last attempt: missing ones, or ones with open
    /// levels (for the demand search).</summary>
    public HashSet<TileCoord> FlatBlockers { get; } = new();

    /// <summary>River discharge per cell: upstream cells, capped at the discharge cap. Exact where
    /// <see cref="IsFinal"/>; elsewhere the part known so far (a lower bound, 0 before the tile's first
    /// sweep).</summary>
    public float[] Discharge { get; }

    /// <summary>Whether each cell is decided: its discharge and direction can no longer change.</summary>
    public bool[] IsFinal { get; }

    /// <summary>The water each cell gives its river (any unit, e.g. runoff), row-major; null for 1 per
    /// cell.</summary>
    public float[]? Runoff { get; }

    /// <summary>Per cell, its channel direction (<see cref="ChannelCell.Direction"/>), or
    /// <see cref="D8.Undecided"/> off the channels; null when the tile has no channel cell.</summary>
    public sbyte[]? ChannelDirection { get; }

    /// <summary>Per cell, its channel discharge (<see cref="ChannelCell.Discharge"/>); null as
    /// <see cref="ChannelDirection"/> is.</summary>
    public float[]? ChannelDischarge { get; }

    /// <summary>Per cell, its channel flow (<see cref="ChannelCell.RiverFlow"/>); null as
    /// <see cref="ChannelDirection"/> is.</summary>
    public float[]? ChannelFlow { get; }

    /// <summary>Whether a cell is a channel cell (<see cref="ChannelCell"/>).</summary>
    /// <param name="cell">The cell.</param>
    /// <returns>True on a channel.</returns>
    public bool IsChannel(int cell) => ChannelDirection is { } channel && channel[cell] >= 0;

    /// <summary>Per cell, the <see cref="Runoff"/> of every cell upstream, the cell included: final where
    /// <see cref="IsFinal"/> (at least that, where the discharge reached the cap), 0 before.</summary>
    public float[] RiverFlow { get; }

    /// <summary>Per chunk of the tile (row-major), the step it was released at; −1 while not released.</summary>
    public int[] ChunkReleaseStep { get; }

    /// <summary>Whether every chunk of the tile is released.</summary>
    public bool IsFullyReleased { get; set; }

    /// <summary>The flow state (directions as they are decided), once the tile is prepared.</summary>
    public TileFlow? Flow { get; set; }

    /// <summary>Whether the tile is prepared: its directions are being decided (see <see cref="FlowStage"/>).</summary>
    public bool IsRouted => Flow is not null;

    /// <summary>Which cells are drawn as rivers, under the graph's <see cref="RiverPruning"/>; null without one or
    /// before the tile is routed.</summary>
    public RiverCells? Rivers { get; set; }

    /// <summary>Approximate memory held, in bytes.</summary>
    public long ByteSize => 4L * Elevation.Length * 4 + 4L * (Runoff?.Length ?? 0) + 9L * (ChannelDirection?.Length ?? 0) + 2L * IsFinal.Length + 4L * (FlatDistance?.Length ?? 0)
                            + 4L * ChunkReleaseStep.Length + 8L * PortHeight.Length + (Spill?.ByteSize ?? 0)
                            + (Bounds?.ByteSize ?? 0) + (Flow?.ByteSize ?? 0) + (Rivers?.ByteSize ?? 0);
}

/// <summary>
/// What the last flood (<see cref="OceanFlood"/>) bounded the open ports of one tile to: the true level lies in
/// <c>[Lower, Upper]</c>, and the port is final when they meet.
/// </summary>
internal sealed class PortBounds
{
    /// <summary>Bounds for <paramref name="ports"/> ports, with nothing known yet.</summary>
    /// <param name="ports">Ports per tile.</param>
    public PortBounds(int ports)
    {
        Upper = new float[ports];
        Lower = new float[ports];
        EscapeTile = new TileCoord[ports];
        EscapePort = new int[ports];
        Array.Fill(Upper, float.PositiveInfinity);
        Array.Fill(EscapePort, -1);
    }

    /// <summary>Per port, the lowest level of a known way to the sea (+∞ if none).</summary>
    public float[] Upper { get; }

    /// <summary>Per port, the lowest level of any way out (to the sea, or into a tile not generated yet).</summary>
    public float[] Lower { get; }

    /// <summary>Per port, the tile of the port whose unexplored side gives <see cref="Lower"/>.</summary>
    public TileCoord[] EscapeTile { get; }

    /// <summary>Per port, that port, or −1 where <see cref="Lower"/> comes from the sea.</summary>
    public int[] EscapePort { get; }

    /// <summary>Approximate memory held, in bytes.</summary>
    public long ByteSize => 20L * Upper.Length;
}
