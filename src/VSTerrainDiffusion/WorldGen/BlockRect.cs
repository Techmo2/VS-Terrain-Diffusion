namespace VSTerrainDiffusion.WorldGen;

/// <summary>A rectangle of block columns, minimum inclusive and maximum exclusive.</summary>
/// <param name="MinX">First block X.</param>
/// <param name="MinZ">First block Z.</param>
/// <param name="MaxX">One past the last block X.</param>
/// <param name="MaxZ">One past the last block Z.</param>
public readonly record struct BlockRect(int MinX, int MinZ, int MaxX, int MaxZ);
