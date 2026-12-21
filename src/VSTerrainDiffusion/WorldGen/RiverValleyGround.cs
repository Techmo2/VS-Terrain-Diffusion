using System;
using System.Threading;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Brings the heights lakes are worked out on down to the ground Rivers' valleys leave, so a lake
/// never stands higher than the valley around it allows.
/// </summary>
/// <remarks>
/// <see cref="GenDiffusionTerra"/> lowers the model's ground within a valley's width of every river
/// (<see cref="TerrainDiffusionProvider.BuiltSurfaceY(double, int, int, RiversCompat.Sample?)"/>). Lakes
/// worked out on the model's own heights keep the level of a rim that is no longer there, and float.
/// Here every lowered column is given the lowest elevation of its new block, and a channel bed at or
/// below the waterline is given 0 m, which the water library takes for sea. Lakes then drain into
/// Rivers' channels as they would into the sea.
///
/// Columns are only ever lowered, and only where generation lowers them, so a lowered column still
/// maps back to the block it is built at: <c>ElevationToBlockY(height) == BuiltSurfaceY</c>.
///
/// This is what keeps lakes off Rivers' rivers, so a chunk the network cannot answer for is not taken
/// to have none: its every column is given 0 m too. No lake can then cover it, and lakes beside it drain
/// into it, as they would into a river that might be there. That loses at most the lakes of such
/// chunks, which should be none; the first is logged.
/// </remarks>
public sealed class RiverValleyGround
{
    /// <summary>Blocks per chunk edge.</summary>
    private const int ChunkBlocks = 32;

    /// <summary>Elevation that marks a cell as sea in the water library.</summary>
    private const float SeaMeters = 0f;

    /// <summary>The world's terrain, for the built ground rule.</summary>
    private readonly TerrainDiffusionProvider _provider;

    /// <summary>The world's height mapping, for each column's ground before it is cut to a whole block.</summary>
    private readonly DiffusionWorldSettings _settings;

    /// <summary>The topmost block the sea fills; ground at or below it is under water.</summary>
    private readonly int _waterSurfaceY;

    /// <summary>
    /// Per block Y, the lowest elevation in metres that maps to it; NaN where no elevation does.
    /// </summary>
    private readonly float[] _lowestMeters;

    /// <summary>The server log, for the first chunk the network cannot answer for.</summary>
    private readonly ILogger _logger;

    /// <summary>1 once a chunk the network could not answer for has been logged.</summary>
    private int _unknownLogged;

    /// <summary>Builds the block-to-metre table for the world's height mapping.</summary>
    /// <param name="provider">The world's terrain.</param>
    /// <param name="settings">The world's settings, with the height mapping final.</param>
    /// <param name="logger">The server log.</param>
    /// <exception cref="InvalidOperationException">If the height mapping does not rise with elevation.</exception>
    public RiverValleyGround(TerrainDiffusionProvider provider, DiffusionWorldSettings settings, ILogger logger)
    {
        _provider = provider;
        _settings = settings;
        _logger = logger;
        _waterSurfaceY = settings.WaterSurfaceY;
        _lowestMeters = new float[settings.MapSizeY];
        Array.Fill(_lowestMeters, float.NaN);

        for (int y = _waterSurfaceY + 1; y < settings.MapSizeY; y++)
            _lowestMeters[y] = LowestMetersFor(settings, y);
    }

    /// <summary>
    /// Lowers a square of heights to the ground Rivers' valleys leave, chunk by chunk. Chunks with no
    /// river near them are left as they are without sampling a column; chunks the network cannot answer
    /// for are made sea throughout (see the remarks).
    /// </summary>
    /// <param name="blockX0">Block X of the square's corner; a multiple of 32.</param>
    /// <param name="blockZ0">Block Z of the square's corner; a multiple of 32.</param>
    /// <param name="size">Edge of the square in blocks; a multiple of 32.</param>
    /// <param name="heights">
    /// The model's elevation in metres per column, row-major (the tiles' <see cref="TerrainTile.ElevationMeters"/>);
    /// lowered in place.
    /// </param>
    public void Lower(int blockX0, int blockZ0, int size, float[] heights)
    {
        var samples = new RiversCompat.Sample[ChunkBlocks * ChunkBlocks];
        int chunks = size / ChunkBlocks;

        for (int cz = 0; cz < chunks; cz++)
        for (int cx = 0; cx < chunks; cx++)
        {
            int chunkX = (blockX0 >> 5) + cx, chunkZ = (blockZ0 >> 5) + cz;
            RiversCompat.ChunkRivers answer = RiversCompat.SampleChunk(chunkX, chunkZ, samples);
            if (answer == RiversCompat.ChunkRivers.None) continue;
            if (answer == RiversCompat.ChunkRivers.Unknown)
            {
                MakeSea(cx, cz, size, heights);
                LogUnknown(chunkX, chunkZ);
                continue;
            }

            for (int lz = 0; lz < ChunkBlocks; lz++)
            for (int lx = 0; lx < ChunkBlocks; lx++)
            {
                int x = cx * ChunkBlocks + lx, z = cz * ChunkBlocks + lz;
                int cell = z * size + x;
                // The ground before it is cut to a whole block, which Rivers' valley lowers; its floor is the
                // tile's surface block
                double ground = _settings.ElevationToBlockYExact(heights[cell]);
                int model = (int)Math.Floor(ground);
                int built = _provider.BuiltSurfaceY(ground, blockX0 + x, blockZ0 + z, samples[lz * ChunkBlocks + lx]);
                if (built >= model) continue;

                float meters = built <= _waterSurfaceY ? SeaMeters : _lowestMeters[built];
                if (!float.IsNaN(meters)) heights[cell] = Math.Min(heights[cell], meters);
            }
        }
    }

    /// <summary>Gives every column of one chunk of the square 0 m, which the water library takes for sea.</summary>
    /// <param name="cx">The chunk's column within the square, in chunks.</param>
    /// <param name="cz">The chunk's row within the square, in chunks.</param>
    /// <param name="size">Edge of the square in blocks.</param>
    /// <param name="heights">The square's heights; changed in place.</param>
    private static void MakeSea(int cx, int cz, int size, float[] heights)
    {
        for (int lz = 0; lz < ChunkBlocks; lz++)
            Array.Fill(heights, SeaMeters, (cz * ChunkBlocks + lz) * size + cx * ChunkBlocks, ChunkBlocks);
    }

    /// <summary>Logs the first chunk the network could not answer for.</summary>
    /// <param name="chunkX">The chunk's X, in chunks.</param>
    /// <param name="chunkZ">The chunk's Z, in chunks.</param>
    private void LogUnknown(int chunkX, int chunkZ)
    {
        if (Interlocked.Exchange(ref _unknownLogged, 1) != 0) return;
        _logger.Warning("[{0}] Rivers could not say where its rivers run around chunk ({1}, {2}), so no lake is " +
            "placed there; further such chunks are not logged.", DiffusionPaths.ModId, chunkX, chunkZ);
    }

    /// <summary>
    /// The lowest elevation that <see cref="DiffusionWorldSettings.ElevationToBlockY"/> maps to block
    /// <paramref name="y"/>, by bisection between neighbouring floats; NaN if none maps there.
    /// </summary>
    /// <param name="settings">The world's settings.</param>
    /// <param name="y">A block above the waterline.</param>
    /// <returns>The elevation in metres, or NaN.</returns>
    /// <exception cref="InvalidOperationException">If the mapping is found to fall rather than rise around the result.</exception>
    private static float LowestMetersFor(DiffusionWorldSettings settings, int y)
    {
        // Grow the upper bound until it reaches the block; past a billion metres the block is above the bend's limit.
        // Land starts just above 0 m: the library takes 0 m itself for sea.
        float landStart = MathF.BitIncrement(0f);
        if (settings.ElevationToBlockY(landStart) >= y) return settings.ElevationToBlockY(landStart) == y ? landStart : float.NaN;

        float low = landStart, high = 1f;
        while (settings.ElevationToBlockY(high) < y)
        {
            low = high;
            high *= 2f;
            if (high > 1e9f) return float.NaN;
        }

        // Invariant: low maps below y, high maps to y or above.
        while (MathF.BitIncrement(low) < high)
        {
            float middle = low + (high - low) * 0.5f;
            if (middle <= low || middle >= high) middle = MathF.BitIncrement(low);
            if (settings.ElevationToBlockY(middle) < y) low = middle;
            else high = middle;
        }

        int mapped = settings.ElevationToBlockY(high);
        if (mapped < y || settings.ElevationToBlockY(low) >= y)
        {
            throw new InvalidOperationException(
                $"The height mapping does not rise with elevation at block {y}, so lakes cannot follow Rivers' valleys.");
        }
        return mapped == y ? high : float.NaN;
    }
}
