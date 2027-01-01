using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Server;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Removes the game's deadline on a blocking area load. On modelled terrain that deadline crashes a slow
/// machine where a fast one goes on.
///
/// <para><c>ServerSystemSupplyChunks.loadChunkAreaBlocking</c> generates an area before anything else goes
/// on. It runs for the spawn area when a world starts, the area around a player who joins, a random-position
/// search, and every priority load another mod asks for (<c>LoadChunkColumnFast</c>). It gives up when no
/// column in the chunk thread's queue advances a pass for 12 s (Algernon's Watersheds raises that to 120 s),
/// and throws "Somehow worldgen has become stuck in an endless loop". At world start the game logs that and
/// goes on with the spawn area half built. Everywhere else the exception reaches the chunk thread's handler,
/// which shuts the server down. The chunk thread only sees progress in the passes it runs itself. With extra
/// worldgen threads (<c>MaxWorldgenThreads</c> above 1) the terrain pass runs on one of those, so a few
/// tiles in a row look like a stuck world: measured on a WX 9100 with 2 threads and no Watersheds, a new
/// world's spawn load gave up with all 49 columns waiting on their terrain pass.</para>
///
/// <para>Here the deadline never passes: the load waits as long as the area takes. A world that really is
/// stuck shows as a freeze, which is plain to see, not as a crash on a slow machine.</para>
///
/// <para>The method reads <c>Environment.TickCount</c> (<c>TickCount64</c> from 1.23) only for the deadline: twice
/// to set it, once to test it. Each read is sent to <see cref="StoppedClock"/>, which always says 0, so <c>now &lt;= deadline</c>
/// always holds. That works whatever the deadline's length, so Watersheds' patch of the same method, which
/// changes the length, still applies on top.</para>
/// </summary>
public static class BlockingAreaLoadCompat
{
    /// <summary>Owns the patch, so <see cref="Uninstall"/> removes only it.</summary>
    private const string HarmonyId = DiffusionPaths.ModId + ".blocking-area-load";

    /// <summary>The game's chunk supply system, which owns the blocking area load.</summary>
    private const string SupplyChunksTypeName = "Vintagestory.Server.ServerSystemSupplyChunks";

    /// <summary><c>Environment.TickCount</c>'s getter, which the deadline reads up to 1.22.</summary>
    private static readonly MethodInfo TickCount = AccessTools.PropertyGetter(typeof(Environment), nameof(Environment.TickCount));

    /// <summary><c>Environment.TickCount64</c>'s getter, which the deadline reads from 1.23.</summary>
    private static readonly MethodInfo TickCount64 = AccessTools.PropertyGetter(typeof(Environment), nameof(Environment.TickCount64));

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>How many clock reads the transpiler running now replaced.</summary>
    [ThreadStatic] private static int _replaced;

    /// <summary>Patches the blocking area load. Safe to call again, for the next world.</summary>
    /// <param name="api">The server, for the log.</param>
    public static void Install(ICoreServerAPI api)
    {
        Uninstall();
        MethodInfo load = AccessTools.Method(AccessTools.TypeByName(SupplyChunksTypeName), "loadChunkAreaBlocking");
        if (load == null)
        {
            api.Logger.Warning("[{0}] Could not find the game's blocking area load. If it waits on slow terrain " +
                               "for long enough, the server stops.", DiffusionPaths.ModId);
            return;
        }

        _harmony = new Harmony(HarmonyId);
        try
        {
            _replaced = 0;
            _harmony.Patch(load, transpiler: new HarmonyMethod(typeof(BlockingAreaLoadCompat), nameof(StopDeadlineClock)));
            if (_replaced == 0) throw new MissingMethodException("it no longer reads the system clock");
        }
        catch (Exception e)
        {
            Uninstall();
            api.Logger.Warning("[{0}] Could not patch the game's blocking area load ({1}). If it waits on slow " +
                               "terrain for long enough, the server stops.", DiffusionPaths.ModId, e.Message);
        }
    }

    /// <summary>Removes the patch. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
    }

    /// <summary>
    /// The clock the deadline reads in place of <c>Environment.TickCount</c>. It never moves, so the deadline
    /// never comes. Public because the patched method is in the game's assembly.
    /// </summary>
    public static int StoppedClock() => 0;

    /// <summary><see cref="StoppedClock"/> in place of <c>Environment.TickCount64</c>.</summary>
    public static long StoppedClock64() => 0;

    /// <summary>Sends every read of the system clock in the method to the stopped clock of the same width.</summary>
    private static IEnumerable<CodeInstruction> StopDeadlineClock(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo stopped = AccessTools.Method(typeof(BlockingAreaLoadCompat), nameof(StoppedClock));
        MethodInfo stopped64 = AccessTools.Method(typeof(BlockingAreaLoadCompat), nameof(StoppedClock64));
        foreach (CodeInstruction instruction in instructions)
        {
            MethodInfo replacement = instruction.Calls(TickCount) ? stopped
                : instruction.Calls(TickCount64) ? stopped64
                : null;
            if (replacement != null)
            {
                instruction.operand = replacement;
                _replaced++;
            }
            yield return instruction;
        }
    }
}
