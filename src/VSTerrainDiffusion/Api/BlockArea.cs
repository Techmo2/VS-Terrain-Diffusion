using System;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// A rectangle of block columns: X from <see cref="MinX"/> up to, not including, <see cref="MaxX"/>, and
/// likewise Z.
/// </summary>
/// <param name="MinX">First block X.</param>
/// <param name="MinZ">First block Z.</param>
/// <param name="MaxX">One past the last block X.</param>
/// <param name="MaxZ">One past the last block Z.</param>
public readonly record struct BlockArea(int MinX, int MinZ, int MaxX, int MaxZ)
{
    /// <summary>The square of columns within <paramref name="radius"/> blocks of a column, both ways along each axis.</summary>
    /// <param name="blockX">The centre column's X.</param>
    /// <param name="blockZ">The centre column's Z.</param>
    /// <param name="radius">Blocks either side; at least 0.</param>
    public static BlockArea Around(int blockX, int blockZ, int radius)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(radius);
        return new BlockArea(blockX - radius, blockZ - radius, blockX + radius + 1, blockZ + radius + 1);
    }

    /// <summary>Columns along X.</summary>
    public int SizeX => Math.Max(0, MaxX - MinX);

    /// <summary>Columns along Z.</summary>
    public int SizeZ => Math.Max(0, MaxZ - MinZ);

    /// <summary>Whether it holds no column.</summary>
    public bool IsEmpty => MaxX <= MinX || MaxZ <= MinZ;

    /// <summary>Whether it holds a column.</summary>
    /// <param name="blockX">The column's X.</param>
    /// <param name="blockZ">The column's Z.</param>
    public bool Contains(int blockX, int blockZ) => blockX >= MinX && blockX < MaxX && blockZ >= MinZ && blockZ < MaxZ;
}
