using System;
using TerrainDiffusion.Water.Grid;
using TerrainDiffusion.Water.Routing;

namespace TerrainDiffusion.Water.World;

/// <summary>
/// One tile's flow: each cell's direction once known, and while some discharge is not final, what it waits on.
/// </summary>
/// <remarks>
/// <para>A cell is <i>decided</i> once its discharge is final (<see cref="TileState.IsFinal"/>): every neighbour
/// that may step into it has a known direction, and those that step into it are decided; or the discharge known
/// to reach it is already at the cap. Most directions do not depend on the discharge (the cell does not meander,
/// or the wavelength does not grow) and are known from the start, so a neighbour waits on such a cell only if
/// the cell steps into it. The direction of a cell that meanders at a wavelength growing with its discharge is
/// known only once the cell is decided, so every neighbour it may step into
/// (<see cref="TileFlowInputs.Allowed"/>) waits on it until then. A direction never changes once known.</para>
/// <para>Within the tile the waiting is counted (<see cref="Pending"/>) and the discharge passed on
/// (<see cref="Inflow"/>) as cells decide; across the seams both are gathered afresh at every sweep from the
/// neighbours' perimeter cells (<see cref="PerimeterDischarge"/>), so a forgotten neighbour is simply waited for
/// again, and nothing is ever counted twice. Once every cell is decided the working arrays are dropped.</para>
/// </remarks>
internal sealed class TileFlow
{
    /// <summary>A tile's flow with nothing decided, from its inputs: the directions that do not depend on
    /// discharge are known already.</summary>
    /// <param name="inputs">The tile's flow inputs.</param>
    /// <param name="geometry">Tile tables.</param>
    /// <param name="wavelengthGrows">Whether a meandering cell's direction depends on its discharge
    /// (<see cref="Meander.MeanderField.WavelengthGrows"/>).</param>
    /// <param name="followsRiver">Whether each river bends on its own
    /// (<see cref="Meander.MeanderField.FollowsRiver"/>): the main inflows and phases are then tracked.</param>
    public TileFlow(TileFlowInputs inputs, TileGeometry geometry, bool wavelengthGrows, bool followsRiver = false)
    {
        int size = geometry.Size, cells = geometry.CellCount;
        Directions = new sbyte[cells];
        Array.Fill(Directions, D8.Undecided);
        Inputs = inputs;
        Pending = new byte[cells];
        Inflow = new double[cells];
        EdgeWaits = new byte[geometry.PortCount];
        CrossInflow = new double[geometry.PortCount];
        CrossPartial = new double[geometry.PortCount];
        RunoffInflow = new double[cells];
        CrossRunoff = new double[geometry.PortCount];
        PerimeterFlow = new double[geometry.PortCount];
        if (followsRiver)
        {
            MainDischarge = new double[cells];
            MainPhase = new double[cells];
            MainCode = new sbyte[cells];
            Array.Fill(MainDischarge, -1.0);
            CrossMainDischarge = new double[geometry.PortCount];
            CrossMainPhase = new double[geometry.PortCount];
            CrossMainCode = new sbyte[geometry.PortCount];
            PerimeterPhase = new double[geometry.PortCount];
        }
        PerimeterDischarge = new double[geometry.PortCount];
        Undecided = cells;

        // Each cell waits on the neighbours inside the tile that step into it, or may while their direction is
        // not known
        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;
        for (int cell = 0; cell < cells; cell++)
        {
            int allowed = inputs.Allowed[cell];
            if (!(wavelengthGrows || followsRiver) || !inputs.Aims(cell))
            {
                sbyte direction = inputs.BaseDirection[cell];
                Directions[cell] = direction;
                allowed = D8.IsStep(direction) ? 1 << direction : 0;
            }
            if (allowed == 0)
            {
                continue;
            }
            int row = cell / size, column = cell % size;
            for (int d = 0; d < D8.NeighbourCount; d++)
            {
                if ((allowed & (1 << d)) == 0)
                {
                    continue;
                }
                int r = row + rowStep[d], c = column + columnStep[d];
                if ((uint)r < (uint)size && (uint)c < (uint)size)
                {
                    Pending[r * size + c]++;
                }
            }
        }
    }

    /// <summary>Per cell, its direction code (<see cref="D8"/>), or <see cref="D8.Undecided"/> while it depends on
    /// a discharge not final yet.</summary>
    public sbyte[] Directions { get; }

    /// <summary>Per perimeter cell (port order), its discharge (unrounded, so sums across seams stay exact beyond
    /// float precision): final once the cell is decided (<see cref="TileState.IsFinal"/>), before that the part
    /// known so far where its direction is known. Kept for the neighbours after
    /// <see cref="Finish"/>.</summary>
    public double[] PerimeterDischarge { get; }

    /// <summary>Per perimeter cell (port order), its final <see cref="TileState.RiverFlow"/> (unrounded); kept
    /// for the neighbours.</summary>
    public double[] PerimeterFlow { get; }

    /// <summary>Per perimeter cell (port order), its meander phase once decided, for a river that bends on its own;
    /// kept for the neighbours. Null otherwise.</summary>
    public double[]? PerimeterPhase { get; }

    /// <summary>Per cell, the runoff of the decided neighbours inside the tile that stepped into it; null once
    /// every cell is decided.</summary>
    public double[]? RunoffInflow { get; private set; }

    /// <summary>Per perimeter cell (port order), the runoff the decided cells across the seams send into it, as
    /// last gathered; null once every cell is decided.</summary>
    public double[]? CrossRunoff { get; private set; }

    /// <summary>Per cell, the discharge of its main inflow inside the tile so far (the decided one with the most,
    /// ties to the lowest direction code from the cell), −1 for none; with <see cref="MainPhase"/> and
    /// <see cref="MainCode"/>. Null unless rivers bend on their own, and once every cell is decided.</summary>
    public double[]? MainDischarge { get; private set; }

    /// <summary>See <see cref="MainDischarge"/>: that inflow's phase.</summary>
    public double[]? MainPhase { get; private set; }

    /// <summary>See <see cref="MainDischarge"/>: the direction code from the cell to that inflow.</summary>
    public sbyte[]? MainCode { get; private set; }

    /// <summary>Per perimeter cell (port order), the main inflow across the seams, as last gathered: its
    /// discharge (−1 for none), phase and code (from the cell), as <see cref="MainDischarge"/>.</summary>
    public double[]? CrossMainDischarge { get; private set; }

    /// <summary>See <see cref="CrossMainDischarge"/>.</summary>
    public double[]? CrossMainPhase { get; private set; }

    /// <summary>See <see cref="CrossMainDischarge"/>.</summary>
    public sbyte[]? CrossMainCode { get; private set; }

    /// <summary>The tile's flow inputs; null once every cell is decided.</summary>
    public TileFlowInputs? Inputs { get; private set; }

    /// <summary>Per cell, the undecided neighbours inside the tile that step into it, or may (their direction
    /// not known); null once every cell is decided.</summary>
    public byte[]? Pending { get; private set; }

    /// <summary>Per cell, the discharge of the decided neighbours inside the tile that stepped into it; null once
    /// every cell is decided.</summary>
    public double[]? Inflow { get; private set; }

    /// <summary>Per perimeter cell (port order), the neighbouring tiles (bit per slot) holding an undecided cell
    /// that steps into it or may, or not ready to say, at the last sweep; meaningful for undecided cells only; null once
    /// every cell is decided.</summary>
    public byte[]? EdgeWaits { get; private set; }

    /// <summary>Per perimeter cell (port order), the discharge the neighbours' decided cells across the seams
    /// send into it, as last gathered; meaningful for undecided cells only; null once every cell is
    /// decided.</summary>
    public double[]? CrossInflow { get; private set; }

    /// <summary>Per perimeter cell (port order), the discharge known so far of the undecided cells across the
    /// seams that step into it (a lower bound on what they will send), as last gathered; null once every cell is
    /// decided.</summary>
    public double[]? CrossPartial { get; private set; }

    /// <summary>Every neighbour slot (bit per slot): what <see cref="DirtySlots"/> holds when anything around
    /// may have changed.</summary>
    public const int AllSlots = (1 << D8.NeighbourCount) - 1;

    /// <summary>The neighbouring tiles (bit per slot) that may have changed what crosses the seams since the
    /// last sweep: the next sweep gathers the perimeter cells beside them afresh.</summary>
    public int DirtySlots { get; set; } = AllSlots;

    /// <summary>Cells not decided yet.</summary>
    public int Undecided { get; set; }

    /// <summary>Whether every cell is decided.</summary>
    public bool IsDecided => Undecided == 0;

    /// <summary>Whether a sweep has looked at every cell once (later sweeps start from the perimeter).</summary>
    public bool Started { get; set; }

    /// <summary>The demand search's memo: per cell, the neighbouring tiles it waits on through the cells inside
    /// the tile (bit per slot), valid where <see cref="WaitStamp"/> holds the search's stamp. Allocated by the
    /// search on first use.</summary>
    public byte[]? WaitMask { get; set; }

    /// <summary>The stamp each <see cref="WaitMask"/> entry was worked out under (the negated stamp while it is
    /// being worked out).</summary>
    public int[]? WaitStamp { get; set; }

    /// <summary>Approximate memory held, in bytes.</summary>
    public long ByteSize => Directions.Length + 8L * (PerimeterDischarge.Length + PerimeterFlow.Length)
                            + 8L * (PerimeterPhase?.Length ?? 0) + (Inputs?.ByteSize ?? 0)
                            + (Pending?.Length ?? 0) + 8L * (Inflow?.Length ?? 0) + 8L * (RunoffInflow?.Length ?? 0)
                            + 17L * (MainDischarge?.Length ?? 0) + 25L * (EdgeWaits?.Length ?? 0)
                            + 17L * (CrossMainDischarge?.Length ?? 0)
                            + 5L * (WaitMask?.Length ?? 0);

    /// <summary>Drops the working arrays once every cell is decided.</summary>
    public void Finish()
    {
        Inputs = null;
        Pending = null;
        Inflow = null;
        EdgeWaits = null;
        CrossInflow = null;
        CrossPartial = null;
        RunoffInflow = null;
        CrossRunoff = null;
        MainDischarge = null;
        MainPhase = null;
        MainCode = null;
        CrossMainDischarge = null;
        CrossMainPhase = null;
        CrossMainCode = null;
        WaitMask = null;
        WaitStamp = null;
    }
}
