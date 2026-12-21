using System;
using System.Threading;
using System.Threading.Tasks;
using VSTerrainDiffusion.WorldGen;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// Where a world's sea is, by the coarse map (<see cref="DiffusionWorld.Coarse"/>): the coast its terrain is generated around,
/// to within a coarse cell, and the very coast Rivers routes its rivers from. May be asked from anywhere,
/// river drawing included: it never waits on the inference device or on any river.
///
/// <para>The coast is where the coarse elevation, blended between the cell centres around a column, falls
/// below sea level: smooth, at 7.68 km cells, and so up to a few hundred blocks from where the generated
/// terrain's own shore runs, which has the detail the coarse map does not. For the shore exactly as built,
/// read the terrain (<see cref="TerrainMap"/>) once you know where to look.</para>
/// </summary>
public sealed class SeaMap
{
    /// <summary>The farthest a <see cref="FindNearest"/> search looks, in coarse cells: about 980 km.</summary>
    public const int MaxSearchCells = 128;

    /// <summary>The world it belongs to.</summary>
    private readonly DiffusionWorld _world;

    /// <summary>A world's sea.</summary>
    /// <param name="world">The world.</param>
    internal SeaMap(DiffusionWorld world)
    {
        _world = world;
    }

    /// <summary>Whether a column is sea.</summary>
    /// <param name="blockX">The column's X.</param>
    /// <param name="blockZ">The column's Z.</param>
    /// <exception cref="TerrainQueryException">The model failed.</exception>
    public bool IsSea(int blockX, int blockZ)
    {
        TerrainDiffusionProvider provider = _world.Admit(QueryNeeds.Nothing, "Whether a column is sea");
        try
        {
            return provider.IsCoarseSea(blockX, blockZ);
        }
        catch (Exception e) when (DiffusionWorld.IsFailure(e))
        {
            throw _world.Failure($"Whether ({blockX}, {blockZ}) is sea", e);
        }
    }

    /// <summary>
    /// The nearest sea to a column, within <paramref name="maxDistance"/> blocks: the nearest cells of the
    /// coarse map that are sea, then the way to each, a block at a time near the shore, for the first
    /// column that is sea. The shore found is the nearest along the way to the nearest sea cells, which is
    /// within a cell or so of the nearest of all.
    /// </summary>
    /// <param name="blockX">The column's X.</param>
    /// <param name="blockZ">The column's Z.</param>
    /// <param name="maxDistance">How far to look, blocks; searches go no further than <see cref="MaxSearchCells"/> cells.</param>
    /// <param name="cancellation">Stops the search between rings of cells.</param>
    /// <returns>The sea, or null if there is none that near.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxDistance"/> is negative.</exception>
    /// <exception cref="TerrainQueryException">The model failed.</exception>
    public SeaPoint? FindNearest(int blockX, int blockZ, int maxDistance, CancellationToken cancellation = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxDistance);
        TerrainDiffusionProvider provider = _world.Admit(QueryNeeds.Nothing, "The nearest sea");
        try
        {
            return new SeaSearch(provider, _world.Grid, cancellation).Find(blockX, blockZ, maxDistance);
        }
        catch (Exception e) when (DiffusionWorld.IsFailure(e))
        {
            throw _world.Failure($"The nearest sea to ({blockX}, {blockZ})", e);
        }
    }

    /// <summary><see cref="FindNearest"/> on the thread pool, for callers that must not block.</summary>
    /// <param name="blockX">The column's X.</param>
    /// <param name="blockZ">The column's Z.</param>
    /// <param name="maxDistance">How far to look, blocks.</param>
    /// <param name="cancellation">Stops the search before it starts or between rings of cells.</param>
    public Task<SeaPoint?> FindNearestAsync(int blockX, int blockZ, int maxDistance, CancellationToken cancellation = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxDistance);
        return _world.AskAsync(QueryNeeds.Nothing, "The nearest sea",
            () => FindNearest(blockX, blockZ, maxDistance, cancellation), cancellation);
    }
}
