using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Datastructures;
using Vintagestory.ServerMods;

namespace VSTDWatershedsCompat.WorldClimate;

/// <summary>
/// Finds Algernon's Watersheds (7.0.6) reading a climate map through its region cache, for the patches that hand it
/// the world's climate map instead (<see cref="WatershedsDecorationClimate"/>, <see cref="WatershedsTerrainClimate"/>).
/// </summary>
/// <remarks>
/// Each such read is <c>Mapping.ThreadSafeRegionCache.GetRegionMap(region, regionSize, padding, mapScale, generator,
/// "climate")</c>. The cache builds that map type with a per-thread copy of vanilla's climate noise, whatever
/// generator it is handed, so in the terrain mod's worlds every one of them read a climate the world does not have.
/// The map type is a literal and the last argument, so a read is the call straight after <c>ldstr "climate"</c>.
/// </remarks>
internal static class RegionMapCalls
{
    /// <summary>Watersheds' region map cache, by full name.</summary>
    public const string RegionCacheTypeName = "Watersheds.WorldGen.Mapping+ThreadSafeRegionCache";

    /// <summary>The map type Watersheds keeps climate maps under.</summary>
    public const string ClimateMapType = "climate";

    /// <summary>Arguments of <c>GetRegionMap</c>, all on the stack at the call; the region coordinate is the first.</summary>
    public const int Arguments = 6;

    /// <summary>
    /// Watersheds' <c>GetRegionMap</c>, checked for its shape: <c>static IntDataMap2D (MapCoordinate region,
    /// int regionSize, int padding, int mapScale, MapLayerBase generator, string mapType)</c>. Null when it is missing
    /// or has another shape.
    /// </summary>
    public static MethodInfo FindGetRegionMap()
    {
        Type cache = AccessTools.TypeByName(RegionCacheTypeName);
        return cache == null ? null : AccessTools.GetDeclaredMethods(cache).SingleOrDefault(m =>
        {
            ParameterInfo[] parameters = m.GetParameters();
            return m.Name == "GetRegionMap" && m.IsStatic && m.ReturnType == typeof(IntDataMap2D)
                   && parameters.Length == Arguments
                   && parameters[0].ParameterType.IsValueType
                   && parameters[1].ParameterType == typeof(int)
                   && parameters[2].ParameterType == typeof(int)
                   && parameters[3].ParameterType == typeof(int)
                   && parameters[4].ParameterType == typeof(MapLayerBase)
                   && parameters[5].ParameterType == typeof(string);
        });
    }

    /// <summary>The one method of a type with a name, or null when the type is missing or the name is ambiguous.</summary>
    /// <param name="typeName">The type's full name.</param>
    /// <param name="methodName">The method's name.</param>
    public static MethodInfo SingleDeclared(string typeName, string methodName)
    {
        Type type = AccessTools.TypeByName(typeName);
        if (type == null) return null;
        List<MethodInfo> found = AccessTools.GetDeclaredMethods(type).Where(m => m.Name == methodName).ToList();
        return found.Count == 1 ? found[0] : null;
    }

    /// <summary>How many times <paramref name="code"/> reads a climate map through <paramref name="getRegionMap"/>.</summary>
    public static int CountClimateReads(IReadOnlyList<CodeInstruction> code, MethodInfo getRegionMap)
    {
        int reads = 0;
        for (int i = 1; i < code.Count; i++)
            if (IsClimateRead(code[i - 1], code[i], getRegionMap)) reads++;
        return reads;
    }

    /// <summary>Whether <paramref name="call"/>, after <paramref name="previous"/>, is <c>GetRegionMap(..., "climate")</c>.</summary>
    public static bool IsClimateRead(CodeInstruction previous, CodeInstruction call, MethodInfo getRegionMap) =>
        call.Calls(getRegionMap) && previous.opcode == OpCodes.Ldstr && previous.operand as string == ClimateMapType;
}
