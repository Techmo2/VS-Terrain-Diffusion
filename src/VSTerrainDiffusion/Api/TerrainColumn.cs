namespace VSTerrainDiffusion.Api;

/// <summary>One column of a world's terrain (<see cref="TerrainMap"/>).</summary>
/// <param name="ElevationMetres">The model's elevation, metres above sea level; below 0 is sea floor.</param>
/// <param name="SurfaceY">
/// The top solid block the column is built to: the model's elevation by the world's height mapping, brought
/// down into Rivers' valleys and channels where Rivers runs, as chunk generation builds it. Left out are
/// the smoothing against chunks built before (only old worlds have those) and the stream beds Algernon's
/// Watersheds cuts, where it generates the world.
/// </param>
public readonly record struct TerrainColumn(float ElevationMetres, int SurfaceY);
