using System;
using System.Threading;
using VSTerrainDiffusion.WorldGen;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// Ground to route rivers over, before there are any: the routing surface, which is the coarse map
/// (<see cref="DiffusionWorld.Coarse"/>) roughened to 90 m cells, as rough as each 7.68 km cell says its
/// terrain is, so water gathers on it into branching networks the way it does on land of that kind. A mod
/// that works out where its rivers run - and draws them for the model (<see cref="IRiverInputSource"/>) -
/// routes them here, because the terrain itself waits for those rivers and cannot be routed over while it
/// does. Algernon's Watersheds routes its streams over this when it draws them. The model then makes the
/// valleys where the rivers were routed, so the finished terrain follows them, though not this surface:
/// it has the detail this does not.
///
/// <para>There is a rainfall to route by too (<see cref="RainfallAt"/>), for mods that size or place rivers
/// by rainfall: the model's, from the coarse map alone.</para>
///
/// <para>May be asked from anywhere, river drawing included: it never waits on the inference device or on
/// any river. Fixed for a world: the same place always gets the same answer, in any order, on any thread.
/// Put <see cref="TerrainDiffusion.RoutingIdentity"/> in your source's identity if your rivers follow the
/// surface or its rainfall.</para>
/// </summary>
public sealed class RoutingMap
{
    /// <summary>The world it belongs to.</summary>
    private readonly DiffusionWorld _world;

    /// <summary>A world's routing ground.</summary>
    /// <param name="world">The world.</param>
    internal RoutingMap(DiffusionWorld world)
    {
        _world = world;
    }

    /// <summary>What the routing surface and its rainfall are made by: <see cref="TerrainDiffusion.RoutingIdentity"/>.</summary>
    public string Identity => TerrainDiffusion.RoutingIdentity;

    /// <summary>
    /// The routing surface's elevation at a column, metres above sea level: blended between the centres of
    /// the 90 m cells around it, so a river's profile slopes rather than steps.
    /// </summary>
    /// <param name="blockX">The column's X.</param>
    /// <param name="blockZ">The column's Z.</param>
    /// <exception cref="TerrainQueryException">The model failed.</exception>
    public float ElevationAt(int blockX, int blockZ)
    {
        TerrainDiffusionProvider provider = _world.Admit(QueryNeeds.Nothing, "The routing surface");
        try
        {
            return provider.RoutingSurface.ElevationAt(blockX, blockZ);
        }
        catch (Exception e) when (DiffusionWorld.IsFailure(e))
        {
            throw _world.Failure($"The routing surface at ({blockX}, {blockZ})", e);
        }
    }

    /// <summary>
    /// The rainfall to route rivers by at a column, 0 to 1: the game's rainfall byte over 255, as
    /// <c>ClimateCondition.Rainfall</c> reads it, worked out from the coarse map alone, with the coarse map's
    /// temperature where the climate map has the finished ground's. The world's climate settings and latitude
    /// bands are in it; it never builds terrain. Precipitation is the climate map's; the byte differs from the
    /// map's only where the rainfall mapping weighs precipitation by temperature, as far as the finished
    /// ground stands above or below its coarse cell's mean elevation. Constant over each native pixel. For
    /// routing only: anything else should read the game's climate, which has the full terrain in it.
    /// </summary>
    /// <param name="blockX">The column's X.</param>
    /// <param name="blockZ">The column's Z.</param>
    /// <exception cref="TerrainQueryException">The model failed.</exception>
    public float RainfallAt(int blockX, int blockZ)
    {
        TerrainDiffusionProvider provider = _world.Admit(QueryNeeds.Nothing, "The routing rainfall");
        try
        {
            return provider.RoutingClimate.RainfallAt(blockX, blockZ) / 255f;
        }
        catch (Exception e) when (DiffusionWorld.IsFailure(e))
        {
            throw _world.Failure($"The routing rainfall at ({blockX}, {blockZ})", e);
        }
    }

    /// <summary>
    /// <see cref="ElevationAt"/> as a block height, by the world's height mapping: what the column's ground
    /// would be if the terrain were this surface. Only once the world is <see cref="DiffusionWorld.Ready"/>.
    /// </summary>
    /// <param name="blockX">The column's X.</param>
    /// <param name="blockZ">The column's Z.</param>
    /// <exception cref="InvalidOperationException">The world is not ready yet (<see cref="DiffusionWorld.Ready"/>).</exception>
    /// <exception cref="TerrainQueryException">The model failed.</exception>
    public int BlockYAt(int blockX, int blockZ)
    {
        _world.Admit(QueryNeeds.ReadyWorld, "The routing surface's block height");
        return _world.Grid.ElevationToBlockY(ElevationAt(blockX, blockZ));
    }

    /// <summary>
    /// The routing surface over an area, every <paramref name="step"/> blocks from its first column:
    /// row-major, rows along Z, ceil(<see cref="BlockArea.SizeZ"/> / step) of
    /// ceil(<see cref="BlockArea.SizeX"/> / step) values, metres.
    /// </summary>
    /// <param name="area">The columns; at most 4,096 a side.</param>
    /// <param name="step">Blocks between samples; at least 1.</param>
    /// <param name="cancellation">Stops the read between rows.</param>
    /// <exception cref="ArgumentOutOfRangeException">The area is empty or too large, or the step is below 1.</exception>
    /// <exception cref="TerrainQueryException">The model failed.</exception>
    public float[] ReadElevations(BlockArea area, int step = 1, CancellationToken cancellation = default)
    {
        const int maxSide = 4096;
        if (area.IsEmpty || area.SizeX > maxSide || area.SizeZ > maxSide)
            throw new ArgumentOutOfRangeException(nameof(area), $"the area must hold 1 to {maxSide} columns a side");
        ArgumentOutOfRangeException.ThrowIfLessThan(step, 1);

        int columns = (area.SizeX + step - 1) / step, rows = (area.SizeZ + step - 1) / step;
        var metres = new float[rows * columns];
        for (int r = 0; r < rows; r++)
        {
            cancellation.ThrowIfCancellationRequested();
            for (int c = 0; c < columns; c++) metres[r * columns + c] = ElevationAt(area.MinX + c * step, area.MinZ + r * step);
        }
        return metres;
    }
}
