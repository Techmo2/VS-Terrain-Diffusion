using System;
using System.Collections.Concurrent;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Datastructures;
using Vintagestory.ServerMods;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.WorldGen;

namespace VSTDWatershedsCompat.WorldClimate;

/// <summary>
/// The world's climate map of any map region, as the game's map region holds it, for Algernon's Watersheds (7.0.6)
/// to read where it has no map region at hand: its terrain sampler asks about ground nobody has generated.
/// </summary>
/// <remarks>
/// <para><b>What the game's map region holds.</b> Watersheds generates map regions itself
/// (<c>WatershedsGenMaps.OnMapRegionGen</c>): the world's climate layer over the region's 16 pixels and 2 of padding
/// either side, which in the terrain mod's worlds is <see cref="DiffusionClimateMapLayer"/>, then its forced climates
/// (story locations), lerped in with the landform padding. Watersheds registers the same forcing, with the same
/// padding, as its region cache's post-processor for climate maps.</para>
///
/// <para><b>What is reproduced.</b> Temperature and rainfall, the two bytes every Watersheds climate reader decodes:
/// the model's part of the terrain mod's layer (<see cref="DiffusionClimateMapLayer.ModelClimate"/>), from a private
/// instance over the same terrain and settings, then that post-processor. The low byte, vanilla's geologic activity,
/// is left 0: reading it would mean vanilla's own climate layer, which is locked by whoever calls it and serialised by
/// other mods. A private instance and <c>ModelClimate</c> keep the read off the world's layer and its
/// <c>GenLayer</c>, which GhostChunks wraps in a global turn, so a thread waiting here for terrain holds nothing.</para>
///
/// <para><b>Kept</b> per region, the least recently used dropped. A region computed inside a chunk peek is not kept:
/// the model's layers sample only the peek's ground there, and the rest of the region is 0 (<see cref="ChunkPeekScope"/>);
/// the peek's own columns read only what it covers.</para>
///
/// <para><b>Checked</b> against the game's own map wherever a chunk is generated (<see cref="Compare"/>): a region
/// whose temperature or rainfall differs is counted, and the first is described in the log.</para>
/// </remarks>
internal sealed class WorldClimateRegions
{
    /// <summary>Padding either side of a region's climate map, as the game's map region has it.</summary>
    public const int Padding = 2;

    /// <summary>The bytes reproduced: temperature (bits 16-23) and rainfall (8-15).</summary>
    public const int ClimateBytes = 0xFFFF00;

    /// <summary>Watersheds' region map cache, by full name: it holds the post-processors.</summary>
    private const string RegionCacheTypeName = RegionMapCalls.RegionCacheTypeName;

    /// <summary>The map type Watersheds registers its climate post-processor under.</summary>
    private const string ClimateMapType = "climate";

    /// <summary>Regions kept: under 2 KB each.</summary>
    private const int RegionsKept = 256;

    /// <summary>The model's temperature and rainfall over a block of map pixels: (x, z, width, height).</summary>
    public delegate int[] ClimateWindow(int xCoord, int zCoord, int sizeX, int sizeZ);

    /// <summary>The model's climate.</summary>
    private readonly ClimateWindow _model;

    /// <summary>Watersheds' post-processors by map type, looked up at each computation (registered at its start).</summary>
    private readonly ConcurrentDictionary<string, Action<IntDataMap2D, int, int>> _postProcessors;

    /// <summary>Map pixels along a region's side, padding excluded.</summary>
    private readonly int _pixels;

    /// <summary>The kept regions.</summary>
    private readonly RegionCache<IntDataMap2D> _regions;

    /// <summary>Regions compared with the game's map, so each is compared once.</summary>
    private readonly ConcurrentDictionary<(int X, int Z), bool> _compared = new();

    /// <summary>Regions found to differ from the game's map.</summary>
    private int _differing;

    /// <summary>A source of region climate maps.</summary>
    /// <param name="model">The model's temperature and rainfall over a block of map pixels.</param>
    /// <param name="postProcessors">Watersheds' post-processors by map type, or null for none.</param>
    /// <param name="regionSize">Blocks along a map region's side.</param>
    public WorldClimateRegions(ClimateWindow model, ConcurrentDictionary<string, Action<IntDataMap2D, int, int>> postProcessors,
                               int regionSize)
    {
        _model = model;
        _postProcessors = postProcessors;
        _pixels = regionSize / TerraGenConfig.climateMapScale;
        _regions = new RegionCache<IntDataMap2D>((regionZ, regionX) => Compute(regionX, regionZ), RegionsKept);
    }

    /// <summary>
    /// The source for a world: a private copy of the terrain mod's climate layer over its terrain, and Watersheds'
    /// post-processors.
    /// </summary>
    /// <param name="provider">The world's terrain.</param>
    /// <param name="settings">The world's settings.</param>
    /// <param name="regionSize">Blocks along a map region's side.</param>
    /// <param name="failure">Why there is none.</param>
    public static WorldClimateRegions For(TerrainDiffusionProvider provider, DiffusionWorldSettings settings, int regionSize,
                                          out string failure)
    {
        if (AccessTools.TypeByName(RegionCacheTypeName) is not { } cache
            || AccessTools.DeclaredField(cache, "postProcessors")?.GetValue(null) is not
                ConcurrentDictionary<string, Action<IntDataMap2D, int, int>> postProcessors)
        {
            failure = "its region cache no longer keeps its forced climates where this mod reads them";
            return null;
        }

        // The seed is unused: the layer reads the terrain, not noise.
        var layer = new DiffusionClimateMapLayer(0, baseline: null, provider, settings);
        failure = null;
        return new WorldClimateRegions(layer.ModelClimate, postProcessors, regionSize);
    }

    /// <summary>Regions found so far whose temperature or rainfall differs from the game's map.</summary>
    public int Differing => Volatile.Read(ref _differing);

    /// <summary>
    /// The region's climate map: <c>16 + 2 * 2</c> pixels square, padding 2, laid out as the game's map region's.
    /// Shared: read it, never write it.
    /// </summary>
    /// <param name="regionX">The region's X, in regions.</param>
    /// <param name="regionZ">The region's Z, in regions.</param>
    public IntDataMap2D Get(int regionX, int regionZ) =>
        ChunkPeekScope.Active ? Compute(regionX, regionZ) : _regions.Get(regionZ, regionX);

    /// <summary>
    /// Compares the region's map here with the game's map of it, once per region and never inside a chunk peek (the
    /// game's map there is the peek's): temperature and rainfall, every pixel.
    /// </summary>
    /// <param name="game">The game's climate map of the region.</param>
    /// <param name="regionX">The region's X, in regions.</param>
    /// <param name="regionZ">The region's Z, in regions.</param>
    /// <returns>The first difference, when this region is the first found to differ; null otherwise.</returns>
    public string Compare(IntDataMap2D game, int regionX, int regionZ)
    {
        if (ChunkPeekScope.Active || game?.Data == null || !_compared.TryAdd((regionX, regionZ), true)) return null;

        string difference = FirstDifference(Get(regionX, regionZ), game);
        if (difference == null) return null;
        return Interlocked.Increment(ref _differing) == 1 ? $"region {regionX}, {regionZ}: {difference}" : null;
    }

    /// <summary>
    /// Where two climate maps first differ in temperature or rainfall, or null when they agree: layout, then every
    /// pixel in the padded square.
    /// </summary>
    public static string FirstDifference(IntDataMap2D ours, IntDataMap2D game)
    {
        if (ours.Size != game.Size || ours.TopLeftPadding != game.TopLeftPadding
            || ours.BottomRightPadding != game.BottomRightPadding || ours.Data.Length != game.Data.Length)
        {
            return $"laid out {ours.Size}+{ours.TopLeftPadding}/{ours.BottomRightPadding}, " +
                   $"the game's {game.Size}+{game.TopLeftPadding}/{game.BottomRightPadding}";
        }

        for (int i = 0; i < ours.Data.Length; i++)
        {
            if (((ours.Data[i] ^ game.Data[i]) & ClimateBytes) == 0) continue;
            return $"pixel {i % ours.Size}, {i / ours.Size}: temperature {(ours.Data[i] >> 16) & 0xFF} rainfall " +
                   $"{(ours.Data[i] >> 8) & 0xFF}, the game's {(game.Data[i] >> 16) & 0xFF} and {(game.Data[i] >> 8) & 0xFF}";
        }
        return null;
    }

    /// <summary>One region's map, as <c>WatershedsGenMaps.OnMapRegionGen</c> builds the game's (see the remarks).</summary>
    private IntDataMap2D Compute(int regionX, int regionZ)
    {
        int size = _pixels + 2 * Padding;
        var map = new IntDataMap2D
        {
            Data = _model(regionX * _pixels - Padding, regionZ * _pixels - Padding, size, size),
            Size = size,
            TopLeftPadding = Padding,
            BottomRightPadding = Padding
        };
        if (_postProcessors != null && _postProcessors.TryGetValue(ClimateMapType, out Action<IntDataMap2D, int, int> force))
            force(map, regionX, regionZ);
        return map;
    }
}
