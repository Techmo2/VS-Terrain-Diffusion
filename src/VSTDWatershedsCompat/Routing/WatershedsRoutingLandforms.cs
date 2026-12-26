using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Server;
using Vintagestory.Server;
using Vintagestory.ServerMods;
using VSTerrainDiffusion.Core;

namespace VSTDWatershedsCompat.Routing;

/// <summary>
/// The landforms Algernon's Watersheds (7.0.6) weighs its routing erosion by while its streams are drawn into the
/// model: read from a private copy of its landform map (<see cref="VanillaLandformMap"/>) instead of from its region
/// maps, which other threads lock.
/// </summary>
/// <remarks>
/// <para><b>Where Watersheds reads landforms while routing.</b> Its slope stages erode the heights they route over
/// (<c>GenTerraSampler.ApplyErosionToHeights</c>), at each sample by the weight of the erodable landforms there
/// (<c>GetErodableLandformWeight</c>: Watersheds' sum over its smoothed landform map, from the chunk's terrain
/// context). The context (<c>GenTerraSampler.CreateContextForChunk</c>) builds every region map Watersheds' own
/// terrain reads (landforms, upheaval, ocean, coast, climate) through its shared region cache, under per-region
/// locks, by calling vanilla map layers that other mods serialise behind their own locks. On 2026-12-25 that was a
/// hang: a thread holding GhostChunks' layer turn waited for terrain, the terrain waited for these streams, and the
/// worker routing them held a landform region lock while it waited for the turn.</para>
///
/// <para><b>Replacement.</b> The context comes back empty: once this mod answers the sampler's heights
/// (<c>WatershedsCompat.BeforeSample</c>), the landform weight is the only thing read from it. The weight is answered
/// from the private landform map, region by region exactly as Watersheds lays out its own (region, padding, scale,
/// its post-processing of the landform map, which places the story structures' landforms, and the smoothing), and
/// indexed exactly as it indexes it, through its own sum. It never waits on anything but a region another thread is
/// computing here.</para>
///
/// <para><b>If the landform layer is not vanilla's</b> (another mod replaced it), there is no exact private copy, and
/// routing erodes nothing: deterministic, and owing nothing to another mod's lock. Said once, at world start. A copy
/// that disagrees with the layer it was copied from is said at world start too; the copy is still what routing
/// reads, so the network is the same in every run.</para>
/// </remarks>
internal static class WatershedsRoutingLandforms
{
    /// <summary>The Harmony instance id, kept apart from this mod's other patches.</summary>
    private const string HarmonyId = WatershedsCompatModSystem.ModId + ".watersheds-landforms";

    /// <summary>Watersheds' height sampler, by full name.</summary>
    private const string SamplerTypeName = "Watersheds.WorldGen.Terrain.GenTerraSampler";

    /// <summary>Watersheds' terrain helpers, by full name.</summary>
    private const string LibraryTypeName = "Watersheds.WorldGen.Terrain.TerrainGenerationLib";

    /// <summary>Watersheds' region map cache, by full name.</summary>
    private const string RegionCacheTypeName = "Watersheds.WorldGen.Mapping+ThreadSafeRegionCache";

    /// <summary>Watersheds' mod system, by full name.</summary>
    private const string ModTypeName = "Watersheds.WatershedsMod";

    /// <summary>The map type Watersheds keeps landform maps and their post-processing under.</summary>
    private const string LandformMapType = "landform";

    /// <summary>Blocks along a chunk's side.</summary>
    private const int ChunkBlocks = 32;

    /// <summary>One block, in chunks: Watersheds' <c>ChunkBlockDelta</c>.</summary>
    private const float BlockDelta = 1f / ChunkBlocks;

    /// <summary>Regions kept: about 100 KB each (a 40-pixel square map with its smoothing).</summary>
    private const int RegionsKept = 256;

    /// <summary>The patches, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>The kept regions, or null where routing erodes nothing (the layer is not vanilla's).</summary>
    private static RegionCache<LandformRegion> _regions;

    /// <summary>The private landform map the regions are computed from.</summary>
    private static VanillaLandformMap _map;

    /// <summary>Watersheds' post-processors, by map type: the landform one places forced landforms.</summary>
    private static ConcurrentDictionary<string, Action<IntDataMap2D, int, int>> _postProcessors;

    /// <summary>Watersheds' <c>TerrainGenerationLib.SumErodableLandformWeightsAt</c>.</summary>
    private static Func<LerpedWeightedIndex2DMap, float, float, float> _sumErodable;

    /// <summary>Blocks along a map region's side.</summary>
    private static int _regionSize;

    /// <summary>Chunks along a map region's side, as Watersheds' terrain counts them (<c>RegionSize / 32</c>).</summary>
    private static int _regionChunks;

    /// <summary>Chunks along a map region's side, as Watersheds' region cache counts them (the game's constant).</summary>
    private static int _cacheRegionChunks;

    /// <summary>What <c>/tdiff status</c> says.</summary>
    private static string _description;

    /// <summary>One region's smoothed landform map, as Watersheds' terrain context holds it.</summary>
    /// <param name="Map">The smoothed map.</param>
    /// <param name="ChunkPixels">Map pixels along a chunk's side: Watersheds' <c>ChunkPixelSize</c>.</param>
    private sealed record LandformRegion(LerpedWeightedIndex2DMap Map, float ChunkPixels);

    /// <summary>
    /// Has Watersheds' routing read landforms privately. Must run after Watersheds has built its map layers (its
    /// world generator starts before this mod's) and before it routes any chunk; safe to call again, for the next
    /// world.
    /// </summary>
    /// <param name="api">The server, for Watersheds' layers, the region size and the log.</param>
    /// <param name="failure">Why it could not be installed.</param>
    /// <returns>Whether it is installed.</returns>
    public static bool TryInstall(ICoreServerAPI api, out string failure)
    {
        Uninstall();

        Type sampler = AccessTools.TypeByName(SamplerTypeName);
        MethodInfo context = sampler == null ? null : AccessTools.DeclaredMethod(sampler, "CreateContextForChunk");
        MethodInfo weight = sampler == null ? null : AccessTools.DeclaredMethod(sampler, "GetErodableLandformWeight");
        MethodInfo sum = AccessTools.TypeByName(LibraryTypeName) is { } library
            ? AccessTools.DeclaredMethod(library, "SumErodableLandformWeightsAt",
                new[] { typeof(LerpedWeightedIndex2DMap), typeof(float), typeof(float) })
            : null;
        FieldInfo postProcessors = AccessTools.TypeByName(RegionCacheTypeName) is { } cache
            ? AccessTools.DeclaredField(cache, "postProcessors")
            : null;
        if (context == null || weight == null || sum == null || postProcessors == null
            || context.ReturnType.IsValueType == false || weight.ReturnType != typeof(float) || sum.ReturnType != typeof(float)
            || !TakesWorldColumn(weight)
            || postProcessors.GetValue(null) is not ConcurrentDictionary<string, Action<IntDataMap2D, int, int>> processors)
        {
            failure = "its sampler no longer weighs erosion by landform the way this mod replaces";
            return false;
        }

        _postProcessors = processors;
        _sumErodable = (Func<LerpedWeightedIndex2DMap, float, float, float>)sum.CreateDelegate(
            typeof(Func<LerpedWeightedIndex2DMap, float, float, float>));
        _regionSize = api.WorldManager.RegionSize;
        _regionChunks = _regionSize / ChunkBlocks;
        _cacheRegionChunks = MagicNum.ChunkRegionSizeInChunks;

        MapLayerBase layer = AccessTools.TypeByName(ModTypeName) is { } mod
            ? Traverse.Create(api.ModLoader.GetModSystem(mod.FullName)).Property("LandformsGenerator").GetValue() as MapLayerBase
            : null;
        _map = VanillaLandformMap.TryCopy(layer, out string notCopied);
        if (_map == null)
        {
            _regions = null;
            _description = "erodes nothing (" + notCopied + ")";
            api.Logger.Warning(
                "[{0}] Watersheds' streams drawn into the model are routed without its landform erosion: {1}, so it " +
                "has no private copy that no other thread locks.", WatershedsCompatModSystem.ModId, notCopied);
        }
        else
        {
            _regions = new RegionCache<LandformRegion>(ComputeRegion, RegionsKept);
            int windowSize = _regionSize / TerraGenConfig.landformMapScale + 2 * TerraGenConfig.landformMapPadding;
            string difference = _map.FirstDifference(layer, windowSize);
            _description = difference == null ? "private copy" : "private copy, differs from the layer";
            if (difference != null)
            {
                api.Logger.Warning(
                    "[{0}] The private copy of Watersheds' landform map differs from the map itself ({1}); another mod " +
                    "may change vanilla's landforms. Watersheds' streams drawn into the model are eroded by the copy, " +
                    "which is the same in every run.", WatershedsCompatModSystem.ModId, difference);
            }
        }

        try
        {
            _harmony = new Harmony(HarmonyId);
            _harmony.Patch(context, transpiler: new HarmonyMethod(typeof(WatershedsRoutingLandforms), nameof(EmptyContext)));
            _harmony.Patch(weight, prefix: new HarmonyMethod(typeof(WatershedsRoutingLandforms), nameof(BeforeErodableWeight)));
        }
        catch (Exception e)
        {
            Uninstall();
            failure = "its sampler could not be patched: " + e.Message;
            return false;
        }

        failure = null;
        return true;
    }

    /// <summary>Removes the patches. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        _regions = null;
        _map = null;
        _description = null;
    }

    /// <summary>How routing reads landforms, for <c>/tdiff status</c>; null when not installed.</summary>
    public static string Describe() => _description;

    /// <summary>
    /// Replaces <c>CreateContextForChunk</c>'s body with <c>return default;</c>: no region map is built, so nothing
    /// is locked or waited for. The empty context is never read (see the class remarks).
    /// </summary>
    private static IEnumerable<CodeInstruction> EmptyContext(IEnumerable<CodeInstruction> instructions, ILGenerator il,
                                                             MethodBase original)
    {
        Type context = ((MethodInfo)original).ReturnType;
        LocalBuilder empty = il.DeclareLocal(context);
        yield return new CodeInstruction(OpCodes.Ldloca, empty);
        yield return new CodeInstruction(OpCodes.Initobj, context);
        yield return new CodeInstruction(OpCodes.Ldloc, empty);
        yield return new CodeInstruction(OpCodes.Ret);
    }

    /// <summary>
    /// Replaces <c>GetErodableLandformWeight</c>: Watersheds' sum over the private smoothed landform map, at the
    /// position its terrain context would index. Watersheds' only call passes the chunk of
    /// (<paramref name="worldX"/>, <paramref name="worldZ"/>), which is worked out here as it works it out.
    /// </summary>
    private static bool BeforeErodableWeight(int worldX, int worldZ, ref float __result)
    {
        RegionCache<LandformRegion> regions = _regions;
        if (regions == null)
        {
            __result = 0f;
            return false;
        }

        // WorldMapCoordinate.ToSmallChunkCoordinate, then TerrainGenerationLib.CreateTerrainGenerationContext.
        int chunkX = worldX / ChunkBlocks, chunkZ = worldZ / ChunkBlocks;
        LandformRegion region = regions.Get(chunkZ / _cacheRegionChunks, chunkX / _cacheRegionChunks);
        float pixels = region.ChunkPixels;
        float startX = (float)(chunkX % _regionChunks) * pixels;
        float startZ = (float)(chunkZ % _regionChunks) * pixels;

        // GenTerraSampler.GetErodableLandformWeight, in its order of operations.
        float x = startX + (float)(worldX - chunkX * ChunkBlocks) * pixels * BlockDelta;
        float z = startZ + (float)(worldZ - chunkZ * ChunkBlocks) * pixels * BlockDelta;
        __result = _sumErodable(region.Map, x, z);
        return false;
    }

    /// <summary>
    /// One region's smoothed landform map, as Watersheds' region cache and terrain context build it
    /// (<c>Mapping.ThreadSafeRegionCache.GenerateNewMap</c>, <c>TerrainGenerationLib.GetOrLoadLerpedLandformMap</c>).
    /// </summary>
    /// <param name="regionZ">The region's Z, in regions.</param>
    /// <param name="regionX">The region's X, in regions.</param>
    private static LandformRegion ComputeRegion(int regionZ, int regionX)
    {
        int pixels = _regionSize / TerraGenConfig.landformMapScale;
        int padding = TerraGenConfig.landformMapPadding;
        var map = new IntDataMap2D
        {
            Data = _map.GenLayer(regionX * pixels - padding, regionZ * pixels - padding, pixels + 2 * padding, pixels + 2 * padding),
            Size = pixels + 2 * padding,
            TopLeftPadding = padding,
            BottomRightPadding = padding
        };
        if (_postProcessors.TryGetValue(LandformMapType, out Action<IntDataMap2D, int, int> postProcess))
            postProcess(map, regionX, regionZ);

        var smoothed = new LerpedWeightedIndex2DMap(map.Data, map.Size, TerraGenConfig.landFormSmoothingRadius,
                                                    map.TopLeftPadding, map.BottomRightPadding);
        // Integer division before the float, as Watersheds has it.
        return new LandformRegion(smoothed, map.InnerSize / _regionChunks);
    }

    /// <summary>Whether a method takes the world column first, as <c>(int worldX, int worldZ, ...)</c>.</summary>
    private static bool TakesWorldColumn(MethodInfo method)
    {
        ParameterInfo[] parameters = method.GetParameters();
        return parameters.Length >= 2
               && parameters[0].ParameterType == typeof(int) && parameters[0].Name == "worldX"
               && parameters[1].ParameterType == typeof(int) && parameters[1].Name == "worldZ";
    }
}
