namespace VSTerrainDiffusion.Api;

/// <summary>
/// How much of a column's ground trees and shrubs would cover, from its climate alone
/// (<see cref="TerrainClimate.Cover"/>), on the scale the game reads its forest and shrub maps in: 0 to 1,
/// a map value over 255. Vanilla keeps a tree attempt with the square of the forest value, and its block
/// patches compare these values against their <c>minForest</c> to <c>maxShrub</c> windows.
/// </summary>
/// <param name="Forest">Tree cover, with the world's forest density setting applied.</param>
/// <param name="Shrub">Shrub cover, with the world's shrub density setting and the shrub map's gain applied.</param>
public readonly record struct VegetationCover(float Forest, float Shrub);
