using System;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.ServerMods;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.WorldGen;

namespace VSTDWatershedsCompat.Terrain;

/// <summary>
/// Has Algernon's Watersheds (7.0.6) drain its streams to the model's sea (<see cref="CoarseSeaOceanLayer"/>)
/// instead of the world's ocean map, in worlds that pin it (<see cref="DiffusionWorldSettings.ModelSea"/>) and in
/// every world whose streams are drawn into the model.
/// </summary>
/// <remarks>
/// <para><b>Where Watersheds reads the sea.</b> Every question it asks about the sea while it builds its
/// stream network goes through one getter, <c>WatershedsMod.OceanDepthGenerator</c>: whether a stream's
/// mouth drains to the sea (<c>MainStreamMap.CheckIfDrainsIntoTheOcean</c>, any pixel above 0 near it),
/// whether a massive chunk drains there (<c>MassiveSlopeSampleStage.IsDrainInOcean</c>), how oceanic a
/// point is (<c>Mapping.SampleOceanOpacity</c>, the open-sea test at 254), and the ocean maps its terrain
/// sampler reads. A postfix on that getter answers all of them with the model's sea.</para>
///
/// <para><b>Streams drawn into the model.</b> There the network is a river input: the terrain waits for it, so
/// nothing it reads may wait on the terrain or on anything a thread waiting for terrain holds. Watersheds' own
/// ocean layer is a vanilla map layer that other mods serialise behind their own locks (GhostChunks' layer turn,
/// taken by threads that then wait for terrain); the model's sea reads only the coarse map, on the calling
/// thread, so it is used whatever the pin says. Those worlds' streams are routed afresh anyway, over the routing
/// surface and by the coarse rainfall.</para>
///
/// <para><b>What it leaves alone.</b> The ocean map the game stores in each map region is made from
/// Watersheds' <c>oceanGen</c> field directly, as is the ocean map this mod conditions the coarse model on
/// (<see cref="OceanMapLandmask"/>), so neither changes. The coarse model is never asked about itself.</para>
/// </remarks>
internal static class WatershedsCoarseSea
{
    /// <summary>The Harmony instance id, kept apart from this mod's other patches.</summary>
    private const string HarmonyId = WatershedsCompatModSystem.ModId + ".watersheds-sea";

    /// <summary>The mod system that owns the getter.</summary>
    private const string ModTypeName = "Watersheds.WatershedsMod";

    /// <summary>The getter every sea question goes through.</summary>
    private const string GetterName = "OceanDepthGenerator";

    /// <summary>The patch, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>The sea handed to Watersheds, while installed.</summary>
    private static volatile MapLayerBase _sea;

    /// <summary>
    /// Hands Watersheds the model's sea. Must run before Watersheds builds any part of its network, whose
    /// region maps it keeps for the session. Does nothing without Watersheds; safe to call again, for the
    /// next world.
    /// </summary>
    /// <param name="api">The server, for Watersheds' presence and the log.</param>
    /// <param name="sea">The sea Watersheds drains to.</param>
    /// <returns>Whether Watersheds now drains to <paramref name="sea"/> (false without Watersheds).</returns>
    public static bool Install(ICoreAPI api, MapLayerBase sea)
    {
        Uninstall();
        if (!api.ModLoader.IsModEnabled(WatershedsCompatModSystem.WatershedsModId)) return false;

        MethodInfo getter = AccessTools.TypeByName(ModTypeName) is { } mod
            ? AccessTools.PropertyGetter(mod, GetterName)
            : null;
        if (getter == null || getter.ReturnType != typeof(MapLayerBase))
        {
            api.Logger.Warning("[{0}] Watersheds' sea has changed shape, so its streams drain to the world's ocean map, " +
                               "which the model's coast does not follow closely.", WatershedsCompatModSystem.ModId);
            return false;
        }

        try
        {
            _sea = sea;
            _harmony = new Harmony(HarmonyId);
            _harmony.Patch(getter, postfix: new HarmonyMethod(typeof(WatershedsCoarseSea), nameof(AfterOceanDepthGenerator)));
            api.Logger.Notification("[{0}] Watersheds' streams drain to the model's sea, the coast the terrain follows.",
                                    WatershedsCompatModSystem.ModId);
            return true;
        }
        catch (Exception e)
        {
            Uninstall();
            api.Logger.Warning("[{0}] Could not hand Watersheds the model's sea: {1}", WatershedsCompatModSystem.ModId, e.Message);
            return false;
        }
    }

    /// <summary>Removes the patch. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        _sea = null;
    }

    /// <summary>
    /// Runs after the getter: the model's sea in place of Watersheds' ocean layer, once Watersheds has one
    /// (before then it answers null, which its callers handle as "no sea yet").
    /// </summary>
    private static void AfterOceanDepthGenerator(ref MapLayerBase __result)
    {
        if (__result != null && _sea is { } sea) __result = sea;
    }
}
