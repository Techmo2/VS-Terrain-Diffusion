using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VSTerrainDiffusion.WorldGen;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// The coarse map: the model's first stage, elevation and climate in cells 7.68 km across, which the rest
/// of the terrain is generated from. Read it to see a world at large: its seas, mountains and climates,
/// hundreds of kilometres at a time, for a fraction of what the terrain itself costs.
///
/// <para>The map is made before any river is drawn, and no river changes it, so it may be read from
/// anywhere, a river drawing included: the coarse stage has a lock of its own and never waits for the
/// inference device's turn. Plan rivers on it; the model then makes their valleys in the terrain.</para>
///
/// <para><b>Cost.</b> The map is made in overlapping windows tens of cells across, and kept (in the
/// world's tile database too), so reading cells already made takes microseconds; reading new ones runs
/// the coarse model once per window, far cheaper than generating the terrain of even one cell. A read may
/// cover at most <see cref="MaxCellsPerSide"/> cells a side.</para>
/// </summary>
public sealed class CoarseMap
{
    /// <summary>The most cells a <see cref="Read(CoarseArea, CancellationToken)"/> may cover along each side: about 3,900 km.</summary>
    public const int MaxCellsPerSide = 512;

    /// <summary>
    /// Cells a side of the pieces a read is made in: a read can be cancelled between them, and other
    /// questions about the map get a turn between them, so a large read does not hold up the rest.
    /// </summary>
    private const int PieceCells = 64;

    /// <summary>The world it belongs to.</summary>
    private readonly DiffusionWorld _world;

    /// <summary>A world's coarse map.</summary>
    /// <param name="world">The world.</param>
    internal CoarseMap(DiffusionWorld world)
    {
        _world = world;
    }

    /// <summary>Channels per cell: 13 for the seasonal coarse model, 6 for the annual one (<see cref="CoarseChannels"/>).</summary>
    public int ChannelCount => _world.Climate.ChannelCount;

    /// <summary>The names of this map's channels, in order (<see cref="CoarseChannels.Names"/>).</summary>
    public IReadOnlyList<string> ChannelNames => CoarseChannels.Names.Take(ChannelCount).ToArray();

    /// <summary>What reading the map needs: nothing, it never waits on a drawing.</summary>
    private const QueryNeeds Needs = QueryNeeds.Nothing;

    /// <summary>The map's name, for messages.</summary>
    private const string Name = "The coarse map";

    /// <summary>Reads the map over a rectangle of cells, making whatever of it is not made yet.</summary>
    /// <param name="area">The cells; 1 to <see cref="MaxCellsPerSide"/> a side.</param>
    /// <param name="cancellation">Stops the read between pieces of <see cref="PieceCells"/> cells.</param>
    /// <returns>The cells' channels.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The area is empty or too large.</exception>
    /// <exception cref="TerrainQueryException">The model failed.</exception>
    public CoarseTile Read(CoarseArea area, CancellationToken cancellation = default)
    {
        CheckArea(area);
        string question = Name;
        TerrainDiffusionProvider provider = _world.Admit(Needs, question);
        try
        {
            return ReadPieces(provider, area, cancellation);
        }
        catch (Exception e) when (DiffusionWorld.IsFailure(e))
        {
            throw _world.Failure($"{question} over {area}", e);
        }
    }

    /// <summary>
    /// Reads the map around an area of columns: every cell whose box holds one of them, and the ring of
    /// cells around those, so <see cref="CoarseTile.Sample"/> blends like the world anywhere in the area.
    /// </summary>
    /// <param name="area">The columns.</param>
    /// <param name="cancellation">Stops the read between pieces.</param>
    /// <exception cref="ArgumentOutOfRangeException">The area is empty or too large.</exception>
    /// <exception cref="TerrainQueryException">The model failed.</exception>
    public CoarseTile Read(BlockArea area, CancellationToken cancellation = default)
    {
        if (area.IsEmpty) throw new ArgumentOutOfRangeException(nameof(area), "the area holds no column");
        return Read(_world.Grid.CoarseAreaCovering(area).Grow(1), cancellation);
    }

    /// <summary>
    /// <see cref="Read(CoarseArea, CancellationToken)"/> on the thread pool, for callers that must not block.
    /// The coarse map never waits behind terrain generation, so this needs no queue of its own.
    /// </summary>
    /// <param name="area">The cells.</param>
    /// <param name="cancellation">Stops the read before it starts or between pieces.</param>
    public Task<CoarseTile> ReadAsync(CoarseArea area, CancellationToken cancellation = default)
    {
        CheckArea(area);
        return _world.AskAsync(Needs, Name, () => Read(area, cancellation), cancellation);
    }

    /// <summary>
    /// <see cref="ReadAsync"/>, with the map handed to <paramref name="onResult"/> on the server's main thread,
    /// or why there is none to <paramref name="onFailure"/>: a <see cref="TerrainQueryException"/> if the model
    /// failed, an <see cref="ObjectDisposedException"/> if the world ended first, an
    /// <see cref="OperationCanceledException"/> if the request was cancelled. Without
    /// <paramref name="onFailure"/>, a failure is logged.
    /// </summary>
    /// <param name="area">The cells.</param>
    /// <param name="onResult">Gets the map, on the main thread.</param>
    /// <param name="onFailure">Gets the failure, on the main thread; or null.</param>
    /// <param name="cancellation">Cancels the request.</param>
    public void Request(CoarseArea area, Action<CoarseTile> onResult, Action<Exception> onFailure = null,
                        CancellationToken cancellation = default) =>
        _world.OnMainThread(ReadAsync(area, cancellation), onResult, onFailure, $"The coarse map over {area}");

    /// <summary>
    /// Every channel at a position, blended bilinearly between the centres of the four cells around it, the
    /// way the terrain reads its climate from the map.
    /// </summary>
    /// <param name="blockX">Position X, blocks (a column's centre is at its X + 0.5).</param>
    /// <param name="blockZ">Position Z, blocks.</param>
    /// <param name="channels">Receives one value per channel; at least <see cref="ChannelCount"/> long.</param>
    /// <exception cref="ArgumentException"><paramref name="channels"/> is too short.</exception>
    /// <exception cref="TerrainQueryException">The model failed.</exception>
    public void Sample(double blockX, double blockZ, Span<float> channels)
    {
        int count = ChannelCount;
        if (channels.Length < count) throw new ArgumentException($"needs room for {count} channels", nameof(channels));

        string question = Name;
        TerrainDiffusionProvider provider = _world.Admit(Needs, question);
        float[] corners;
        (CoarseCell corner, float alongRows, float alongColumns) = _world.Grid.CoarseCorner(blockX, blockZ);
        try
        {
            corners = provider.ReadCoarse(corner.Row, corner.Column, 2, 2);
        }
        catch (Exception e) when (DiffusionWorld.IsFailure(e))
        {
            throw _world.Failure($"{question} at ({blockX}, {blockZ})", e);
        }
        TerrainDiffusionProvider.InterpolateCorners(corners, count, alongRows, alongColumns, channels);
    }

    /// <summary>Reads an area piece by piece into one tile.</summary>
    private CoarseTile ReadPieces(TerrainDiffusionProvider provider, CoarseArea area, CancellationToken cancellation)
    {
        int channels = ChannelCount;
        var values = new float[channels * area.Rows * area.Columns];
        for (int r = 0; r < area.Rows; r += PieceCells)
        {
            int rows = Math.Min(PieceCells, area.Rows - r);
            for (int c = 0; c < area.Columns; c += PieceCells)
            {
                cancellation.ThrowIfCancellationRequested();
                int columns = Math.Min(PieceCells, area.Columns - c);
                float[] piece = provider.ReadCoarse(area.FirstRow + r, area.FirstColumn + c, rows, columns);
                for (int ch = 0; ch < channels; ch++)
                {
                    for (int pr = 0; pr < rows; pr++)
                    {
                        Array.Copy(piece, (ch * rows + pr) * columns,
                                   values, (ch * area.Rows + r + pr) * area.Columns + c, columns);
                    }
                }
            }
        }
        return new CoarseTile(area, channels, values, _world.Grid);
    }

    /// <summary>Throws unless an area is one cell or more, and no more than <see cref="MaxCellsPerSide"/>, a side.</summary>
    private static void CheckArea(CoarseArea area)
    {
        if (area.IsEmpty) throw new ArgumentOutOfRangeException(nameof(area), "the area holds no cell");
        if (area.Rows > MaxCellsPerSide || area.Columns > MaxCellsPerSide)
            throw new ArgumentOutOfRangeException(nameof(area), $"at most {MaxCellsPerSide} cells a side can be read at once");
    }
}
