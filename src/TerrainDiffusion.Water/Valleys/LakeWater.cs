namespace TerrainDiffusion.Water.Valleys;

/// <summary>
/// Whether a cell holds water when a lake stands over it at a level: the rule that turns a fill's levels into water
/// (<see cref="SmallLakes"/> counts the columns of each body of water by it). Must depend on the level and height
/// alone, and never hold water at a level where it holds none at a higher one.
/// </summary>
/// <param name="level">The lake's level, metres.</param>
/// <param name="height">The cell's height, metres (below the level).</param>
/// <returns>Whether the cell holds water.</returns>
public delegate bool LakeWater(float level, float height);
