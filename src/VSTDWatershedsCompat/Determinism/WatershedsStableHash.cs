using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Core;

namespace VSTDWatershedsCompat.Determinism;

/// <summary>
/// Makes Algernon's Watersheds hash what it generates from the same way in every server process.
/// </summary>
/// <remarks>
/// <para>Watersheds 7.0.6 picks the columns its erosion slopes are sampled at
/// (<c>MultiResolutionSlopeCalculator.GeneratePseudoRandomSamplePositions</c>) with
/// <c>HashCode.Combine(worldSeed, chunkX, chunkZ, chunkSize)</c>. <see cref="HashCode"/> is seeded at random per
/// process, so each server start samples other columns; stored eroded heights move by a block, and the streams
/// routed over them move too. Chunks generated after a restart disagree with those before it.</para>
///
/// <para>A transpiler on each listed method (<see cref="Targets"/>) swaps those calls for
/// <see cref="StableHash.Combine(int, int, int, int)"/>, the same mix with a fixed seed. The columns stay
/// pseudo-random per chunk.</para>
///
/// <para>A listed method that no longer calls <see cref="HashCode.Combine{T1, T2}"/> is left alone. One that cannot be
/// found or patched is logged; the world then generates, but not reproducibly.</para>
///
/// <para>Watersheds' hash sets of coordinates also enumerate in a per-process order. Where that order reaches
/// generated data it is fixed separately (<see cref="WatershedsValidation"/>, <see cref="WatershedsStreamOrder"/>).</para>
/// </remarks>
public static class WatershedsStableHash
{
    /// <summary>Owns the patches, so <see cref="Uninstall"/> removes only these.</summary>
    private const string HarmonyId = WatershedsCompatModSystem.ModId + ".watersheds-stable-hash";

    /// <summary>
    /// The Watersheds methods whose <see cref="HashCode.Combine{T1, T2}"/> calls decide what it generates: the
    /// type's full name, the method's name, and what the hash decides, for the log.
    /// </summary>
    private static readonly (string Type, string Method, string Decides)[] Targets =
    {
        ("Watersheds.WorldGen.Terrain.MultiResolutionSlopeCalculator", "GeneratePseudoRandomSamplePositions",
         "where its erosion slopes are sampled"),
    };

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>
    /// Calls swapped by the transpiler during the <see cref="Harmony.Patch"/> in progress, which runs it
    /// synchronously on the installing thread.
    /// </summary>
    private static int _swapped;

    /// <summary>
    /// Patches every listed method when Watersheds is installed. Call before Watersheds generates anything:
    /// chunks it generates first keep the per-process hash.
    /// </summary>
    /// <param name="api">The game, for the mod list and the log.</param>
    public static void Install(ICoreAPI api)
    {
        Uninstall();
        if (!api.ModLoader.IsModEnabled(WatershedsCompatModSystem.WatershedsModId)) return;

        _harmony = new Harmony(HarmonyId);

        foreach ((string typeName, string methodName, string decides) in Targets)
        {
            try
            {
                MethodInfo method = AccessTools.TypeByName(typeName) is { } type
                    ? AccessTools.DeclaredMethod(type, methodName)
                    : null;
                if (method == null)
                {
                    api.Logger.Warning(
                        "[{0}] Algernon's Watersheds no longer has {1}.{2}, which hashes {3} differently in every " +
                        "server process; its streams may move between restarts. Update this mod.",
                        WatershedsCompatModSystem.ModId, typeName, methodName, decides);
                    continue;
                }

                _swapped = 0;
                _harmony.Patch(method, transpiler: new HarmonyMethod(typeof(WatershedsStableHash), nameof(UseStableHash)));
                if (_swapped == 0) _harmony.Unpatch(method, HarmonyPatchType.Transpiler, HarmonyId);
            }
            catch (Exception e)
            {
                api.Logger.Warning(
                    "[{0}] Could not make Algernon's Watersheds hash {1} the same in every server process ({2}); " +
                    "its streams may move between restarts.", WatershedsCompatModSystem.ModId, decides, e.Message);
            }
        }
    }

    /// <summary>Removes the patches. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
    }

    /// <summary>
    /// Transpiler: points every call to <see cref="HashCode"/>'s <c>Combine</c> over whole numbers at
    /// <see cref="StableHash"/>'s overload of the same arity, which takes the same arguments and returns the
    /// same type.
    /// </summary>
    /// <param name="instructions">The method's body.</param>
    private static IEnumerable<CodeInstruction> UseStableHash(IEnumerable<CodeInstruction> instructions)
    {
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.opcode == OpCodes.Call && instruction.operand is MethodInfo called
                && StableReplacement(called) is { } stable)
            {
                instruction.operand = stable;
                _swapped++;
            }
            yield return instruction;
        }
    }

    /// <summary>
    /// <see cref="StableHash"/>'s overload for <paramref name="called"/> when it is <see cref="HashCode"/>'s
    /// <c>Combine</c> over whole numbers, else null.
    /// </summary>
    /// <param name="called">A method the body calls.</param>
    private static MethodInfo StableReplacement(MethodInfo called)
    {
        if (called.DeclaringType != typeof(HashCode) || called.Name != nameof(HashCode.Combine) || !called.IsGenericMethod)
        {
            return null;
        }

        Type[] values = called.GetGenericArguments();
        return values.All(t => t == typeof(int)) ? typeof(StableHash).GetMethod(nameof(StableHash.Combine), values) : null;
    }
}
