using System;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// The coarse map over a rectangle of cells, as <see cref="CoarseMap.Read(CoarseArea, System.Threading.CancellationToken)"/>
/// returned it: every channel (<see cref="CoarseChannels"/>) of every cell, in real units. A snapshot,
/// safe to keep and to read from any thread. A cell the model left empty - which only a failed window
/// could - reads NaN.
///
/// <para>Cells are read by the world's own <see cref="CoarseCell"/> (<see cref="At"/>, <see cref="IsSea"/>)
/// or by row and column within the tile, counted from <see cref="CoarseArea.First"/> (the indexer,
/// <see cref="Channel"/>, row-major).</para>
/// </summary>
public sealed class CoarseTile
{
    /// <summary>The values, channel-major then row-major: channel c of (row r, column q) at (c * Rows + r) * Columns + q.</summary>
    private readonly float[] _values;

    /// <summary>The world's grid, to place cells and positions.</summary>
    private readonly WorldGrid _grid;

    /// <summary>A tile from its decoded values.</summary>
    /// <param name="area">The cells.</param>
    /// <param name="channelCount">Channels per cell.</param>
    /// <param name="values">The values, laid out as <see cref="_values"/>.</param>
    /// <param name="grid">The world's grid.</param>
    internal CoarseTile(CoarseArea area, int channelCount, float[] values, WorldGrid grid)
    {
        Area = area;
        ChannelCount = channelCount;
        _values = values;
        _grid = grid;
    }

    /// <summary>The cells it covers.</summary>
    public CoarseArea Area { get; }

    /// <summary>Channels per cell: 13 for the seasonal coarse model, 6 for the annual one.</summary>
    public int ChannelCount { get; }

    /// <summary>Rows (along Z).</summary>
    public int Rows => Area.Rows;

    /// <summary>Columns (along X).</summary>
    public int Columns => Area.Columns;

    /// <summary>A channel of the cell at a row and column of the tile, counted from its first cell.</summary>
    /// <param name="channel">The channel (<see cref="CoarseChannels"/>).</param>
    /// <param name="row">Row in the tile.</param>
    /// <param name="column">Column in the tile.</param>
    public float this[int channel, int row, int column]
    {
        get
        {
            CheckChannel(channel);
            if ((uint)row >= (uint)Rows) throw new ArgumentOutOfRangeException(nameof(row));
            if ((uint)column >= (uint)Columns) throw new ArgumentOutOfRangeException(nameof(column));
            return _values[(channel * Rows + row) * Columns + column];
        }
    }

    /// <summary>A channel of one of the world's cells, which must be in the tile.</summary>
    /// <param name="channel">The channel (<see cref="CoarseChannels"/>).</param>
    /// <param name="cell">The cell.</param>
    public float At(int channel, CoarseCell cell) => this[channel, cell.Row - Area.FirstRow, cell.Column - Area.FirstColumn];

    /// <summary>One channel of every cell, row-major: (row, column) of the tile at row * <see cref="Columns"/> + column.</summary>
    /// <param name="channel">The channel (<see cref="CoarseChannels"/>).</param>
    public ReadOnlySpan<float> Channel(int channel)
    {
        CheckChannel(channel);
        int cells = Rows * Columns;
        return _values.AsSpan(channel * cells, cells);
    }

    /// <summary>A cell's mean elevation, metres above sea level.</summary>
    /// <param name="cell">The cell, which must be in the tile.</param>
    public float ElevationMetres(CoarseCell cell) => At(CoarseChannels.Elevation, cell);

    /// <summary>
    /// Whether a cell is sea at its centre: its mean elevation is below sea level. Between centres the
    /// coast is where the elevation blended between them crosses 0 (<see cref="SeaMap.IsSea"/>).
    /// </summary>
    /// <param name="cell">The cell, which must be in the tile.</param>
    public bool IsSea(CoarseCell cell) => ElevationMetres(cell) < 0f;

    /// <summary>Whether a cell is in the tile.</summary>
    /// <param name="cell">The cell.</param>
    public bool Contains(CoarseCell cell) => Area.Contains(cell);

    /// <summary>
    /// A channel at a position, blended bilinearly between the centres of the four cells around it, the
    /// way the terrain reads its climate from the map. Beyond the outermost centres the tile's edge cells
    /// are held, so read a tile one cell wider than where you sample (<see cref="CoarseArea.Grow"/>) for
    /// the blend to be the world's.
    /// </summary>
    /// <param name="channel">The channel (<see cref="CoarseChannels"/>).</param>
    /// <param name="blockX">Position X, blocks (a column's centre is at its X + 0.5).</param>
    /// <param name="blockZ">Position Z, blocks.</param>
    public float Sample(int channel, double blockX, double blockZ)
    {
        CheckChannel(channel);
        (CoarseCell corner, float alongRows, float alongColumns) = _grid.CoarseCorner(blockX, blockZ);
        int row0 = corner.Row - Area.FirstRow, column0 = corner.Column - Area.FirstColumn;
        int r0 = Math.Clamp(row0, 0, Rows - 1), r1 = Math.Clamp(row0 + 1, 0, Rows - 1);
        int c0 = Math.Clamp(column0, 0, Columns - 1), c1 = Math.Clamp(column0 + 1, 0, Columns - 1);
        int plane = channel * Rows;
        float Cell(int r, int c) => _values[(plane + r) * Columns + c];
        return (1 - alongRows) * ((1 - alongColumns) * Cell(r0, c0) + alongColumns * Cell(r0, c1)) +
               alongRows * ((1 - alongColumns) * Cell(r1, c0) + alongColumns * Cell(r1, c1));
    }

    /// <summary>Throws unless a channel is one the tile has.</summary>
    private void CheckChannel(int channel)
    {
        if ((uint)channel >= (uint)ChannelCount)
            throw new ArgumentOutOfRangeException(nameof(channel), $"this world's coarse map has {ChannelCount} channels");
    }
}
