using System;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Scheduling;
using VSTerrainDiffusion.WorldGen;

namespace VSTDWatershedsCompat.Scheduling;

/// <summary>
/// Counts the terrain tiles Algernon's Watersheds' work items ask for as Watersheds' own consumer of the device
/// (<see cref="Kind"/>), so its stream network gets a fair share of the device of its own: never stuck behind other
/// mods' requests, and never holding up the game's chunk generation or anyone else.
///
/// <para><b>Where.</b> Every work item runs in <c>WorkCoordinator.ProcessWorkItem</c>, on Watersheds' worker threads
/// (<c>WatershedWorker-n</c>), which Terrain Diffusion would otherwise count under "Other mods". A prefix starts acting
/// for <see cref="Kind"/> and a finaliser ends it, thrown or not; they nest. Chunk generation's own reads, on the game's
/// chunk thread and the workers of Watersheds' column loop, are world generation's
/// (<see cref="Terrain.WatershedsCompat"/>).</para>
///
/// <para>Installed in <c>StartPre</c>, with the other work-item patches. If its target is missing it logs, and the work
/// items' tiles count as other mods'.</para>
/// </summary>
public static class WatershedsTileCaller
{
    /// <summary>Owns the patch, so <see cref="Uninstall"/> removes only this.</summary>
    private const string HarmonyId = WatershedsCompatModSystem.ModId + ".watersheds-tile-caller";

    /// <summary>Watersheds' work queue, whose <c>ProcessWorkItem</c> runs one work item on a worker.</summary>
    private const string CoordinatorTypeName =
        "Watersheds.WorldGen.WatershedGenerationPipeline.WorkQueue.WorkCoordinator.WorkCoordinator";

    /// <summary>
    /// Watersheds' work items: the stream network the game's chunks are built along, which chunk generation waits
    /// for. World generation's weight, so the two together keep the largest part of the device while players wait.
    /// </summary>
    internal static readonly TerrainCallerKind Kind = new("Watersheds", ConsumerOrder.Urgency, weight: 2);

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>Work items started under the patch.</summary>
    private static long _items;

    /// <summary>
    /// Patches Watersheds' work queue. Does nothing without Watersheds; safe to call again, for the next world.
    /// </summary>
    /// <param name="api">The server, for Watersheds' presence and the log.</param>
    public static void Install(ICoreAPI api)
    {
        Uninstall();
        if (!api.ModLoader.IsModEnabled(WatershedsCompatModSystem.WatershedsModId)) return;

        Type coordinator = AccessTools.TypeByName(CoordinatorTypeName);
        MethodInfo processItem = coordinator == null ? null : AccessTools.Method(coordinator, "ProcessWorkItem");
        if (processItem == null)
        {
            api.Logger.Warning("[{0}] Could not find Watersheds' work queue. The terrain its work items ask for is " +
                               "counted with other mods' on the device.", WatershedsCompatModSystem.ModId);
            return;
        }

        try
        {
            _harmony = new Harmony(HarmonyId);
            _harmony.Patch(processItem,
                prefix: new HarmonyMethod(typeof(WatershedsTileCaller), nameof(BeginItem)),
                finalizer: new HarmonyMethod(typeof(WatershedsTileCaller), nameof(EndItem)));
        }
        catch (Exception e)
        {
            Uninstall();
            api.Logger.Warning("[{0}] Could not patch Watersheds' work queue ({1}). The terrain its work items ask " +
                               "for is counted with other mods' on the device.", WatershedsCompatModSystem.ModId, e.Message);
        }
    }

    /// <summary>Removes the patch. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
    }

    /// <summary>For <c>/tdiff status</c>: what the patch counted, or null when not installed.</summary>
    public static string Describe() =>
        _harmony == null ? null : $"{Interlocked.Read(ref _items):N0} work items asked as \"{Kind.Name}\"";

    /// <summary>Starts acting for Watersheds, keeping what the thread acted for before.</summary>
    private static void BeginItem(out TerrainCallerKind __state)
    {
        __state = TerrainCaller.Enter(Kind);
        Interlocked.Increment(ref _items);
    }

    /// <summary>Goes back to what the thread acted for before, whether the item returned or threw.</summary>
    private static void EndItem(TerrainCallerKind __state) => TerrainCaller.Leave(__state);
}
