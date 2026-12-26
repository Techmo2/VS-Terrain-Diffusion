using System;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Server;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Counts every chunk column the game generates as world generation (<see cref="TerrainCallerKind.WorldGeneration"/>),
/// on whichever thread generates it.
///
/// <para><b>Why.</b> The game generates columns on its chunk thread and the further worldgen threads it may start,
/// which <see cref="TerrainCaller"/> knows by name, with one exception: when a world starts, the spawn area is generated
/// on the server's main thread (<c>ServerSystemSupplyChunks.InitWorldgenAndSpawnChunks</c> runs the blocking area load,
/// which generates each column through <c>loadOrGenerateChunkColumn_OnChunkThread</c> on the calling thread). Without
/// this, the spawn area's tiles count against "Other mods", at half world generation's weight.</para>
///
/// <para><b>How.</b> A prefix on <c>loadOrGenerateChunkColumn_OnChunkThread</c> has the thread act for world
/// generation and a finaliser ends it, returned or thrown; they nest. On the chunk thread this changes nothing. The
/// method runs once per column pass, so the cost is two thread-static writes per pass.</para>
///
/// <para>Installed with the world's generator. If the method is missing, it logs, and the spawn area's tiles count as
/// other mods'.</para>
/// </summary>
public static class ChunkGenerationCaller
{
    /// <summary>Owns the patch, so <see cref="Uninstall"/> removes only it.</summary>
    private const string HarmonyId = DiffusionPaths.ModId + ".chunk-generation-caller";

    /// <summary>The game's chunk supply system, which generates chunk columns.</summary>
    private const string SupplyChunksTypeName = "Vintagestory.Server.ServerSystemSupplyChunks";

    /// <summary>Generates one pass of one column, on the calling thread.</summary>
    private const string GenerateColumnMethodName = "loadOrGenerateChunkColumn_OnChunkThread";

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>Patches the game's column generation. Safe to call again, for the next world.</summary>
    /// <param name="api">The server, for the log.</param>
    public static void Install(ICoreServerAPI api)
    {
        Uninstall();
        Type supplyChunks = AccessTools.TypeByName(SupplyChunksTypeName);
        MethodInfo generateColumn = supplyChunks == null ? null : AccessTools.Method(supplyChunks, GenerateColumnMethodName);
        if (generateColumn == null)
        {
            api.Logger.Warning("[{0}] Could not find the game's chunk column generation. The spawn area's terrain is " +
                               "counted with other mods' on the device.", DiffusionPaths.ModId);
            return;
        }

        try
        {
            _harmony = new Harmony(HarmonyId);
            _harmony.Patch(generateColumn,
                prefix: new HarmonyMethod(typeof(ChunkGenerationCaller), nameof(BeginColumn)),
                finalizer: new HarmonyMethod(typeof(ChunkGenerationCaller), nameof(EndColumn)));
        }
        catch (Exception e)
        {
            Uninstall();
            api.Logger.Warning("[{0}] Could not patch the game's chunk column generation ({1}). The spawn area's " +
                               "terrain is counted with other mods' on the device.", DiffusionPaths.ModId, e.Message);
        }
    }

    /// <summary>Removes the patch. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
    }

    /// <summary>Starts acting for world generation, keeping what the thread acted for before.</summary>
    private static void BeginColumn(out TerrainCallerKind __state) =>
        __state = TerrainCaller.Enter(TerrainCallerKind.WorldGeneration);

    /// <summary>Goes back to what the thread acted for before, whether the pass returned or threw.</summary>
    private static void EndColumn(TerrainCallerKind __state) => TerrainCaller.Leave(__state);
}
