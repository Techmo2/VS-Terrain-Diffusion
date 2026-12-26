using System;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Server;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Makes the terrain a map region's layers read before the game generates the region, so no thread waits for terrain
/// inside the locks other mods wrap map layers in.
///
/// <para><b>Why.</b> The game generates a map region by calling every map layer's <c>GenLayer</c>
/// (<c>ServerSystemSupplyChunks.CreateMapRegion</c>), and other mods wrap those calls in locks of their own: GhostChunks
/// takes a global turn around every layer, which its terrain sampler shares. This mod's layers read terrain tiles, and a
/// tile not made yet is waited for - inside that turn, which the sampler then waits for (GhostChunks gives up after 5 s
/// and carries on: "A map layer stayed busy for 5 s"). Asked for here, first, the region's tiles are made while the
/// thread holds nothing of anyone's; the layers then find them made and return at once.</para>
///
/// <para><b>How.</b> A prefix on <c>CreateMapRegion</c>, which the game calls only for a region it generates (not one it
/// loads), asks for every tile under the region and <see cref="PaddingBlocks"/> around it, together
/// (<see cref="TerrainDiffusionProvider.MakeTilesUnder"/>), on the calling thread's consumer. Regions are whole
/// multiples of the tile size, so any padding reaches the ring of tiles around the region, and this is exactly the set
/// the padded layers read: nothing is made that the region does not use. A layer reading wider still asks for the rest
/// itself, so the terrain never depends on this; nor inside a chunk peek, which reads only the few columns it
/// inspects.</para>
///
/// <para>Installed with the world's generator. If the method is missing or its shape has changed, it logs and the
/// layers ask for their tiles as they read them.</para>
/// </summary>
public static class MapRegionTiles
{
    /// <summary>
    /// The farthest this mod's map layers read beyond the region the game generates, in blocks: the ocean map's 5
    /// pixels of 32 blocks (the game's <c>GenMaps</c>), with a pixel to spare. The climate map reads 2 pixels of 32.
    /// </summary>
    internal const int PaddingBlocks = 192;

    /// <summary>Owns the patch, so <see cref="Uninstall"/> removes only it.</summary>
    private const string HarmonyId = DiffusionPaths.ModId + ".map-region-tiles";

    /// <summary>The game's chunk supply system, which generates map regions.</summary>
    private const string SupplyChunksTypeName = "Vintagestory.Server.ServerSystemSupplyChunks";

    /// <summary>Generates one map region: <c>(int regionX, int regionZ, ITreeAttribute chunkGenParams)</c>.</summary>
    private const string CreateRegionMethodName = "CreateMapRegion";

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>The world's terrain, while installed.</summary>
    private static TerrainDiffusionProvider _provider;

    /// <summary>Blocks per map region edge.</summary>
    private static int _regionSize;

    /// <summary>Patches the game's map region generation. Safe to call again, for the next world.</summary>
    /// <param name="api">The server: its log and its region size.</param>
    /// <param name="provider">The world's terrain.</param>
    public static void Install(ICoreServerAPI api, TerrainDiffusionProvider provider)
    {
        Uninstall();
        Type supplyChunks = AccessTools.TypeByName(SupplyChunksTypeName);
        MethodInfo createRegion = supplyChunks == null ? null : AccessTools.Method(supplyChunks, CreateRegionMethodName);
        ParameterInfo[] parameters = createRegion?.GetParameters();
        if (parameters == null || parameters.Length < 2 ||
            parameters[0].ParameterType != typeof(int) || parameters[1].ParameterType != typeof(int))
        {
            api.Logger.Warning("[{0}] Could not find the game's map region generation. Map layers ask for their " +
                               "terrain as they read it, inside any lock other mods hold around them.",
                               DiffusionPaths.ModId);
            return;
        }

        try
        {
            _provider = provider;
            _regionSize = api.WorldManager.RegionSize;
            _harmony = new Harmony(HarmonyId);
            _harmony.Patch(createRegion, prefix: new HarmonyMethod(typeof(MapRegionTiles), nameof(BeforeRegion)));
        }
        catch (Exception e)
        {
            Uninstall();
            api.Logger.Warning("[{0}] Could not patch the game's map region generation ({1}). Map layers ask for their " +
                               "terrain as they read it, inside any lock other mods hold around them.",
                               DiffusionPaths.ModId, e.Message);
        }
    }

    /// <summary>Removes the patch. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        _provider = null;
    }

    /// <summary>Makes the region's tiles before its layers run (see the class remarks).</summary>
    /// <param name="__0">The region's X, in regions: the method's first argument, taken by position.</param>
    /// <param name="__1">The region's Z, in regions.</param>
    // ReSharper disable InconsistentNaming
    private static void BeforeRegion(int __0, int __1)
    {
        int regionX = __0, regionZ = __1;
        TerrainDiffusionProvider provider = _provider;
        if (provider == null) return;

        long blockX = (long)regionX * _regionSize, blockZ = (long)regionZ * _regionSize;
        provider.MakeTilesUnder(checked((int)(blockX - PaddingBlocks)), checked((int)(blockZ - PaddingBlocks)),
                                _regionSize + 2 * PaddingBlocks, _regionSize + 2 * PaddingBlocks);
    }
    // ReSharper restore InconsistentNaming
}
