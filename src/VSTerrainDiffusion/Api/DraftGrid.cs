using System;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Pipeline;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// Where a block column falls on the draft's latent pixels, and how a column's elevation is blended from the
/// four pixels around it: the one formula behind <see cref="RiverDraft"/> (a region and its margin, for routing)
/// and <see cref="DraftMap"/> (the whole world, for building), so the two give the same elevation, bit for bit,
/// at every column. Pixels are read from the draft's blocks (<see cref="WorldPipeline.DraftBlockPixels"/> latent
/// pixels square) through a block reader: one block in the common case, up to four where a column's pixels
/// straddle block edges.
/// </summary>
internal static class DraftGrid
{
    /// <summary>
    /// The draft pixel at or before a column's centre on each axis, and the column's fraction of the way from that
    /// pixel's centre to the next one's. Pixels are counted from the world's origin, with each pixel's centre at a
    /// whole number.
    /// </summary>
    /// <param name="settings">The world's grid.</param>
    /// <param name="latentCompression">Native pixels per latent pixel.</param>
    /// <param name="blockX">The column's X.</param>
    /// <param name="blockZ">The column's Z.</param>
    /// <returns>The pixel's row and column, and the fractions along X (<c>Fu</c>) and Z (<c>Fv</c>), 0 to 1.</returns>
    public static (int Row, int Column, float Fu, float Fv) Locate(DiffusionWorldSettings settings, int latentCompression,
                                                                   int blockX, int blockZ)
    {
        double pixelsPerBlock = 1.0 / (settings.Scale * (double)latentCompression);
        double u = (blockX + 0.5 - settings.OriginBlockX) * pixelsPerBlock - 0.5;
        double v = (blockZ + 0.5 - settings.OriginBlockZ) * pixelsPerBlock - 0.5;
        int column = (int)Math.Floor(u), row = (int)Math.Floor(v);
        return (row, column, (float)(u - column), (float)(v - row));
    }

    /// <summary>
    /// The draft's elevation at a column, metres: its four pixels (<see cref="Locate"/>), each read from its block,
    /// blended (<see cref="Blend"/>).
    /// </summary>
    /// <param name="settings">The world's grid.</param>
    /// <param name="latentCompression">Native pixels per latent pixel.</param>
    /// <param name="blockAt">Reads a draft block by its row and column (latent pixel over the block side).</param>
    /// <param name="blockX">The column's X.</param>
    /// <param name="blockZ">The column's Z.</param>
    public static float Sample(DiffusionWorldSettings settings, int latentCompression, Func<int, int, float[]> blockAt,
                               int blockX, int blockZ)
    {
        (int row, int column, float fu, float fv) = Locate(settings, latentCompression, blockX, blockZ);
        return Blend(Pixel(blockAt, row, column), Pixel(blockAt, row, column + 1),
                     Pixel(blockAt, row + 1, column), Pixel(blockAt, row + 1, column + 1), fu, fv);
    }

    /// <summary>One draft pixel's elevation, metres, read from its block.</summary>
    /// <param name="blockAt">Reads a draft block by its row and column.</param>
    /// <param name="row">The pixel's latent row.</param>
    /// <param name="column">The pixel's latent column.</param>
    public static float Pixel(Func<int, int, float[]> blockAt, int row, int column)
    {
        const int b = WorldPipeline.DraftBlockPixels;
        return blockAt(FloorDiv(row, b), FloorDiv(column, b))[FloorMod(row, b) * b + FloorMod(column, b)];
    }

    /// <summary>Bilinear blend of four pixels: across X on each row first, then across Z.</summary>
    /// <param name="topLeft">The pixel at (row, column).</param>
    /// <param name="topRight">(row, column + 1).</param>
    /// <param name="bottomLeft">(row + 1, column).</param>
    /// <param name="bottomRight">(row + 1, column + 1).</param>
    /// <param name="fu">The fraction along X.</param>
    /// <param name="fv">The fraction along Z.</param>
    public static float Blend(float topLeft, float topRight, float bottomLeft, float bottomRight, float fu, float fv)
    {
        float top = topLeft + fu * (topRight - topLeft);
        float bottom = bottomLeft + fu * (bottomRight - bottomLeft);
        return top + fv * (bottom - top);
    }
}
