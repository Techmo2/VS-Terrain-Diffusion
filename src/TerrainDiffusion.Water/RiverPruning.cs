using System;

namespace TerrainDiffusion.Water;

/// <summary>
/// Which cells are drawn as rivers: long rivers with few branches, rather than every cell over one discharge
/// threshold (which shortens every river at its source as it thins the branches).
/// </summary>
/// <remarks>
/// <para>A river is traced up from where it is big: every cell carrying at least <see cref="RootDischarge"/> is
/// a river. Upstream of that, at every confluence the river carries on up its main stem, the inflow with the
/// most discharge, so it keeps its full length, up to where it thins below <see cref="HeadDischarge"/>. Each
/// smaller inflow, a tributary, is kept only if it brings at least <see cref="TributaryShare"/> of the
/// discharge below the confluence; a kept tributary is a river of its own from there, traced up and pruned the
/// same way. A pruned tributary is dropped whole, its own branches with it.</para>
/// <para>So <see cref="RootDischarge"/> says which rivers there are, <see cref="HeadDischarge"/> how far up they
/// reach, and <see cref="TributaryShare"/> how much they branch. It changes only the drawing: levels, directions
/// and discharge are the same.</para>
/// <para>A cell's verdict depends on the confluences below it, so it is final (decided) only once those are:
/// the cell's own discharge, and at each confluence down to where the river reaches
/// <see cref="RootDischarge"/>, the discharge below it and of its other inflows. A tributary too small for its
/// confluence is dropped as soon as the known part of the river it joins is big enough, so a decision waits on
/// a basin of at most about <c>RootDischarge / TributaryShare</c> cells below the cell.</para>
/// </remarks>
public sealed record RiverPruning
{
    /// <summary>Default <see cref="RootDischarge"/>: the lab's "trunks" threshold, 8% of 2¹⁹ cells.</summary>
    public const double DefaultRootDischarge = 41943.04;

    /// <summary>Default <see cref="HeadDischarge"/>: an eighth of the default root.</summary>
    public const double DefaultHeadDischarge = 5242.88;

    /// <summary>Default <see cref="TributaryShare"/>.</summary>
    public const double DefaultTributaryShare = 0.25;

    /// <summary>Discharge (cells) at and above which a cell is always a river: which rivers there are.</summary>
    public double RootDischarge { get; init; } = DefaultRootDischarge;

    /// <summary>Discharge (cells) below which no cell is a river: how far up the rivers reach (1 to
    /// <see cref="RootDischarge"/>).</summary>
    public double HeadDischarge { get; init; } = DefaultHeadDischarge;

    /// <summary>The least share (0 to 1) of the discharge below a confluence a tributary must bring to be kept:
    /// how much the rivers branch. 0 keeps every tributary down to <see cref="HeadDischarge"/>; 0.5 and above
    /// keeps only main stems below <see cref="RootDischarge"/>.</summary>
    public double TributaryShare { get; init; } = DefaultTributaryShare;

    /// <summary>Throws if a setting is out of range.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A setting is out of range.</exception>
    public void Validate()
    {
        if (!(RootDischarge >= 1.0) || !double.IsFinite(RootDischarge))
        {
            throw new ArgumentOutOfRangeException(nameof(RootDischarge), RootDischarge, "RootDischarge must be finite and at least 1.");
        }
        if (!(HeadDischarge >= 1.0) || !(HeadDischarge <= RootDischarge))
        {
            throw new ArgumentOutOfRangeException(nameof(HeadDischarge), HeadDischarge, "HeadDischarge must be 1 to RootDischarge.");
        }
        if (!(TributaryShare >= 0.0) || !(TributaryShare <= 1.0))
        {
            throw new ArgumentOutOfRangeException(nameof(TributaryShare), TributaryShare, "TributaryShare must be 0 to 1.");
        }
    }
}
