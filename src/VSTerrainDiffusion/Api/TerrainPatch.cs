using System;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// A world's terrain over an area of columns, as <see cref="TerrainMap.Read"/> returned it. A snapshot,
/// safe to keep and to read from any thread. Values are row-major, rows along Z: column (x, z) at
/// (z - <see cref="BlockArea.MinZ"/>) * <see cref="BlockArea.SizeX"/> + (x - <see cref="BlockArea.MinX"/>).
/// </summary>
public sealed class TerrainPatch
{
    /// <summary>Each column's elevation, metres.</summary>
    private readonly float[] _elevations;

    /// <summary>Each column's top solid block.</summary>
    private readonly int[] _surfaceYs;

    /// <summary>A patch from its columns.</summary>
    /// <param name="area">The columns.</param>
    /// <param name="elevations">Their elevations, metres, row-major.</param>
    /// <param name="surfaceYs">Their top solid blocks, row-major.</param>
    internal TerrainPatch(BlockArea area, float[] elevations, int[] surfaceYs)
    {
        Area = area;
        _elevations = elevations;
        _surfaceYs = surfaceYs;
    }

    /// <summary>The columns it covers.</summary>
    public BlockArea Area { get; }

    /// <summary>Every column's elevation, metres above sea level (<see cref="TerrainColumn.ElevationMetres"/>), row-major.</summary>
    public ReadOnlySpan<float> Elevations => _elevations;

    /// <summary>Every column's top solid block (<see cref="TerrainColumn.SurfaceY"/>), row-major.</summary>
    public ReadOnlySpan<int> SurfaceYs => _surfaceYs;

    /// <summary>One column, which must be in the patch.</summary>
    /// <param name="blockX">The column's X.</param>
    /// <param name="blockZ">The column's Z.</param>
    public TerrainColumn this[int blockX, int blockZ]
    {
        get
        {
            int index = IndexOf(blockX, blockZ);
            return new TerrainColumn(_elevations[index], _surfaceYs[index]);
        }
    }

    /// <summary>Where a column's values are, which must be in the patch.</summary>
    private int IndexOf(int blockX, int blockZ)
    {
        if (!Area.Contains(blockX, blockZ))
            throw new ArgumentOutOfRangeException(nameof(blockX), $"({blockX}, {blockZ}) is outside the patch {Area}");
        return (blockZ - Area.MinZ) * Area.SizeX + (blockX - Area.MinX);
    }
}
