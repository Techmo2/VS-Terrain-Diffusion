using HarmonyLib;
using Vintagestory.API.Common;
using VSTerrainDiffusion.WorldGen;

namespace VSTDWatershedsCompat.Terrain;

/// <summary>
/// Stops Algernon's Watersheds filling the model's dry-climate shallows in with land, as the terrain mod stops
/// vanilla (<see cref="DryShallowsCompat"/>).
/// </summary>
/// <remarks>
/// Watersheds replaces vanilla's block layer pass and repeats its dry-climate raise of sub-sea ground
/// (<c>RaiseAridTerrainTowardSeaLevel</c>, same expression): up to 20 blocks of rock, partly dry below sea level,
/// where the model put sea. The raise follows the terrain mod's per-world setting
/// (<see cref="DryShallowsCompat.RaisePerRain"/>), vanilla's until set.
/// </remarks>
public static class WatershedsDryShallows
{
    /// <summary>Owns the patch, so <see cref="Uninstall"/> removes only it.</summary>
    private const string HarmonyId = WatershedsCompatModSystem.ModId + ".dry-shallows";

    /// <summary>Watersheds' copy of the raise, by type and method name.</summary>
    private const string TypeName = "Watersheds.Patches.GenBlockLayersOnChunkColumnGenerationReplacementPatch",
                         MethodName = "RaiseAridTerrainTowardSeaLevel";

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>Patches Watersheds' raise when Watersheds is installed.</summary>
    /// <param name="api">The game, for the mod list and the log.</param>
    public static void Install(ICoreAPI api)
    {
        Uninstall();
        if (!api.ModLoader.IsModEnabled(WatershedsCompatModSystem.WatershedsModId)) return;

        _harmony = new Harmony(HarmonyId);
        if (!DryShallowsCompat.TryPatchCopy(_harmony, AccessTools.TypeByName(TypeName) is { } type
                ? AccessTools.Method(type, MethodName)
                : null))
        {
            Uninstall();
            api.Logger.Warning("[{0}] Could not find Algernon's Watersheds' raise of dry-climate shallows; they will be " +
                               "filled in as vanilla does. Update this mod.", WatershedsCompatModSystem.ModId);
        }
    }

    /// <summary>Removes the patch. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
    }
}
