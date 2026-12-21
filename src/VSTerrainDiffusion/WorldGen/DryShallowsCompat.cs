using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.ServerMods;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Stops vanilla's block layers filling dry-climate water in with land.
///
/// Before it lays soil, <c>GenBlockLayers.OnChunkColumnGeneration</c> takes every column whose
/// ground is below sea level and, where rain is under half, raises it by <c>(0.5 - rain) x 40</c>
/// blocks - up to 20 - in rock, replacing the water, with the heightmap moved up to match. Vanilla
/// uses it to keep shallow seas out of its deserts. On this mod's terrain it turned every shallow
/// sea along a dry coast, and every inland depression the model drew below sea level, into a flat
/// plain at the waterline: at 7.5 m per block, water up to 150 m deep. Found on a player's desert:
/// three blocks of salt water over rock after the terrain pass, gravel at the waterline after
/// block layers (execute order 0.4).
///
/// The 40 is replaced with <see cref="RaisePerRain"/>, which is 0 unless the world keeps vanilla's
/// fill (a world made before this, whose dry coasts already have it).
///
/// <para><b>Algernon's Watersheds</b> replaces vanilla's block layer pass with its own, which raises
/// the ground the same way, with the same expression, in <c>RaiseAridTerrainTowardSeaLevel</c>, so
/// that copy is patched too. Before it was, every dry coast of a Watersheds world had a band of rock
/// along the shore where the model had put sea, up to 20 blocks above the model's sea floor, much of it
/// left dry below sea level (found 2026-12-19, a desert coast: the sea floor a median 12 blocks above
/// the model's, a band 100 to 250 blocks wide with no water on it).</para>
/// </summary>
public static class DryShallowsCompat
{
    /// <summary>Owns the patch, so <see cref="Uninstall"/> removes only it.</summary>
    private const string HarmonyId = "vsterraindiffusion.dryshallows";

    /// <summary>Watersheds' copy of the raise, by type and method name.</summary>
    private const string WatershedsTypeName = "Watersheds.Patches.GenBlockLayersOnChunkColumnGenerationReplacementPatch";

    /// <summary>See <see cref="WatershedsTypeName"/>.</summary>
    private const string WatershedsMethodName = "RaiseAridTerrainTowardSeaLevel";

    /// <summary>Vanilla's raise, in blocks per unit of rain shortfall.</summary>
    private const float VanillaRaisePerRain = 40f;

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>Returned by <see cref="RaisePerRain"/>.</summary>
    private static float _raisePerRain = VanillaRaisePerRain;

    /// <summary>Blocks of raise per unit of rain shortfall: vanilla's 40, or 0.</summary>
    public static float RaisePerRain() => _raisePerRain;

    /// <summary>
    /// Patches vanilla's block layers, and Watersheds' copy of the raise when Watersheds is loaded, once, and
    /// sets the raise for this world.
    /// </summary>
    /// <param name="keepVanillaFill">
    /// True for a world made before the fix, which keeps vanilla's fill.
    /// </param>
    /// <param name="logger">The server log.</param>
    public static void Install(bool keepVanillaFill, ILogger logger)
    {
        _raisePerRain = keepVanillaFill ? VanillaRaisePerRain : 0f;
        if (_harmony != null) return;
        _harmony = new Harmony(HarmonyId);

        if (!TryPatch(AccessTools.Method(typeof(GenBlockLayers), "OnChunkColumnGeneration")))
        {
            logger.Warning("[{0}] Could not find vanilla's block layers; dry-climate shallows will be filled in as vanilla does.",
                DiffusionPaths.ModId);
        }

        Type watersheds = AccessTools.TypeByName(WatershedsTypeName);
        if (watersheds != null && !TryPatch(AccessTools.Method(watersheds, WatershedsMethodName)))
        {
            logger.Warning("[{0}] Could not find Watersheds' raise of dry-climate shallows; with Watersheds they will be " +
                           "filled in as vanilla does.", DiffusionPaths.ModId);
        }
    }

    /// <summary>
    /// Replaces the raise's 40 in <paramref name="target"/>; false when the method is missing or has no such 40.
    /// </summary>
    private static bool TryPatch(MethodInfo target)
    {
        if (target == null) return false;
        _found = false;
        _harmony.Patch(target, transpiler: new HarmonyMethod(typeof(DryShallowsCompat), nameof(Transpile)));
        if (_found) return true;
        _harmony.Unpatch(target, HarmonyPatchType.Transpiler, HarmonyId);
        return false;
    }

    /// <summary>Whether the last <see cref="Transpile"/> found the raise; read by <see cref="TryPatch"/>.</summary>
    private static bool _found;

    /// <summary>Removes the patch and restores vanilla's raise.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        _raisePerRain = VanillaRaisePerRain;
    }

    /// <summary>
    /// Replaces the 40 in <c>(0.5f - rainRel) * 40</c>: a <c>ldc.r4 40</c> directly followed by
    /// <c>mul</c>, with <c>ldc.r4 0.5</c> just before it. Anything else is left exactly as it was.
    /// </summary>
    private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        MethodInfo getter = AccessTools.Method(typeof(DryShallowsCompat), nameof(RaisePerRain));
        for (int i = 3; i + 1 < code.Count; i++)
        {
            if (code[i].opcode != OpCodes.Ldc_R4 || code[i].operand is not float f || f != VanillaRaisePerRain) continue;
            if (code[i + 1].opcode != OpCodes.Mul) continue;
            if (code[i - 3].opcode != OpCodes.Ldc_R4 || code[i - 3].operand is not float half || half != 0.5f) continue;
            code[i] = new CodeInstruction(OpCodes.Call, getter).MoveLabelsFrom(code[i]);
            _found = true;
            break;
        }
        return code;
    }
}
