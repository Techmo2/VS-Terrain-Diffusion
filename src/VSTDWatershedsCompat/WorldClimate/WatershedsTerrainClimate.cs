using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.Server;
using Vintagestory.API.Server;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.WorldGen;

namespace VSTDWatershedsCompat.WorldClimate;

/// <summary>
/// The climate Algernon's Watersheds (7.0.6) builds its terrain and answers the terrain sampler with: the world's
/// climate map (<see cref="WorldClimateRegions"/>) instead of vanilla's climate noise. Installed where the model
/// supplies the climate; with the model's climate switched off the world's map is vanilla's, which is what
/// Watersheds already reads.
/// </summary>
/// <remarks>
/// <para><b>What Watersheds read.</b> Its terrain context (<c>TerrainGenerationLib.CreateAllRegionMaps</c>, through
/// <c>CreateTerrainGenerationContext</c>) carries the climate map's four values at the chunk's corners, built through
/// its region cache, which generates climate maps from vanilla's noise (<see cref="RegionMapCalls"/>). Two things read
/// them in the terrain mod's worlds:</para>
/// <list type="bullet">
/// <item><b>Lake ice.</b> Building a chunk (<c>WatershedsGenTerra.Generate</c>), Watersheds turns the topmost block of
/// fresh water at or above sea level into lake ice where the temperature is below vanilla's freezing point for world
/// generation (<c>TerrainGenerationLib.DetermineWaterBlockType</c>): streams, and the fill of every column.</item>
/// <item><b>The terrain sampler.</b> Algernon's Terrain Sampler hands its column samples to Watersheds
/// (<c>SamplePreWatershedsColumn</c>), whose climate colour, temperature and rainfall come from the corners. The
/// terrain mod answers the sample's height (<c>TerrainSamplerCompat</c>); those three were vanilla's climate.</item>
/// </list>
/// <para>The sample's forest and shrub densities come from the world's forest and shrub layers, handed a climate map
/// Watersheds reads the same way (<c>SampleForestAndShrubDensity</c>). The terrain mod's layers read terrain, not that
/// map, so the densities were already the model's; the map is replaced too, so no vanilla climate map is built for a
/// layer that does not read it, and a layer that does reads the world's.</para>
///
/// <para><b>Replacement.</b> Both climate map reads take the world's climate map of their region instead: what the
/// game's map region holds, computed for any region, since the sampler asks about ground no chunk has been generated
/// on. The context, the corners and everything after are Watersheds' own. A chunk's region is compared with the game's
/// map as the chunk is generated, and a difference is said once (<see cref="WorldClimateRegions.Compare"/>).</para>
///
/// <para><b>Lake ice at the water's height.</b> Watersheds decoded the temperature at sea level, as vanilla's terrain
/// does for its own water, which is all at sea level. Its streams run at any height, and the world's map holds
/// sea-level temperatures the game takes to the surface at the model's lapse rate (<c>ClimateScale</c>), so a stream
/// high in the mountains froze only where the sea below it would have. The temperature is decoded at the water's
/// own height instead, as the model's climate has it there; the terrain mod's own generator freezes water by the
/// model's surface temperature the same way.</para>
///
/// <para><b>No new waits for terrain where terrain waits.</b> The climate maps read terrain tiles, and no Watersheds
/// lock is held while they do (each replaces a call into Watersheds' region cache, which locks inside). Routing
/// Watersheds' drawn streams, which terrain tiles wait for, never builds a terrain context
/// (<c>WatershedsRoutingLandforms</c> empties its sampler's, and this mod answers the heights that would build one),
/// so no tile waits on these reads. Everything that does read them reads tiles already: the chunk thread, the
/// terrain sampler's callers (the forest and shrub layers, for the same region), and, in worlds without drawn
/// streams, Watersheds' workers (heights), whose work no tile waits for.</para>
///
/// <para><b>If any of it is no longer where this mod expects</b>, none of it is patched, and the world start says
/// so.</para>
/// </remarks>
internal static class WatershedsTerrainClimate
{
    /// <summary>The Harmony instance id, kept apart from this mod's other patches.</summary>
    private const string HarmonyId = WatershedsCompatModSystem.ModId + ".watersheds-terrain-climate";

    /// <summary>Watersheds' terrain helpers, by full name.</summary>
    private const string LibraryTypeName = "Watersheds.WorldGen.Terrain.TerrainGenerationLib";

    /// <summary>Watersheds' terrain generator, by full name.</summary>
    private const string GenTerraTypeName = "Watersheds.WorldGen.Terrain.WatershedsGenTerra";

    /// <summary>What replaces each climate map read.</summary>
    private static readonly MethodInfo RegionClimateMethod =
        AccessTools.Method(typeof(WatershedsTerrainClimate), nameof(RegionClimate));

    /// <summary>What replaces lake ice's distance to sea level.</summary>
    private static readonly MethodInfo HeightAboveSeaMethod =
        AccessTools.Method(typeof(WatershedsTerrainClimate), nameof(HeightAboveSea));

    /// <summary>Vanilla's temperature decoding, which lake ice calls with distance 0.</summary>
    private static readonly MethodInfo DecodeTemperature = AccessTools.Method(
        typeof(Climate), nameof(Climate.GetScaledAdjustedTemperatureFloat), new[] { typeof(int), typeof(int) });

    /// <summary>The patches, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>The world's climate maps, while installed.</summary>
    private static WorldClimateRegions _regions;

    /// <summary>The world's sea level, as Watersheds reads it (<c>WatershedsMod.SeaLevel</c>: the world's).</summary>
    private static int _seaLevel;

    /// <summary>The log, for a region found to differ from the game's map.</summary>
    private static ILogger _logger;

    /// <summary>Watersheds' <c>GetRegionMap</c>, the call the climate transpiler replaces.</summary>
    private static MethodInfo _regionMapRead;

    /// <summary>The region coordinate's X and Z getters (Watersheds' <c>MapCoordinate</c>).</summary>
    private static MethodInfo _regionX, _regionZ;

    /// <summary>The methods patched, for the offline check.</summary>
    internal static IReadOnlyList<MethodInfo> Patched { get; private set; } = Array.Empty<MethodInfo>();

    /// <summary>
    /// Has Watersheds' terrain and terrain sampler read the world's climate. Must run before chunk generation; safe
    /// to call again, for the next world.
    /// </summary>
    /// <param name="api">The server: its region size, sea level and log.</param>
    /// <param name="provider">The world's terrain, which the climate is read from.</param>
    /// <param name="settings">The world's settings.</param>
    /// <param name="failure">Why it could not be installed.</param>
    /// <returns>Whether it is installed.</returns>
    public static bool TryInstall(ICoreServerAPI api, TerrainDiffusionProvider provider, DiffusionWorldSettings settings,
                                  out string failure)
    {
        Uninstall();
        WorldClimateRegions regions = WorldClimateRegions.For(provider, settings, api.WorldManager.RegionSize, out failure);
        return regions != null && TryInstall(regions, api.World.SeaLevel, api.Logger, out failure);
    }

    /// <summary>As <see cref="TryInstall(ICoreServerAPI, TerrainDiffusionProvider, DiffusionWorldSettings, out string)"/>,
    /// from a given source of climate maps (the offline check's).</summary>
    internal static bool TryInstall(WorldClimateRegions regions, int seaLevel, ILogger logger, out string failure)
    {
        Uninstall();

        MethodInfo regionMapRead = RegionMapCalls.FindGetRegionMap();
        Type coordinate = regionMapRead?.GetParameters()[0].ParameterType;
        MethodInfo regionX = coordinate == null ? null : AccessTools.PropertyGetter(coordinate, "X");
        MethodInfo regionZ = coordinate == null ? null : AccessTools.PropertyGetter(coordinate, "Z");
        MethodInfo regionMaps = RegionMapCalls.SingleDeclared(LibraryTypeName, "CreateAllRegionMaps");
        MethodInfo densities = RegionMapCalls.SingleDeclared(GenTerraTypeName, "SampleForestAndShrubDensity");
        MethodInfo waterType = RegionMapCalls.SingleDeclared(LibraryTypeName, "DetermineWaterBlockType");
        MethodInfo chunk = AccessTools.GetDeclaredMethods(AccessTools.TypeByName(GenTerraTypeName) ?? typeof(object))
                                      .SingleOrDefault(IsChunkGenerator);

        if (regionMapRead == null || regionX?.ReturnType != typeof(int) || regionZ?.ReturnType != typeof(int)
            || regionMaps == null || densities == null
            || RegionMapCalls.CountClimateReads(PatchProcessor.GetOriginalInstructions(regionMaps), regionMapRead) != 1
            || RegionMapCalls.CountClimateReads(PatchProcessor.GetOriginalInstructions(densities), regionMapRead) != 1)
        {
            failure = "its terrain no longer reads its climate map where this mod replaces it";
            return false;
        }
        if (waterType == null || DecodeTemperature == null || !waterType.IsStatic || !TakesWaterHeightSecond(waterType)
            || CountSeaLevelDecodes(PatchProcessor.GetOriginalInstructions(waterType)) != 1)
        {
            failure = "its terrain no longer decides lake ice the way this mod corrects";
            return false;
        }
        if (chunk == null)
        {
            failure = "its terrain no longer generates chunks the way this mod checks";
            return false;
        }

        _regions = regions;
        _seaLevel = seaLevel;
        _logger = logger;
        _regionMapRead = regionMapRead;
        _regionX = regionX;
        _regionZ = regionZ;
        try
        {
            _harmony = new Harmony(HarmonyId);
            var climate = new HarmonyMethod(typeof(WatershedsTerrainClimate), nameof(ReadWorldClimate));
            _harmony.Patch(regionMaps, transpiler: climate);
            _harmony.Patch(densities, transpiler: climate);
            _harmony.Patch(waterType, transpiler: new HarmonyMethod(typeof(WatershedsTerrainClimate), nameof(FreezeAtWaterHeight)));
            _harmony.Patch(chunk, prefix: new HarmonyMethod(typeof(WatershedsTerrainClimate), nameof(CompareWithGame)));
        }
        catch (Exception e)
        {
            Uninstall();
            failure = "its terrain could not be patched: " + e.Message;
            return false;
        }

        Patched = new[] { regionMaps, densities, waterType, chunk };
        failure = null;
        return true;
    }

    /// <summary>Removes the patches. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        _regions = null;
        _regionMapRead = _regionX = _regionZ = null;
        Patched = Array.Empty<MethodInfo>();
    }

    /// <summary>Where the terrain and sampler read their climate, for <c>/tdiff status</c>; null when not installed.</summary>
    public static string Describe()
    {
        WorldClimateRegions regions = _regions;
        if (regions == null) return null;
        int differing = regions.Differing;
        return differing == 0
            ? "the world's climate map, lake ice at the water's height"
            : $"the world's climate map, lake ice at the water's height; differs from the game's in {differing} region(s)";
    }

    /// <summary>
    /// Replaces the method's one climate map read: drops <c>GetRegionMap</c>'s arguments above the region coordinate,
    /// keeps the coordinate, and calls <see cref="RegionClimate"/> with its X and Z.
    /// </summary>
    private static IEnumerable<CodeInstruction> ReadWorldClimate(IEnumerable<CodeInstruction> instructions, ILGenerator il)
    {
        LocalBuilder region = il.DeclareLocal(_regionX.DeclaringType!);
        CodeInstruction previous = null;
        foreach (CodeInstruction instruction in instructions)
        {
            if (previous != null && RegionMapCalls.IsClimateRead(previous, instruction, _regionMapRead))
            {
                yield return new CodeInstruction(OpCodes.Pop).MoveLabelsFrom(instruction).MoveBlocksFrom(instruction);
                for (int argument = 2; argument < RegionMapCalls.Arguments; argument++)
                    yield return new CodeInstruction(OpCodes.Pop);
                yield return new CodeInstruction(OpCodes.Stloc, region);
                yield return new CodeInstruction(OpCodes.Ldloca, region);
                yield return new CodeInstruction(OpCodes.Call, _regionX);
                yield return new CodeInstruction(OpCodes.Ldloca, region);
                yield return new CodeInstruction(OpCodes.Call, _regionZ);
                yield return new CodeInstruction(OpCodes.Call, RegionClimateMethod);
            }
            else
            {
                yield return instruction;
            }
            previous = instruction;
        }
    }

    /// <summary>
    /// Replaces the distance lake ice decodes its temperature at, 0, with the water block's height above sea level
    /// (the method's second argument).
    /// </summary>
    private static IEnumerable<CodeInstruction> FreezeAtWaterHeight(IEnumerable<CodeInstruction> instructions)
    {
        List<CodeInstruction> code = instructions.ToList();
        for (int i = 0; i + 1 < code.Count; i++)
        {
            if (!IsSeaLevelDecode(code[i], code[i + 1])) continue;
            CodeInstruction height = new CodeInstruction(OpCodes.Ldarg_1).MoveLabelsFrom(code[i]).MoveBlocksFrom(code[i]);
            code[i] = height;
            code.Insert(i + 1, new CodeInstruction(OpCodes.Call, HeightAboveSeaMethod));
            break;
        }
        return code;
    }

    /// <summary>
    /// Before <c>WatershedsGenTerra.Generate</c>: compares the climate map of the chunk's region with the game's (once
    /// per region), and says so the first time one differs.
    /// </summary>
    private static void CompareWithGame(IServerChunk[] chunks, int chunkX, int chunkZ)
    {
        WorldClimateRegions regions = _regions;
        if (regions == null) return;

        string difference;
        try
        {
            // The region of the chunk, as Watersheds' terrain context counts it.
            difference = regions.Compare(chunks?[0]?.MapChunk?.MapRegion?.ClimateMap,
                                         chunkX / MagicNum.ChunkRegionSizeInChunks, chunkZ / MagicNum.ChunkRegionSizeInChunks);
        }
        catch (Exception)
        {
            // Only a check: a region that cannot be computed fails again, and is handled, where the terrain reads it.
            return;
        }

        if (difference != null)
        {
            _logger?.Warning(
                "[{0}] The climate map this mod hands Algernon's Watersheds' terrain and terrain sampler differs from the " +
                "game's own ({1}); another mod may change the climate map. Lake ice and the sampler follow this mod's, " +
                "which is the same in every run.", WatershedsCompatModSystem.ModId, difference);
        }
    }

    /// <summary>The world's climate map of a region, in place of Watersheds' region cache's.</summary>
    /// <param name="regionX">The region's X, in regions.</param>
    /// <param name="regionZ">The region's Z, in regions.</param>
    private static IntDataMap2D RegionClimate(int regionX, int regionZ) =>
        (_regions ?? throw new InvalidOperationException(
            $"[{WatershedsCompatModSystem.ModId}] Watersheds read the world's climate after its patches were removed."))
        .Get(regionX, regionZ);

    /// <summary>A block's height above sea level, as Watersheds counts sea level.</summary>
    private static int HeightAboveSea(int y) => y - _seaLevel;

    /// <summary>How many times <paramref name="code"/> decodes a temperature at sea level.</summary>
    internal static int CountSeaLevelDecodes(IReadOnlyList<CodeInstruction> code)
    {
        int decodes = 0;
        for (int i = 0; i + 1 < code.Count; i++)
            if (IsSeaLevelDecode(code[i], code[i + 1])) decodes++;
        return decodes;
    }

    /// <summary>Whether <paramref name="call"/> decodes a temperature at the distance 0 <paramref name="distance"/> pushes.</summary>
    private static bool IsSeaLevelDecode(CodeInstruction distance, CodeInstruction call) =>
        call.Calls(DecodeTemperature) && (distance.opcode == OpCodes.Ldc_I4_0
                                          || (distance.opcode == OpCodes.Ldc_I4_S || distance.opcode == OpCodes.Ldc_I4)
                                             && Convert.ToInt32(distance.operand) == 0);

    /// <summary>Whether lake ice's method takes the water block's height second, as <c>int waterY</c>.</summary>
    private static bool TakesWaterHeightSecond(MethodInfo method)
    {
        ParameterInfo[] parameters = method.GetParameters();
        return parameters.Length >= 2 && parameters[1].ParameterType == typeof(int) && parameters[1].Name == "waterY";
    }

    /// <summary>Whether a method is <c>Generate(IServerChunk[] chunks, int chunkX, int chunkZ, ...)</c>.</summary>
    private static bool IsChunkGenerator(MethodInfo method)
    {
        ParameterInfo[] parameters = method.GetParameters();
        return method.Name == "Generate" && !method.IsStatic && parameters.Length >= 3
               && parameters[0].ParameterType == typeof(IServerChunk[]) && parameters[0].Name == "chunks"
               && parameters[1].ParameterType == typeof(int) && parameters[1].Name == "chunkX"
               && parameters[2].ParameterType == typeof(int) && parameters[2].Name == "chunkZ";
    }
}
