using System;
using HarmonyLib;
using Vintagestory.API.Server;
using VSTerrainDiffusion.Core;

namespace VSTDWatershedsCompat.Scheduling;

/// <summary>
/// Stops the game when Algernon's Watersheds gives up on a chunk, instead of letting it build vanilla terrain.
///
/// <para>A work unit that throws three times makes Watersheds mark the chunk permanently failed
/// (<c>WorkCoordinator.MarkChunkPermanentlyFailed</c>). That chunk and its dependents are then built from vanilla
/// terrain, without streams, saved for good, with seams against the model's ground. Failures can depend on
/// timing, so generations of one seed would differ (<see cref="DiffusionFailure"/>). The game stops instead,
/// after Watersheds logs its error.</para>
///
/// <para>Inactive while the server stops: Watersheds' work fails then as its databases close.</para>
/// </summary>
public static class WatershedsGiveUpGuard
{
    /// <summary>Owns the patch, so <see cref="Uninstall"/> removes only it.</summary>
    private const string HarmonyId = WatershedsCompatModSystem.ModId + ".watersheds-give-up-guard";

    /// <summary>Watersheds' work queue.</summary>
    private const string CoordinatorTypeName =
        "Watersheds.WorldGen.WatershedGenerationPipeline.WorkQueue.WorkCoordinator.WorkCoordinator";

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>The server, for its log and whether it is stopping.</summary>
    private static ICoreServerAPI _api;

    /// <summary>Patches Watersheds' give-up point. Does nothing without Watersheds; safe to call again.</summary>
    /// <param name="api">The server.</param>
    public static void Install(ICoreServerAPI api)
    {
        Uninstall();
        if (!api.ModLoader.IsModEnabled(WatershedsCompatModSystem.WatershedsModId)) return;

        Type coordinator = AccessTools.TypeByName(CoordinatorTypeName);
        var giveUp = coordinator == null ? null : AccessTools.Method(coordinator, "MarkChunkPermanentlyFailed");
        if (giveUp == null)
        {
            api.Logger.Warning("[{0}] Could not find where Algernon's Watersheds gives up on a chunk. If it does, it " +
                               "builds vanilla terrain there.", WatershedsCompatModSystem.ModId);
            return;
        }

        _api = api;
        _harmony = new Harmony(HarmonyId);
        _harmony.Patch(giveUp, prefix: new HarmonyMethod(typeof(WatershedsGiveUpGuard), nameof(BeforeGiveUp)));
    }

    /// <summary>Removes the patch. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        _api = null;
    }

    /// <summary>
    /// Stops the game as Watersheds marks a chunk permanently failed, unless the server is stopping. Public
    /// because the patched method is in Watersheds' assembly.
    /// </summary>
    /// <param name="__args">The chunk's X and Z at its scale, the scale (small, large or massive) and the work
    /// unit that kept failing.</param>
    public static void BeforeGiveUp(object[] __args)
    {
        ICoreServerAPI api = _api;
        if (api == null || api.Server.IsShuttingDown) return;
        throw DiffusionFailure.Fatal(api.Logger,
            $"Algernon's Watersheds gave up on its {__args[2]} chunk ({__args[0]}, {__args[1]}) at work unit " +
            $"{__args[3]} (its error is logged just before this), and would build vanilla terrain there and " +
            "around it.");
    }
}
