using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Grid;
using TerrainDiffusion.Water.Lakes;

namespace TerrainDiffusion.Water.World;

/// <summary>
/// Stage 1: the water level of every cell, filled from the sea over the whole generated world with no limit on
/// a lake's size or reach, each level final once nothing still to be generated can change it; and, once a lake
/// is known whole, the distances across it.
/// </summary>
/// <remarks>
/// <para>Each arriving tile is reduced to its spill graph (<see cref="TileSpillGraph"/>, in parallel). One flood
/// over the open ports of every tile (<see cref="OceanFlood"/>) then bounds their levels, and each cell whose port
/// changed takes its level from it: <c>max(Prefill, λ)</c>, exact where the port is final or where the cell's
/// prefill already reaches the port's upper bound. A terminal basin fills until it overflows, however large; a
/// basin with no known way to the sea simply stays open, waiting for the tiles toward its lowest way out.</para>
/// <para>The levels do not depend on the order tiles arrive in, nor on which tiles are forgotten: a final level is
/// the fill of the whole world.</para>
/// <para>Not thread safe: one update at a time.</para>
/// </remarks>
internal sealed class FillStage
{
    /// <summary>The tiles.</summary>
    private readonly TileStore store;
    /// <summary>The flood over every tile's ports.</summary>
    private readonly OceanFlood flood;
    /// <summary>The distances across lakes.</summary>
    private readonly FlatResolver flats;
    /// <summary>Builders, one per concurrent tile.</summary>
    private readonly ObjectPool<SpillGraphBuilder> builders;

    /// <summary>A fill stage over the tiles of <paramref name="store"/>.</summary>
    /// <param name="store">The tiles.</param>
    /// <param name="geometry">Tile tables.</param>
    /// <param name="flatGroundWeight">See <see cref="RiverGraphSettings.FlatGroundWeight"/>.</param>
    /// <param name="maxRetained">Builders kept between arrivals (the most that run at once).</param>
    public FillStage(TileStore store, TileGeometry geometry, double flatGroundWeight, int maxRetained)
    {
        this.store = store;
        flood = new OceanFlood(store, geometry);
        flats = new FlatResolver(store, flatGroundWeight);
        builders = new ObjectPool<SpillGraphBuilder>(() => new SpillGraphBuilder(geometry), maxRetained);
    }

    /// <summary>Ports whose level is not final, over every tile.</summary>
    public long OpenPorts => flood.OpenPorts;

    /// <summary>Lakes given their distances so far.</summary>
    public long Lakes => flats.Lakes;

    /// <summary>Cells of the largest lake so far.</summary>
    public long LargestLakeCells => flats.LargestLakeCells;

    /// <summary>Lakes found with no outlet (never expected).</summary>
    public long OutletlessLakes => flats.OutletlessFlats;

    /// <summary>Reduces a newly arrived tile to its spill graph. Thread safe for distinct tiles.</summary>
    /// <param name="state">The tile.</param>
    /// <returns>Nothing (for <see cref="ParallelWork.Map{T}"/>).</returns>
    public bool BuildSpillGraph(TileState state)
    {
        SpillGraphBuilder builder = builders.Rent();
        try
        {
            state.Spill = builder.Build(state.Elevation, state.ChannelDirection);
        }
        finally
        {
            builders.Return(builder);
        }
        return true;
    }

    /// <summary>
    /// Takes in tiles whose spill graphs are built, and brings every level and lake up to date.
    /// </summary>
    /// <param name="arrivals">The tiles just added (spill graphs built).</param>
    /// <param name="work">Runs the per-tile work, in parallel where allowed.</param>
    /// <param name="changed">Receives the tiles whose levels changed.</param>
    /// <param name="settled">Receives the tiles that got new final levels or lake distances (their directions,
    /// and their neighbours', may now be possible).</param>
    /// <param name="throwIfCancelled">Called now and then; throws to abandon the work.</param>
    public void Update(IReadOnlyList<TileState> arrivals, ParallelWork work, ISet<TileCoord> changed,
                       ISet<TileCoord> settled, Action throwIfCancelled)
    {
        var ports = new HashSet<TileCoord>();
        foreach (TileState state in arrivals)
        {
            flood.Add(state);
            ports.Add(state.Tile);
        }
        flood.Run(ports, throwIfCancelled);

        var touched = new List<TileState>(ports.Count);
        foreach (TileCoord tile in ports)
        {
            if (store.Get(tile) is { Spill: not null } state)
            {
                touched.Add(state);
            }
        }
        touched.Sort((a, b) => a.Tile.CompareTo(b.Tile));
        CellChange[] outcomes = work.Map(touched, UpdateCells);
        var lakeCandidates = new HashSet<TileState>();
        for (int i = 0; i < touched.Count; i++)
        {
            if (outcomes[i].LevelsChanged)
            {
                changed.Add(touched[i].Tile);
            }
            if (!outcomes[i].NewlyFinal)
            {
                continue;
            }
            settled.Add(touched[i].Tile);
            for (int dr = -1; dr <= 1; dr++)
            {
                for (int dc = -1; dc <= 1; dc++)
                {
                    if (store.Get(touched[i].Tile.Offset(dr, dc)) is { FlatsResolved: false } around)
                    {
                        lakeCandidates.Add(around);
                    }
                }
            }
        }
        var ordered = new List<TileState>(lakeCandidates);
        ordered.Sort((a, b) => a.Tile.CompareTo(b.Tile));
        flats.Resolve(ordered, settled, throwIfCancelled);
    }

    /// <summary>Forgets a tile (it is being removed from the store).</summary>
    /// <param name="state">The tile.</param>
    public void Remove(TileState state) => flood.Remove(state);

    /// <summary>
    /// The levels of a tile's open cells from its ports' latest bounds; drops the spill graph once every level
    /// of the tile is final. Thread safe for distinct tiles.
    /// </summary>
    private static CellChange UpdateCells(TileState state)
    {
        TileSpillGraph spill = state.Spill!;
        PortBounds? bounds = state.Bounds;
        float[] level = state.Level, prefill = spill.Prefill, portLevel = state.PortLevel;
        short[] port = spill.Port;
        bool[] final = state.IsLevelFinal;
        bool levelsChanged = false;
        int newlyFinal = 0;
        for (int i = 0; i < level.Length; i++)
        {
            if (final[i])
            {
                continue;
            }
            int p = port[i];
            float value;
            bool exact;
            if (p == TileSpillGraph.Sea)
            {
                (value, exact) = (prefill[i], true);
            }
            else if (!float.IsNaN(portLevel[p]))
            {
                (value, exact) = (MathF.Max(prefill[i], portLevel[p]), true);
            }
            else if (prefill[i] >= bounds!.Upper[p])
            {
                (value, exact) = (prefill[i], true);         // the way through the port can only be lower
            }
            else
            {
                (value, exact) = (MathF.Max(prefill[i], bounds.Lower[p]), false);
            }
            if (value != level[i])
            {
                level[i] = value;
                levelsChanged = true;
            }
            if (exact)
            {
                final[i] = true;
                newlyFinal++;
            }
        }
        state.OpenCells -= newlyFinal;
        if (state.OpenCells == 0)
        {
            state.Spill = null;
            state.Bounds = null;
        }
        return new CellChange(levelsChanged || newlyFinal > 0, newlyFinal > 0);
    }

    /// <summary>What <see cref="UpdateCells"/> did to a tile.</summary>
    /// <param name="LevelsChanged">Whether any level or finality changed.</param>
    /// <param name="NewlyFinal">Whether any cell's level became final.</param>
    private readonly record struct CellChange(bool LevelsChanged, bool NewlyFinal);
}
