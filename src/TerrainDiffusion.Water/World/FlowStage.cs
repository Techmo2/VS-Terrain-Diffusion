using System;
using System.Collections.Generic;
using System.Diagnostics;
using TerrainDiffusion.Water.Grid;
using TerrainDiffusion.Water.Meander;
using TerrainDiffusion.Water.Routing;

namespace TerrainDiffusion.Water.World;

/// <summary>What preparing one tile did (merged into the statistics by the caller).</summary>
/// <param name="LandSinks">Land cells left with no way down (never expected: every level is filled from the
/// sea, so every lake has an outlet).</param>
/// <param name="SinuositySum">Target sinuosity summed over the tile's land cells.</param>
/// <param name="LandCells">Land cells of the tile.</param>
/// <param name="MeanderTicks">Stopwatch ticks spent on headings.</param>
internal readonly record struct PrepareOutcome(int LandSinks, double SinuositySum, int LandCells, long MeanderTicks);

/// <summary>
/// Stages 2 and 3 of a tile: each cell's direction and discharge, decided together, cell by cell, as soon as the
/// discharge is final, because a wider river meanders at a longer wavelength.
/// </summary>
/// <remarks>
/// <para><b>Preparing</b> (<see cref="IsReady"/>, <see cref="Prepare"/>) needs the final levels of the tile and of
/// its neighbours' cells within the meander padding, and the distances across its lakes. It works out everything
/// a cell's direction depends on except its discharge (<see cref="TileFlowInputs"/>): the neighbours it may step
/// to, and the meander headings. Tiles are prepared in parallel.</para>
/// <para><b>Deciding</b> (<see cref="Propagate"/>). The neighbours that may step into a cell
/// (<see cref="TileFlowInputs.Allowed"/>, strictly downhill on the filled surface, so acyclic) are the only ones
/// that can bring it water. Most directions do not depend on discharge (a cell held in by the relief, on flat
/// ground, in the sea, or any cell when the wavelength does not grow) and are known when the tile is prepared;
/// such a cell holds up only the neighbour it steps into. A cell that meanders at a growing wavelength holds up
/// every neighbour it may step into until its own discharge is final. Once nothing holds a cell up, its discharge
/// <c>Q = 1 + inflow</c> is final (or once the known part reaches the discharge cap), and if its direction is not
/// known yet it is decided with the meander field at the wavelength for <c>Q</c>
/// (<see cref="MeanderField.WavelengthScale"/>). Inside a tile this is a topological
/// propagation (Kahn's algorithm) on counts of undecided upstream neighbours; across a seam each sweep gathers
/// afresh what the neighbours' decided perimeter cells send in, and which neighbour tiles still hold a cell that
/// may (missing, not prepared, or undecided), along the seams facing the neighbours that changed since the
/// tile's last sweep. A sweep that decides perimeter cells queues the neighbours they may step into, until
/// nothing more can be decided.</para>
/// <para>With a wavelength that does not grow, every direction and discharge is exactly that of solving the
/// directions first and the discharge after, and a cell waits only on the cells upstream of it. With growth, a
/// cell also waits on the meandering cells that may step into it, and on what they wait on.</para>
/// <para>After deciding, each sweep passes the discharge known so far down every known direction of its
/// undecided cells (a lower bound, as the discharge only grows): it is the provisional
/// <see cref="TileState.Discharge"/> the river pruning reads, and a cell whose lower bound reaches the discharge
/// cap is decided at the cap without waiting for the rest of its watershed.</para>
/// <para>A cell's water is final once decided; a chunk is released once every cell of its tile within the
/// release margin of it is (<see cref="RiverGraphSettings.ReleaseMarginCells"/>).</para>
/// <para>Thread safety: <see cref="Prepare"/> may run for several tiles at once (each writes only its own state);
/// <see cref="Propagate"/> is sequential.</para>
/// </remarks>
internal sealed class FlowStage
{
    /// <summary>The tiles.</summary>
    private readonly TileStore store;
    /// <summary>Tile tables.</summary>
    private readonly TileGeometry geometry;
    /// <summary>Headings; null for steepest descent.</summary>
    private readonly MeanderField? meander;
    /// <summary>Discharge cap (+∞ for none).</summary>
    private readonly double cap;
    /// <summary>Cells around a chunk, within its tile, that must be decided before it is released.</summary>
    private readonly int releaseMargin;
    /// <summary>Cells of the neighbours whose levels a tile's preparation reads: the meander padding, at least 2.</summary>
    private readonly int margin;
    /// <summary>Scratch per concurrent preparation.</summary>
    private readonly ObjectPool<Workspace> workspaces;

    /// <summary>Sweep scratch: the 8 neighbouring tiles (D8 slot order), null where not held.</summary>
    private readonly TileState?[] neighbours = new TileState?[D8.NeighbourCount];
    /// <summary>Sweep scratch: per cell, a lower bound on its discharge from the last bound pass (0 before).</summary>
    private readonly double[] lowerBound;
    /// <summary>Sweep scratch: per cell, the undecided cells of the tile with a known direction into it, not yet
    /// passed on in the bound pass.</summary>
    private readonly int[] boundWaits;
    /// <summary>Sweep scratch: the cells whose lower bound is complete (a queue).</summary>
    private readonly int[] boundOrder;
    /// <summary>Sweep scratch: the cells ready to decide (a stack).</summary>
    private int[] ready;
    /// <summary>Entries of <see cref="ready"/> in use.</summary>
    private int readyCount;

    /// <summary>A flow stage over <paramref name="store"/>.</summary>
    /// <param name="store">The tiles.</param>
    /// <param name="geometry">Tile tables.</param>
    /// <param name="meander">Headings; null for steepest descent.</param>
    /// <param name="cap">Discharge cap (+∞ for none).</param>
    /// <param name="releaseMargin">See <see cref="RiverGraphSettings.ReleaseMarginCells"/>.</param>
    /// <param name="maxRetained">Workspaces kept between preparations (the most that run at once).</param>
    public FlowStage(TileStore store, TileGeometry geometry, MeanderField? meander, double cap, int releaseMargin,
                     int maxRetained)
    {
        this.store = store;
        this.geometry = geometry;
        this.meander = meander;
        this.cap = cap;
        this.releaseMargin = releaseMargin;
        margin = Math.Min(geometry.Size, Math.Max(2, meander?.PaddingFor(geometry.Size) ?? 0));
        workspaces = new ObjectPool<Workspace>(() => new Workspace(geometry.Size), maxRetained);
        ready = new int[geometry.CellCount];
        lowerBound = new double[geometry.CellCount];
        boundWaits = new int[geometry.CellCount];
        boundOrder = new int[geometry.CellCount];
    }

    /// <summary>Sweeps made so far.</summary>
    public long Sweeps { get; private set; }

    // ------------------------------------------------------------------------------------------------------------
    // Preparing
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether <paramref name="state"/> can be prepared: not prepared yet, every level of it final and its lakes'
    /// distances known, and the levels of its 8 neighbours final within <see cref="margin"/> cells of it.
    /// </summary>
    /// <param name="state">The tile.</param>
    /// <returns>True if ready.</returns>
    public bool IsReady(TileState state)
    {
        if (state.IsRouted || !state.IsFilled || !state.FlatsResolved)
        {
            return false;
        }
        int t = geometry.Size;
        for (int slot = 0; slot < D8.NeighbourCount; slot++)
        {
            int dr = D8.RowStep[slot], dc = D8.ColumnStep[slot];
            TileState? neighbour = store.Get(state.Tile.Offset(dr, dc));
            if (neighbour is null)
            {
                return false;
            }
            if (neighbour.IsFilled)
            {
                continue;
            }
            (int rowStart, int rowEnd) = dr switch { -1 => (t - margin, t), 1 => (0, margin), _ => (0, t) };
            (int columnStart, int columnEnd) = dc switch { -1 => (t - margin, t), 1 => (0, margin), _ => (0, t) };
            for (int row = rowStart; row < rowEnd; row++)
            {
                if (Array.IndexOf(neighbour.IsLevelFinal, false, row * t + columnStart, columnEnd - columnStart) >= 0)
                {
                    return false;
                }
            }
        }
        return true;
    }

    /// <summary>Prepares a ready tile (see <see cref="IsReady"/>): sets its <see cref="TileState.Flow"/>, with
    /// nothing decided yet.</summary>
    /// <param name="state">The tile.</param>
    /// <returns>What was done.</returns>
    public PrepareOutcome Prepare(TileState state)
    {
        Workspace workspace = workspaces.Rent();
        try
        {
            return PrepareWith(state, workspace);
        }
        finally
        {
            workspaces.Return(workspace);
        }
    }

    /// <summary>Prepares from the 3 × 3 tiles around <paramref name="state"/>.</summary>
    private PrepareOutcome PrepareWith(TileState state, Workspace workspace)
    {
        int t = geometry.Size, side = 3 * t;
        store.CopyWindow(state.Tile, t, s => s.Level, workspace.Level, float.NaN);
        store.CopyWindow(state.Tile, t, s => s.FlatDistance, workspace.Across, float.NaN);

        MeanderHeadings? headings = null;
        LandSinuosity land = default;
        long meanderTicks = 0;
        if (meander is not null)
        {
            long start = Stopwatch.GetTimestamp();
            land = ComputeHeadings(state.Tile, workspace.Level, side, t, workspace);
            headings = workspace.Headings;
            meanderTicks = Stopwatch.GetTimestamp() - start;
        }

        bool followsRiver = meander?.FollowsRiver == true;
        TileFlowInputs inputs = TileFlowInputs.Build(workspace.Level, workspace.Across, side, t, t, headings, followsRiver,
                                                     state.ChannelDirection);
        int sinks = 0;
        foreach (CellKind kind in inputs.Kind)
        {
            sinks += kind == CellKind.Stuck ? 1 : 0;
        }
        state.Flow = new TileFlow(inputs, geometry, meander?.WavelengthGrows == true, followsRiver);
        return new PrepareOutcome(sinks, land.Sum, land.Cells, meanderTicks);
    }

    /// <summary>The tile's headings into <c>workspace.Headings</c>; returns the target sinuosity summed over
    /// its land cells, and their count.</summary>
    private LandSinuosity ComputeHeadings(TileCoord tile, ReadOnlySpan<float> window, int side, int tileStart,
                                          Workspace workspace)
    {
        MeanderField field = meander!;
        int t = geometry.Size;
        int padding = field.PaddingFor(t);
        int cropSide = t + 2 * padding;
        Span<double> crop = workspace.CropFor(cropSide);
        int origin = tileStart - padding;
        for (int row = 0; row < cropSide; row++)
        {
            ReadOnlySpan<float> source = window.Slice((origin + row) * side + origin, cropSide);
            Span<double> target = crop.Slice(row * cropSide, cropSide);
            for (int column = 0; column < cropSide; column++)
            {
                target[column] = source[column];
            }
        }
        field.ComputeHeadings(crop, padding, t, (long)tile.Row * t, (long)tile.Column * t, workspace.Headings,
                              workspace.Meander);

        double sum = 0.0;
        int land = 0;
        for (int row = 0; row < t; row++)
        {
            for (int column = 0; column < t; column++)
            {
                if (crop[(padding + row) * cropSide + padding + column] > 0.0)
                {
                    sum += workspace.Headings.Sinuosity[row * t + column];
                    land++;
                }
            }
        }
        return new LandSinuosity(sum, land);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Deciding
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Sweeps tiles until nothing more can be decided: each prepared tile of <paramref name="start"/>, and every
    /// prepared tile a sweep decided cells that may step into.
    /// </summary>
    /// <param name="start">Tiles to sweep first: those just prepared, and the prepared tiles beside anything that
    /// changed (a neighbour prepared, or a neighbour's levels made final).</param>
    /// <param name="step">Release step for chunks that become final.</param>
    /// <param name="changed">Receives the tiles whose water changed.</param>
    /// <param name="released">Receives the chunks released.</param>
    /// <param name="throwIfCancelled">Called between sweeps; throws to abandon the work.</param>
    public void Propagate(IEnumerable<TileCoord> start, int step, ISet<TileCoord> changed, List<ReleasedChunk> released,
                          Action throwIfCancelled)
    {
        var queue = new Stack<TileCoord>();
        var queued = new HashSet<TileCoord>();
        foreach (TileCoord tile in start)
        {
            if (store.Get(tile)?.Flow is { IsDecided: false } flow)
            {
                flow.DirtySlots = TileFlow.AllSlots;          // any neighbour may have changed
                if (queued.Add(tile))
                {
                    queue.Push(tile);
                }
            }
        }
        while (queue.Count > 0)
        {
            throwIfCancelled();
            TileCoord tile = queue.Pop();
            queued.Remove(tile);
            int reached = Sweep(store.Get(tile)!, step, changed, released);
            for (int slot = 0; slot < D8.NeighbourCount; slot++)
            {
                if ((reached & (1 << slot)) == 0)
                {
                    continue;
                }
                TileCoord neighbour = tile.Offset(D8.RowStep[slot], D8.ColumnStep[slot]);
                if (store.Get(neighbour)?.Flow is { IsDecided: false } flow)
                {
                    flow.DirtySlots |= 1 << D8.Opposite(slot);    // its seam facing this tile
                    if (queued.Add(neighbour))
                    {
                        queue.Push(neighbour);
                    }
                }
            }
        }
    }

    /// <summary>
    /// One sweep of a prepared tile: gathers what crosses its changed seams, then decides every cell it can.
    /// Returns the neighbouring tiles (bit per slot) that newly decided perimeter cells may step into.
    /// </summary>
    private int Sweep(TileState state, int step, ISet<TileCoord> changed, List<ReleasedChunk> released)
    {
        TileFlow flow = state.Flow!;
        int dirty = flow.DirtySlots;
        flow.DirtySlots = 0;
        Sweeps++;
        GatherAcrossSeams(state, flow, dirty);

        int[] portOfCell = geometry.PortOfCell;
        float[] discharge = state.Discharge;
        bool[] final = state.IsFinal;
        bool changedAny = false;
        readyCount = 0;

        // Seeds: the first sweep looks at every cell; later ones only at the perimeter, the one place where what
        // a cell waits on can change between sweeps (inside, every change is followed as it happens)
        if (!flow.Started)
        {
            flow.Started = true;
            changedAny = true;
            for (int cell = 0; cell < final.Length; cell++)
            {
                if (IsDecidable(flow, cell, portOfCell[cell]))
                {
                    PushReady(cell);
                }
            }
        }
        else
        {
            for (int slot = 0; slot < D8.NeighbourCount; slot++)
            {
                if ((dirty & (1 << slot)) == 0)
                {
                    continue;
                }
                foreach (int cell in geometry.EdgeCellsFacing(slot))
                {
                    if (final[cell])
                    {
                        continue;
                    }
                    int port = portOfCell[cell];
                    if (IsDecidable(flow, cell, port))
                    {
                        PushReady(cell);
                    }
                }
            }
        }

        int undecidedBefore = flow.Undecided;
        Array.Clear(lowerBound);
        int reached = DecideReady(state, flow);
        // Pass the known discharge down; cells it brings to the cap are decided there, and so on downstream
        while (!flow.IsDecided && BoundUndecided(state, flow, ref reached, ref changedAny))
        {
            reached |= DecideReady(state, flow);
        }
        if (flow.Undecided != undecidedBefore)
        {
            changedAny = true;
            Release(state, step, released);
        }
        if (changedAny)
        {
            changed.Add(state.Tile);
        }
        if (flow.IsDecided)
        {
            flow.Finish();
        }
        return reached;
    }

    /// <summary>
    /// Decides the cells on the ready stack and, through the tile, every cell that becomes ready as they do
    /// (Kahn's algorithm). Returns the neighbouring tiles (bit per slot) that the decided perimeter cells held up:
    /// the one each steps into, and if its direction was only just decided, every one it may step into.
    /// </summary>
    private int DecideReady(TileState state, TileFlow flow)
    {
        int t = geometry.Size;
        int[] portOfCell = geometry.PortOfCell;
        TileFlowInputs inputs = flow.Inputs!;
        byte[] pending = flow.Pending!;
        double[] inflow = flow.Inflow!, runoffInflow = flow.RunoffInflow!;
        double[]? mainDischarge = flow.MainDischarge, mainPhase = flow.MainPhase;
        sbyte[]? mainCode = flow.MainCode;
        sbyte[] directions = flow.Directions;
        float[] discharge = state.Discharge, riverFlow = state.RiverFlow;
        float[]? runoff = state.Runoff;
        bool[] final = state.IsFinal;
        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;
        int reached = 0;

        while (readyCount > 0)
        {
            int cell = ready[--readyCount];
            if (final[cell])
            {
                continue;                                   // queued twice (the cap), decided already
            }
            int port = portOfCell[cell];
            bool channel = inputs.Kind[cell] == CellKind.Channel;
            // A channel carries what its course was given; water stepping into it adds nothing
            double q = channel
                ? Math.Min(state.ChannelDischarge![cell], cap)
                : Math.Min(Math.Max(Known(flow, cell, port), lowerBound[cell]), cap);
            int direction = directions[cell];
            // The neighbours this cell held up: the one it steps into if its direction was known (they counted it
            // only there), else every one it may step into
            int heldUp = direction != D8.Undecided
                ? (D8.IsStep(direction) ? 1 << direction : 0)
                : inputs.Allowed[cell];
            double phase = mainPhase is null ? 0.0 : PhaseOf(state.Tile, flow, cell, port, q);
            if (direction == D8.Undecided)
            {
                direction = Choose(state.Tile, inputs, cell, q, phase);
                directions[cell] = (sbyte)direction;
            }
            double flowHere = channel
                ? state.ChannelFlow![cell]
                : (runoff is null ? 1.0 : runoff[cell]) + runoffInflow[cell] + (port >= 0 ? flow.CrossRunoff![port] : 0.0);
            discharge[cell] = (float)q;
            riverFlow[cell] = (float)flowHere;
            final[cell] = true;
            flow.Undecided--;

            if (port >= 0)
            {
                flow.PerimeterDischarge[port] = q;
                flow.PerimeterFlow[port] = flowHere;
                if (flow.PerimeterPhase is { } perimeterPhase)
                {
                    perimeterPhase[port] = phase;
                }
                reached |= SlotsReached(port, heldUp);
            }
            if (heldUp == 0)
            {
                continue;
            }
            // Every neighbour this cell held up waits on it no longer; the one it steps into gets its water
            int row = cell / t, column = cell % t;
            for (int d = 0; d < D8.NeighbourCount; d++)
            {
                if ((heldUp & (1 << d)) == 0)
                {
                    continue;
                }
                int r = row + rowStep[d], c = column + columnStep[d];
                if ((uint)r >= (uint)t || (uint)c >= (uint)t)
                {
                    continue;                               // across the seam: the neighbour gathers it
                }
                int next = r * t + c;
                pending[next]--;
                if (final[next])
                {
                    continue;
                }
                int nextPort = portOfCell[next];
                if (d == direction)
                {
                    inflow[next] += q;
                    runoffInflow[next] += flowHere;
                    // The main inflow: the most discharge, ties to the lowest code seen from the cell it enters
                    int code = D8.Opposite(d);
                    if (mainDischarge is not null
                        && (q > mainDischarge[next] || (q == mainDischarge[next] && code < mainCode![next])))
                    {
                        mainDischarge[next] = q;
                        mainPhase![next] = phase;
                        mainCode![next] = (sbyte)code;
                    }
                }
                if (IsDecidable(flow, next, nextPort))
                {
                    PushReady(next);
                }
            }
        }
        return reached;
    }

    /// <summary>The discharge of a cell's decided inflows: itself, its decided inflows inside the tile and across
    /// the seams (as last gathered), capped. Final once the cell is decidable.</summary>
    private double Known(TileFlow flow, int cell, int port) =>
        Math.Min(1.0 + flow.Inflow![cell] + (port >= 0 ? flow.CrossInflow![port] : 0.0), cap);

    /// <summary>Whether an undecided cell's discharge is final: it is a channel cell (given whole), no undecided
    /// cell steps into it or may (inside the tile, or across the seams), or what is known already reaches the
    /// cap.</summary>
    private bool IsDecidable(TileFlow flow, int cell, int port) =>
        flow.Inputs!.Kind[cell] == CellKind.Channel
        || (flow.Pending![cell] == 0 && (port < 0 || flow.EdgeWaits![port] == 0)) || Known(flow, cell, port) >= cap;

    /// <summary>The direction of a cell whose discharge <paramref name="discharge"/> is final, where it aims and
    /// its direction waits on that: swung by the sine of its <paramref name="phase"/> when rivers bend on their
    /// own; else the one worked out at the base wavelength, unless it drains enough for a longer one.</summary>
    /// <remarks>A cell decided at the discharge cap takes its phase from the inflows decided by then, which
    /// depends on the order tiles arrive in; so a river that bends on its own swings with the field laid over
    /// the world from there, at the wavelength for the cap, which depends on its position alone.</remarks>
    private int Choose(TileCoord tile, TileFlowInputs inputs, int cell, double discharge, double phase)
    {
        if (meander is { FollowsRiver: true } && inputs.Aims(cell))
        {
            int size = geometry.Size;
            long row = (long)tile.Row * size + cell / size, column = (long)tile.Column * size + cell % size;
            double dither = CellHash.UnitInterval(row, column, meander.Seed);
            if (discharge < cap)
            {
                return inputs.DirectionAt(cell, Math.Sin(phase), dither);
            }
            double atCap = meander.FieldAt(row, column, meander.WavelengthScale(discharge), inputs.Field![cell]);
            return inputs.DirectionInField(cell, atCap, dither);
        }
        double scale = meander?.WavelengthScale(discharge) ?? 1.0;
        if (!(scale > 1.0) || !inputs.Aims(cell))
        {
            return inputs.BaseDirection[cell];
        }
        int t = geometry.Size;
        long worldRow = (long)tile.Row * t + cell / t, worldColumn = (long)tile.Column * t + cell % t;
        double field = meander!.FieldAt(worldRow, worldColumn, scale, inputs.Field![cell]);
        return inputs.DirectionAt(cell, field, CellHash.UnitInterval(worldRow, worldColumn, meander.Seed));
    }

    /// <summary>
    /// The meander phase of a cell whose discharge <paramref name="discharge"/> is final, for rivers that bend on
    /// their own (<see cref="RiverPhase"/>): its main inflow's (inside the tile or across a seam, the most
    /// discharge, ties to the lowest code) advanced by the step from it over the wavelength here; a source's own.
    /// </summary>
    private double PhaseOf(TileCoord tile, TileFlow flow, int cell, int port, double discharge)
    {
        double bestDischarge = flow.MainDischarge![cell], bestPhase = flow.MainPhase![cell];
        int bestCode = flow.MainCode![cell];
        if (port >= 0 && flow.CrossMainDischarge![port] is var across and >= 0.0
            && (across > bestDischarge || (across == bestDischarge && flow.CrossMainCode![port] < bestCode)))
        {
            (bestDischarge, bestPhase, bestCode) = (across, flow.CrossMainPhase![port], flow.CrossMainCode![port]);
        }
        int size = geometry.Size;
        if (bestDischarge < 0.0)
        {
            long row = (long)tile.Row * size + cell / size, column = (long)tile.Column * size + cell % size;
            return RiverPhase.SourcePhase(row, column, meander!.Seed);
        }
        double step = D8.RowStep[bestCode] != 0 && D8.ColumnStep[bestCode] != 0 ? Math.Sqrt(2.0) : 1.0;
        return RiverPhase.Advance(bestPhase, step, meander!.WavelengthCells(discharge));
    }

    /// <summary>The neighbouring tiles (bit per slot) holding a cell that the perimeter cell
    /// <paramref name="port"/> steps into by one of <paramref name="steps"/> (bit per direction code).</summary>
    private int SlotsReached(int port, int steps)
    {
        int slots = 0;
        int[] linkStart = geometry.PortLinkStart, linkSlot = geometry.PortLinkSlot, linkCode = geometry.PortLinkCode;
        for (int k = linkStart[port]; k < linkStart[port + 1]; k++)
        {
            if ((steps & (1 << linkCode[k])) != 0)
            {
                slots |= 1 << linkSlot[k];
            }
        }
        return slots;
    }

    /// <summary>
    /// For each undecided perimeter cell beside a neighbour in <paramref name="dirty"/> (bit per slot), the
    /// discharge its neighbours across the seams send into it (<see cref="TileFlow.CrossInflow"/>) and the
    /// neighbouring tiles it still waits on (<see cref="TileFlow.EdgeWaits"/>): one that is missing; one not
    /// prepared, unless its cell is known to be lower (water never steps up); or one whose cell is undecided and
    /// steps into it, or may (its direction not known yet). A corner cell beside a dirty neighbour is gathered
    /// whole, from all its neighbours.
    /// </summary>
    private void GatherAcrossSeams(TileState state, TileFlow flow, int dirty)
    {
        for (int slot = 0; slot < D8.NeighbourCount; slot++)
        {
            neighbours[slot] = store.Get(state.Tile.Offset(D8.RowStep[slot], D8.ColumnStep[slot]));
        }
        for (int slot = 0; slot < D8.NeighbourCount; slot++)
        {
            if ((dirty & (1 << slot)) == 0)
            {
                continue;
            }
            foreach (int cell in geometry.EdgeCellsFacing(slot))
            {
                if (!state.IsFinal[cell])
                {
                    GatherPort(state, flow, cell, geometry.PortOfCell[cell]);
                }
            }
        }
        Array.Clear(neighbours);
    }

    /// <summary>Gathers one undecided perimeter cell from every tile across its seams (see
    /// <see cref="GatherAcrossSeams"/>; <see cref="neighbours"/> is filled).</summary>
    private void GatherPort(TileState state, TileFlow flow, int cell, int port)
    {
        int[] perimeter = geometry.Perimeter;
        int[] linkStart = geometry.PortLinkStart, linkSlot = geometry.PortLinkSlot;
        int[] linkPort = geometry.PortLinkPort, linkCode = geometry.PortLinkCode;
        double known = 0.0, partial = 0.0, runoff = 0.0;
        double mainDischarge = -1.0, mainPhase = 0.0;
        int mainCode = D8.NeighbourCount, waits = 0;
        for (int k = linkStart[port]; k < linkStart[port + 1]; k++)
        {
            int slot = linkSlot[k], theirPort = linkPort[k], theirCell = perimeter[theirPort];
            int inbound = D8.Opposite(linkCode[k]);         // their cell's step into ours
            TileState? neighbour = neighbours[slot];
            if (neighbour is null)
            {
                waits |= 1 << slot;
                continue;
            }
            if (neighbour.Flow is not { } theirs)
            {
                bool lower = neighbour.IsLevelFinal[theirCell] && neighbour.Level[theirCell] < state.Level[cell];
                waits |= lower ? 0 : 1 << slot;
                continue;
            }
            int direction = theirs.Directions[theirCell];
            if (direction == D8.Undecided)
            {
                waits |= (theirs.Inputs!.Allowed[theirCell] & (1 << inbound)) != 0 ? 1 << slot : 0;
            }
            else if (direction == inbound)
            {
                if (neighbour.IsFinal[theirCell])
                {
                    double q = theirs.PerimeterDischarge[theirPort];
                    known += q;
                    runoff += theirs.PerimeterFlow[theirPort];
                    int code = linkCode[k];                     // from our cell to theirs
                    if (theirs.PerimeterPhase is { } phases && (q > mainDischarge || (q == mainDischarge && code < mainCode)))
                    {
                        (mainDischarge, mainPhase, mainCode) = (q, phases[theirPort], code);
                    }
                }
                else
                {
                    partial += theirs.PerimeterDischarge[theirPort];
                    waits |= 1 << slot;
                }
            }
        }
        flow.CrossInflow![port] = known;
        flow.CrossPartial![port] = partial;
        flow.CrossRunoff![port] = runoff;
        if (flow.CrossMainDischarge is { } crossMain)
        {
            crossMain[port] = mainDischarge;
            flow.CrossMainPhase![port] = mainPhase;
            flow.CrossMainCode![port] = (sbyte)mainCode;
        }
        flow.EdgeWaits![port] = (byte)waits;
    }

    /// <summary>
    /// The bound pass: a lower bound on every undecided cell's discharge, from its decided inflows and the bounds
    /// of the undecided cells with a known direction into it, in downstream order (undecided cells whose direction
    /// is not known pass nothing on). Sets the cells' provisional discharge and the perimeter cells' bounds for
    /// the neighbours, adding to <paramref name="reached"/> the neighbours a changed bound flows into. Pushes the
    /// cells whose bound reaches the cap onto the ready stack, and returns whether there were any.
    /// </summary>
    private bool BoundUndecided(TileState state, TileFlow flow, ref int reached, ref bool changedAny)
    {
        int t = geometry.Size;
        int[] portOfCell = geometry.PortOfCell;
        sbyte[] directions = flow.Directions;
        bool[] final = state.IsFinal;
        float[] discharge = state.Discharge;
        double[] inflow = flow.Inflow!, crossInflow = flow.CrossInflow!, crossPartial = flow.CrossPartial!;

        // Each undecided cell's own part, and how many undecided cells step into it
        int cells = final.Length;
        for (int cell = 0; cell < cells; cell++)
        {
            if (final[cell])
            {
                continue;
            }
            int port = portOfCell[cell];
            lowerBound[cell] = 1.0 + inflow[cell] + (port >= 0 ? crossInflow[port] + crossPartial[port] : 0.0);
            boundWaits[cell] = 0;
        }
        for (int cell = 0; cell < cells; cell++)
        {
            if (!final[cell] && InTileTarget(cell, directions[cell], t) is var next and >= 0 && !final[next])
            {
                boundWaits[next]++;
            }
        }

        // Downstream order through the undecided cells (Kahn's algorithm)
        int head = 0, tail = 0;
        for (int cell = 0; cell < cells; cell++)
        {
            if (!final[cell] && boundWaits[cell] == 0)
            {
                boundOrder[tail++] = cell;
            }
        }
        bool capped = false;
        while (head < tail)
        {
            int cell = boundOrder[head++];
            double bound = lowerBound[cell];
            int next = InTileTarget(cell, directions[cell], t);
            if (next >= 0 && !final[next])
            {
                lowerBound[next] += bound;
                if (--boundWaits[next] == 0)
                {
                    boundOrder[tail++] = next;
                }
            }

            float provisional = (float)Math.Min(bound, cap);
            changedAny |= provisional != discharge[cell];
            discharge[cell] = provisional;
            int port = portOfCell[cell];
            if (port >= 0 && directions[cell] != D8.Undecided && flow.PerimeterDischarge[port] != bound)
            {
                flow.PerimeterDischarge[port] = bound;
                reached |= D8.IsStep(directions[cell]) ? SlotsReached(port, 1 << directions[cell]) : 0;
            }
            if (bound >= cap)
            {
                PushReady(cell);
                capped = true;
            }
        }
        return capped;
    }

    /// <summary>The cell of the tile a cell steps into by <paramref name="direction"/>, or −1 (no step, not
    /// known, or across the seam).</summary>
    private static int InTileTarget(int cell, int direction, int size)
    {
        if (!D8.IsStep(direction))
        {
            return -1;
        }
        int row = cell / size + D8.RowStep[direction], column = cell % size + D8.ColumnStep[direction];
        return (uint)row < (uint)size && (uint)column < (uint)size ? row * size + column : -1;
    }

    /// <summary>Pushes a cell onto the ready stack, growing it if needed.</summary>
    private void PushReady(int cell)
    {
        if (readyCount == ready.Length)
        {
            Array.Resize(ref ready, 2 * ready.Length);
        }
        ready[readyCount++] = cell;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Release
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Releases the chunks of <paramref name="state"/> every cell of which, and of the tile within the release
    /// margin around it, is decided.
    /// </summary>
    private void Release(TileState state, int step, List<ReleasedChunk> released)
    {
        if (state.IsFullyReleased)
        {
            return;
        }
        int t = geometry.Size, perSide = geometry.ChunksPerSide, chunk = geometry.ChunkSize;
        bool all = true;
        for (int ci = 0; ci < perSide; ci++)
        {
            for (int cj = 0; cj < perSide; cj++)
            {
                int index = ci * perSide + cj;
                if (state.ChunkReleaseStep[index] >= 0)
                {
                    continue;
                }
                int rowStart = Math.Max(0, ci * chunk - releaseMargin), rowEnd = Math.Min(t, (ci + 1) * chunk + releaseMargin);
                int columnStart = Math.Max(0, cj * chunk - releaseMargin), columnEnd = Math.Min(t, (cj + 1) * chunk + releaseMargin);
                if (!AllFinal(state.IsFinal, t, rowStart, rowEnd, columnStart, columnEnd))
                {
                    all = false;
                    continue;
                }
                state.ChunkReleaseStep[index] = step;
                released.Add(new ReleasedChunk(
                    new ChunkCoord(state.Tile.Row * perSide + ci, state.Tile.Column * perSide + cj), step));
            }
        }
        state.IsFullyReleased = all;
    }

    /// <summary>Whether every cell of the given rectangle of a tile is final.</summary>
    private static bool AllFinal(bool[] final, int tileSize, int rowStart, int rowEnd, int columnStart, int columnEnd)
    {
        for (int row = rowStart; row < rowEnd; row++)
        {
            if (Array.IndexOf(final, false, row * tileSize + columnStart, columnEnd - columnStart) >= 0)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Target sinuosity summed over a tile's land cells, and their count.</summary>
    /// <param name="Sum">The sum.</param>
    /// <param name="Cells">Land cells.</param>
    private readonly record struct LandSinuosity(double Sum, int Cells);

    /// <summary>Scratch for preparing one tile: 3 × 3-tile windows and the tile's headings.</summary>
    private sealed class Workspace
    {
        /// <summary>Meander crop, grown as needed.</summary>
        private double[] crop = Array.Empty<double>();

        /// <summary>Scratch for tiles of <paramref name="tileSize"/>.</summary>
        public Workspace(int tileSize)
        {
            int cells = 9 * tileSize * tileSize;
            Level = new float[cells];
            Across = new float[cells];
            Headings = new MeanderHeadings(tileSize);
        }

        /// <summary>Window of water levels.</summary>
        public float[] Level { get; }

        /// <summary>Window of distances across lakes.</summary>
        public float[] Across { get; }

        /// <summary>The tile's headings.</summary>
        public MeanderHeadings Headings { get; }

        /// <summary>Scratch of the meander field.</summary>
        public MeanderWorkspace Meander { get; } = new();

        /// <summary>The meander crop for a side of <paramref name="side"/> cells.</summary>
        public Span<double> CropFor(int side)
        {
            if (crop.Length < side * side)
            {
                crop = new double[side * side];
            }
            return crop.AsSpan(0, side * side);
        }
    }
}
