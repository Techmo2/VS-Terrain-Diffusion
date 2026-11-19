using System;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Keeps vanilla's water plants out of fast river water: reeds, pondweeds and other
/// <c>UnderWater</c> and <c>NearWater</c> patches grow in lakes, still water and the slow edges of a
/// river, thinning out raggedly as the current picks up (<see cref="WaterPlantEdge"/>), never in its fast
/// core.
/// </summary>
/// <remarks>
/// A prefix on vanilla's <c>BlockPatch.Generate</c> wraps the <c>intersectsWith</c> test the patch
/// already asks for every plant it places (vanilla uses it to keep patches off story locations), so a
/// plant whose column's surface water is river water too fast for it there is skipped.
/// The current is read off the river water block itself
/// (<see cref="RiverCurrentPalette"/>), so nothing but the placed blocks is needed.
/// </remarks>
public static class SlowWaterPlants
{
    /// <summary>Owns the patch, so <see cref="Uninstall"/> removes only it.</summary>
    private const string HarmonyId = "vsterraindiffusion.slowwaterplants";

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>Per block id, the current tier of river water (<see cref="RiverCurrentPalette.Tier"/>), 0 for
    /// every other block; null while not installed.</summary>
    private static byte[] _tiers;

    /// <summary>The world seed, for the ragged edge.</summary>
    private static long _seed;

    /// <summary>Patches vanilla's block patches, once per world.</summary>
    /// <param name="world">The world, after block types have loaded.</param>
    /// <param name="logger">The server log.</param>
    public static void Install(IWorldAccessor world, ILogger logger)
    {
        var tiers = new byte[world.Blocks.Count];
        for (int id = 0; id < tiers.Length; id++)
        {
            Block block = world.Blocks[id];
            if (block?.Code == null || block.Code.Domain != DiffusionPaths.ModId || !block.Code.Path.StartsWith("riverwater-")) continue;
            if (int.TryParse(block.Variant["speed"], out int tier)) tiers[id] = (byte)Math.Clamp(tier, 0, 255);
        }
        _tiers = tiers;
        _seed = world.Seed;

        if (_harmony != null) return;
        MethodInfo target = AccessTools.Method(typeof(BlockPatch), nameof(BlockPatch.Generate));
        if (target == null)
        {
            logger.Warning("[{0}] Could not find vanilla's block patches; water plants may grow in fast river water.",
                DiffusionPaths.ModId);
            return;
        }
        _harmony = new Harmony(HarmonyId);
        _harmony.Patch(target, prefix: new HarmonyMethod(typeof(SlowWaterPlants), nameof(Prefix)));
    }

    /// <summary>Removes the patch.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        _tiers = null;
    }

    /// <summary>Adds the fast-water test to a water plant patch's placement test.</summary>
    /// <param name="__instance">The patch.</param>
    /// <param name="blockAccessor">The world generation block accessor.</param>
    /// <param name="intersectsWith">Vanilla's test; replaced by one that also skips fast water.</param>
    private static void Prefix(BlockPatch __instance, IBlockAccessor blockAccessor, ref ActionBoolReturn<int, int> intersectsWith)
    {
        byte[] tiers = _tiers;
        if (tiers == null) return;
        if (__instance.Placement != EnumBlockPatchPlacement.UnderWater && __instance.Placement != EnumBlockPatchPlacement.NearWater) return;

        ActionBoolReturn<int, int> vanilla = intersectsWith;
        var pos = new BlockPos(0, 0, 0, 0);
        intersectsWith = (x, z) => (vanilla != null && vanilla(x, z)) || IsTooFast(blockAccessor, tiers, pos, x, z);
    }

    /// <summary>Whether the surface water of column (x, z) is river water too fast for a plant there
    /// (<see cref="WaterPlantEdge.TooFast"/>).</summary>
    private static bool IsTooFast(IBlockAccessor blocks, byte[] tiers, BlockPos pos, int x, int z)
    {
        pos.Set(x, blocks.GetRainMapHeightAt(x, z), z);
        int id = blocks.GetBlock(pos, BlockLayersAccess.Fluid)?.BlockId ?? 0;
        return (uint)id < (uint)tiers.Length && tiers[id] != 0 && WaterPlantEdge.TooFast(tiers[id], x, z, _seed);
    }
}
