using System;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Api;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// sneeze's Rivers as a river input source: its river network, drawn for the model so the terrain has
/// valleys where Rivers' rivers run.
///
/// <para><b>Why the model has to be told.</b> Rivers routes its rivers from the coast inland by ocean
/// distance alone, never looking at the terrain, so the rivers go where the model has made no valley:
/// across hills and through mountains. Its channels are cut regardless (by <see cref="RiversCompat"/>, or
/// by Watersheds when that generates the world), which without this leaves trenches through ridges.
/// Drawn into the model, the terrain is made with the valleys already there.</para>
///
/// <para><b>What is drawn.</b> Every pixel whose centre column Rivers calls inside a channel
/// (<c>SampleRiver</c>'s distance to the river at most 0) is marked as river water, and the canvas
/// measures each river's width from the water's shape. Rivers' channels are 28 to 100 blocks wide by
/// default, 420 m to 1.5 km of the model's terrain at 15 m a block, so they reach the model as orders 9
/// and 10: its largest rivers. Their level is sea level, where Rivers keeps all its water, so the valleys
/// are brought down to the sea all the way inland. Where a channel runs on out over the coarse sea (its
/// mouth is moved out to open water), the drawing lowers it to the seabed (<see cref="SeabedLevels"/>), so
/// the model opens it into the sea rather than building land to hold it. Without Watersheds, Rivers' own valley curve
/// (<see cref="RiversCompat.ValleyHeight"/>) then trims the ground to meet the channel. With Watersheds,
/// the model's valley is all there is: Watersheds cuts the channel from just above sea level down,
/// between absolute heights (sea level + <c>heightBoost</c> ± the bank depth, which grows with the world's
/// height above the sea), and any ground standing higher is cut straight down to the water.</para>
///
/// <para><b>What is not said.</b> Rivers knows only its own big rivers, so its drawing covers a corridor
/// around them (<see cref="RiverCanvas.DefaultCorridorPixels"/>) and leaves the rest of the land to the
/// model, which makes the smaller valleys real terrain has.</para>
///
/// <para>Deterministic and safe from any thread: Rivers builds its network from the world seed and ocean
/// map behind a thread-safe cache. A chunk the network cannot answer for is left undrawn and logged, so
/// a failure is visible rather than silently different.</para>
/// </summary>
public sealed class RiversRiverSource : IRiverInputSource
{
    /// <summary>The id it registers under.</summary>
    public const string SourceId = "rivers";

    /// <summary>Blocks per chunk edge, the unit Rivers keeps its segments by.</summary>
    private const int ChunkBlocks = 32;

    /// <summary>Where Rivers keeps all its water: sea level, 0 m in the model's terms.</summary>
    private const float SeaLevelMetres = 0f;

    /// <summary>
    /// The version of how the network is drawn, part of <see cref="Identity"/>: bumped when the drawing
    /// changes, so stored tiles are regenerated.
    /// </summary>
    private const string DrawingVersion = "rivers1";

    /// <summary>The server log.</summary>
    private readonly ILogger _logger;

    /// <summary>The installed Rivers' version and config, captured when the world's sources were fixed.</summary>
    private readonly string _identity;

    /// <summary>1 once a chunk the network could not answer for has been logged.</summary>
    private int _unknownLogged;

    /// <summary>A source reading the network <see cref="RiversCompat"/> has resolved.</summary>
    /// <param name="api">The server.</param>
    public RiversRiverSource(ICoreAPI api)
    {
        _logger = api.Logger;
        // The config moves and widens rivers, so every setting is part of what is drawn.
        string config = RiversCompat.ConfigJson() ?? "";
        _identity = $"{DrawingVersion}:{RiversCompat.ModVersion(api)}:{StableHash(config):x16}";
    }

    /// <inheritdoc/>
    public string Id => SourceId;

    /// <inheritdoc/>
    public string Identity => _identity;

    /// <summary>
    /// Marks the water of every channel in the canvas, chunk by chunk, so each chunk's segments are found
    /// once. A chunk with no segments near it has no channel and is skipped whole.
    /// </summary>
    /// <param name="canvas">The area to draw.</param>
    public void Draw(RiverCanvas canvas)
    {
        if (!RiversCompat.CanSampleNetwork) return;

        int chunkX0 = FloorDiv(canvas.MinBlockX, ChunkBlocks), chunkX1 = FloorDiv(canvas.MaxBlockX - 1, ChunkBlocks);
        int chunkZ0 = FloorDiv(canvas.MinBlockZ, ChunkBlocks), chunkZ1 = FloorDiv(canvas.MaxBlockZ - 1, ChunkBlocks);

        for (int chunkZ = chunkZ0; chunkZ <= chunkZ1; chunkZ++)
        for (int chunkX = chunkX0; chunkX <= chunkX1; chunkX++)
        {
            object context = RiversCompat.ChunkContext(chunkX, chunkZ);
            if (context == null)
            {
                LogUnknown(chunkX, chunkZ);
                continue;
            }

            if (!RiversCompat.HasSegments(context)) continue;
            DrawChunk(canvas, context, chunkX, chunkZ);
        }
    }

    /// <summary>
    /// Marks the channel pixels whose centres fall in one chunk: the pixels from the one holding the
    /// chunk's first block to the one holding its last, less any whose centre lies in a neighbour (a
    /// pixel can straddle two chunks when the world's scale does not divide 32).
    /// </summary>
    private static void DrawChunk(RiverCanvas canvas, object context, int chunkX, int chunkZ)
    {
        int blockX0 = chunkX * ChunkBlocks, blockZ0 = chunkZ * ChunkBlocks;
        int column0 = Math.Max(0, (int)Math.Floor(canvas.ColumnAt(blockX0)));
        int column1 = Math.Min(canvas.Size - 1, (int)Math.Floor(canvas.ColumnAt(blockX0 + ChunkBlocks - 1)));
        int row0 = Math.Max(0, (int)Math.Floor(canvas.RowAt(blockZ0)));
        int row1 = Math.Min(canvas.Size - 1, (int)Math.Floor(canvas.RowAt(blockZ0 + ChunkBlocks - 1)));

        for (int row = row0; row <= row1; row++)
        {
            int blockZ = canvas.BlockZOf(row);
            if (blockZ < blockZ0 || blockZ >= blockZ0 + ChunkBlocks) continue;
            for (int column = column0; column <= column1; column++)
            {
                int blockX = canvas.BlockXOf(column);
                if (blockX < blockX0 || blockX >= blockX0 + ChunkBlocks) continue;

                RiversCompat.Sample? sample = RiversCompat.SampleAt(context, blockX, blockZ);
                if (sample is { Distance: <= 0.0 }) canvas.PaintWater(row, column, SeaLevelMetres);
            }
        }
    }

    /// <summary>Logs, once a session, that a chunk's part of the network could not be read.</summary>
    private void LogUnknown(int chunkX, int chunkZ)
    {
        if (System.Threading.Interlocked.Exchange(ref _unknownLogged, 1) != 0) return;
        _logger.Warning(
            "[{0}] Rivers' network could not be read at chunk {1}, {2}; the model is told nothing about rivers " +
            "there, so a river may run through terrain made without its valley. (Logged once.)",
            DiffusionPaths.ModId, chunkX, chunkZ);
    }

    /// <summary>Division rounding towards negative infinity.</summary>
    private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    /// <summary>
    /// A 64-bit FNV-1a hash of a string, the same in every process (unlike <see cref="string.GetHashCode()"/>),
    /// for putting a config in an identity without its full text.
    /// </summary>
    internal static ulong StableHash(string text)
    {
        ulong hash = 14695981039346656037UL;
        foreach (char c in text)
        {
            hash ^= c;
            hash *= 1099511628211UL;
        }
        return hash;
    }
}
