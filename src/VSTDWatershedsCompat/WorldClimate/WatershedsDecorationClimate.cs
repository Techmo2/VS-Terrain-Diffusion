using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Server;

namespace VSTDWatershedsCompat.WorldClimate;

/// <summary>
/// The climate Algernon's Watersheds (7.0.6) decorates its streams by: the game's climate map, which the terrain mod
/// fills from the model, instead of vanilla's climate noise.
/// </summary>
/// <remarks>
/// <para><b>What Watersheds read.</b> Three chunk column passes choose blocks by temperature and rainfall:
/// <c>GenStreamBedDecoration</c> (stones and plants on stream beds), <c>GenStreamBankDecoration</c> (bank vegetation
/// and debris) and <c>GenStreamCleanupAndBedLayer</c> (the bed's layer blocks). Each built its region's climate map
/// through Watersheds' region cache (<c>Mapping.ThreadSafeRegionCache.GetRegionMap(..., "climate")</c>), which
/// generates that map type with a per-thread copy of vanilla's climate noise whatever layer it is handed. In the
/// terrain mod's worlds the streams were decorated for a climate the land around them does not have.</para>
///
/// <para><b>Replacement.</b> Each pass reads the chunk's own region climate map (<c>IMapRegion.ClimateMap</c>): the
/// map every vanilla decoration pass reads, generated with the region before any of its columns, and filled from the
/// model (<c>DiffusionClimateMapLayer</c>) or, with the model's climate switched off, from vanilla's. Watersheds
/// indexes it only through <c>InnerSize</c> and the unpadded reads, whose positions do not depend on the padding, so
/// every column reads the pixels at the same place in the world as before. Temperature and rainfall are decoded by
/// vanilla's <c>Climate</c> conversions, which the terrain mod sets to the model's lapse rate (<c>ClimateScale</c>):
/// each decoration reads the model's climate at its own height, as vanilla's decorations do.</para>
///
/// <para>The map region exists before its columns are generated, so nothing is computed, locked or waited for; the
/// passes no longer touch Watersheds' region locks at all.</para>
///
/// <para><b>If a pass no longer reads its climate where this mod expects</b>, none of the three is patched, so they
/// keep one climate between them, and the world start says so.</para>
/// </remarks>
internal static class WatershedsDecorationClimate
{
    /// <summary>The Harmony instance id, kept apart from this mod's other patches.</summary>
    private const string HarmonyId = WatershedsCompatModSystem.ModId + ".watersheds-decoration-climate";

    /// <summary>
    /// The passes, and the method of each that reads the climate. Each is an instance method taking the chunk
    /// column's request first, so the request is argument 1.
    /// </summary>
    private static readonly (string Type, string Method)[] Readers =
    {
        ("Watersheds.WorldGen.DecorationPlacement.GenStreamBedDecoration", "OnChunkColumnGen"),
        ("Watersheds.WorldGen.DecorationPlacement.GenStreamBankDecoration", "OnChunkColumnGen"),
        ("Watersheds.WorldGen.DecorationPlacement.GenStreamCleanupAndBedLayer", "PlaceStreamBedForColumn")
    };

    /// <summary>What replaces each read.</summary>
    private static readonly MethodInfo GameClimateMethod =
        AccessTools.Method(typeof(WatershedsDecorationClimate), nameof(GameClimate));

    /// <summary>The patches, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>Watersheds' <c>GetRegionMap</c>, the call the transpiler replaces.</summary>
    private static MethodInfo _regionMapRead;

    /// <summary>The patched methods, for the offline check.</summary>
    private static MethodInfo[] _patched = Array.Empty<MethodInfo>();

    /// <summary>
    /// Has Watersheds' stream decorations read the game's climate map. Must run before chunk generation; safe to call
    /// again, for the next world.
    /// </summary>
    /// <param name="failure">Why it could not be installed.</param>
    /// <returns>Whether it is installed.</returns>
    public static bool TryInstall(out string failure)
    {
        Uninstall();

        MethodInfo regionMapRead = RegionMapCalls.FindGetRegionMap();
        if (regionMapRead == null)
        {
            failure = "its region cache no longer builds region maps the way this mod expects";
            return false;
        }

        var readers = new List<MethodInfo>(Readers.Length);
        foreach ((string typeName, string methodName) in Readers)
        {
            MethodInfo method = RegionMapCalls.SingleDeclared(typeName, methodName);
            if (method == null || method.IsStatic || !TakesRequestFirst(method)
                || RegionMapCalls.CountClimateReads(PatchProcessor.GetOriginalInstructions(method), regionMapRead) != 1)
            {
                failure = typeName[(typeName.LastIndexOf('.') + 1)..] +
                          " no longer reads its climate where this mod replaces it";
                return false;
            }
            readers.Add(method);
        }

        _regionMapRead = regionMapRead;
        try
        {
            _harmony = new Harmony(HarmonyId);
            var transpiler = new HarmonyMethod(typeof(WatershedsDecorationClimate), nameof(ReadGameClimate));
            foreach (MethodInfo reader in readers) _harmony.Patch(reader, transpiler: transpiler);
        }
        catch (Exception e)
        {
            Uninstall();
            failure = "its stream decorations could not be patched: " + e.Message;
            return false;
        }

        _patched = readers.ToArray();
        failure = null;
        return true;
    }

    /// <summary>Removes the patches. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        _regionMapRead = null;
        _patched = Array.Empty<MethodInfo>();
    }

    /// <summary>Where the stream decorations read their climate, for <c>/tdiff status</c>; null when not installed.</summary>
    public static string Describe() => _harmony == null ? null : "the game's climate map";

    /// <summary>The patched methods, while installed: for the offline check (<c>tools/WorldClimateCheck</c>).</summary>
    internal static IReadOnlyList<MethodInfo> Patched => _patched;

    /// <summary>
    /// Replaces the method's one climate read: drops <c>GetRegionMap</c>'s arguments, which are already on the stack,
    /// and calls <see cref="GameClimate"/> with the column request instead. Everything else is left as it is.
    /// </summary>
    private static IEnumerable<CodeInstruction> ReadGameClimate(IEnumerable<CodeInstruction> instructions)
    {
        CodeInstruction previous = null;
        foreach (CodeInstruction instruction in instructions)
        {
            if (previous != null && RegionMapCalls.IsClimateRead(previous, instruction, _regionMapRead))
            {
                yield return new CodeInstruction(OpCodes.Pop).MoveLabelsFrom(instruction).MoveBlocksFrom(instruction);
                for (int argument = 1; argument < RegionMapCalls.Arguments; argument++)
                    yield return new CodeInstruction(OpCodes.Pop);
                yield return new CodeInstruction(OpCodes.Ldarg_1);
                yield return new CodeInstruction(OpCodes.Call, GameClimateMethod);
            }
            else
            {
                yield return instruction;
            }
            previous = instruction;
        }
    }

    /// <summary>
    /// The chunk column's region climate map, as the game generated it for the region. Read only: the chunk thread
    /// owns the request and the region was generated before its columns.
    /// </summary>
    /// <param name="request">The column being generated.</param>
    /// <exception cref="InvalidOperationException">The region has no climate map Watersheds' reads fit.</exception>
    private static IntDataMap2D GameClimate(IChunkColumnGenerateRequest request)
    {
        IntDataMap2D map = request.Chunks[0].MapChunk.MapRegion?.ClimateMap;

        // Watersheds reads up to one pixel past the inner square (its bilinear reads and the far corner).
        if (map?.Data == null || map.BottomRightPadding < 1 || map.Data.Length != map.Size * map.Size)
        {
            throw new InvalidOperationException(
                $"[{WatershedsCompatModSystem.ModId}] Chunk column {request.ChunkX}, {request.ChunkZ}: its map region " +
                "has no climate map that Watersheds' stream decorations can read.");
        }
        return map;
    }

    /// <summary>Whether a method takes the chunk column's request first.</summary>
    private static bool TakesRequestFirst(MethodInfo method)
    {
        ParameterInfo[] parameters = method.GetParameters();
        return parameters.Length >= 1 && parameters[0].ParameterType == typeof(IChunkColumnGenerateRequest);
    }
}
