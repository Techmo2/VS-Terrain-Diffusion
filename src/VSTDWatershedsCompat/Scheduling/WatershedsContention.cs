using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;
using VSTerrainDiffusion.WorldGen;

namespace VSTDWatershedsCompat.Scheduling;

/// <summary>
/// Keeps Algernon's Watersheds from stalling world generation on its own locks:
///
/// <list type="number">
/// <item><b>Databases.</b> Watersheds keeps its chunks in SQLite, one connection per thread, in shared-cache mode
/// (<c>Cache=Shared</c>). SQLite then locks whole tables between connections, and a conflict fails at once with
/// <c>SQLITE_LOCKED</c> instead of waiting in the busy handler. Microsoft.Data.Sqlite (10.0.9) retries after 150 ms
/// sleeps up to the 30 s command timeout, and Watersheds retries the call three times, so its workers spent most of
/// their time asleep. The databases are in WAL mode, which lets readers run beside a writer only between private
/// caches, so they are opened with <c>Cache=Private</c>. Writers wait in SQLite's busy handler (Watersheds sets 5 s),
/// which retries within milliseconds. Reads are unchanged: a private connection sees every committed write, and
/// Watersheds does not read uncommitted data.
/// <para>They are also opened with <c>Default Timeout=0</c>, so a statement waits for its lock indefinitely. With the
/// 30 s default, a longer-held lock failed the statement; three failures failed the work item, three failed items gave
/// up the chunk (<see cref="WatershedsGiveUpGuard"/>), so the outcome depended on machine load. Waiting cannot
/// deadlock: Watersheds writes only in <c>BeginTransaction()</c>, which Microsoft.Data.Sqlite opens with
/// <c>BEGIN IMMEDIATE</c>, so no connection holds a read snapshot while waiting to write.</para></item>
/// <item><b>Map layer locks.</b> Watersheds builds a region's maps under <c>lock (generator)</c>: on the chunk thread in
/// its map region pass, and on any thread in its region map cache and column sampler, which Terrain Sampler (and
/// through it Fast Map) calls for distant pages. The lock exists because vanilla layers keep their input maps in
/// fields. This mod's climate, forest and ocean layers read model tiles, so a Fast Map page could hold a layer lock
/// for a full tile generation while the chunk thread waited on it. These layers are thread safe
/// (<see cref="DiffusionMapLayer"/>) and are no longer locked; all other layers still are.</item>
/// </list>
///
/// <para>Installed in <c>StartPre</c>, before Watersheds opens its first database in <c>StartServerSide</c>. Each patch
/// checks for its target and logs if it is missing; nothing depends on these, so the world proceeds either way.</para>
/// </summary>
public static class WatershedsContention
{
    /// <summary>Owns the patches, so <see cref="Uninstall"/> removes only these.</summary>
    private const string HarmonyId = WatershedsCompatModSystem.ModId + ".watersheds-contention";

    /// <summary>Watersheds' SQLite stores, by full name: chunks, stream maps and stream influence.</summary>
    private static readonly string[] DatabaseTypeNames =
    {
        "Watersheds.WorldGen.Storage.WatershedChunkDatabase",
        "Watersheds.WorldGen.Storage.StreamMapDatabase",
        "Watersheds.WorldGen.Storage.StreamInfluenceDatabase",
    };

    /// <summary>Watersheds' map region pass, which locks each layer while it generates the region's map.</summary>
    private const string GenMapsTypeName = "Watersheds.WorldGen.GenMapsReplacement.WatershedsGenMaps";

    /// <summary>Watersheds' terrain generator, whose column sampler builds forest and shrub maps under a lock.</summary>
    private const string GenTerraTypeName = "Watersheds.WorldGen.Terrain.WatershedsGenTerra";

    /// <summary>
    /// Watersheds' mapping helpers, whose <c>ThreadSafeRegionCache</c> builds a region's climate, ocean and other
    /// maps under the layer's lock when it has no copy of the layer per thread.
    /// </summary>
    private const string MappingTypeName = "Watersheds.WorldGen.Mapping";

    /// <summary>The cache mode in a connection string, matched in any case.</summary>
    private static readonly Regex SharedCache = new("Cache\\s*=\\s*Shared", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// What replaces <see cref="SharedCache"/>: a cache of the connection's own, and no command timeout
    /// (0 makes Microsoft.Data.Sqlite retry a locked statement until it runs).
    /// </summary>
    private const string PrivateCacheNoTimeout = "Cache=Private;Default Timeout=0";

    /// <summary><c>Monitor.Enter(object, ref bool)</c>, which C# compiles every <c>lock</c> statement to.</summary>
    private static readonly MethodInfo MonitorEnter =
        AccessTools.Method(typeof(Monitor), nameof(Monitor.Enter), new[] { typeof(object), typeof(bool).MakeByRefType() });

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>How many connection strings or lock entries the transpiler running now rewrote.</summary>
    [ThreadStatic] private static int _rewrites;

    /// <summary>
    /// Patches Watersheds' databases and map layer locks. Does nothing without Watersheds; safe to call again,
    /// for the next world.
    /// </summary>
    /// <param name="api">The server, for Watersheds' presence and the log.</param>
    public static void Install(ICoreAPI api)
    {
        Uninstall();
        if (!api.ModLoader.IsModEnabled(WatershedsCompatModSystem.WatershedsModId)) return;

        _harmony = new Harmony(HarmonyId);
        ILogger logger = api.Logger;

        int connections = PatchEach(DatabaseTypeNames.SelectMany(MethodsOf), nameof(OpenPrivateCaches), logger);
        if (connections > 0)
        {
            logger.Notification("[{0}] Watersheds' databases open with caches of their own and wait for locks " +
                                "without a time limit ({1} connection strings).", WatershedsCompatModSystem.ModId, connections);
        }
        else
        {
            logger.Warning("[{0}] Watersheds' databases no longer open in shared-cache mode; left as they are. " +
                           "A lock held longer than 30 s will fail its statement.", WatershedsCompatModSystem.ModId);
        }

        int locks = PatchEach(LayerLockSites(), nameof(SkipLocksOnThreadSafeLayers), logger);
        if (locks > 0)
        {
            logger.Notification("[{0}] Watersheds no longer locks this mod's map layers ({1} lock statements), " +
                                "so a thread waiting for terrain does not hold up the chunk thread.",
                                WatershedsCompatModSystem.ModId, locks);
        }
        else
        {
            logger.Warning("[{0}] Could not find Watersheds' map layer locks. Fast Map pages may hold up chunk " +
                           "generation while they wait for terrain.", WatershedsCompatModSystem.ModId);
        }
    }

    /// <summary>Removes the patches. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
    }

    /// <summary>
    /// The lock statement's way in, for the patched methods: takes the lock as before, unless
    /// <paramref name="target"/> is one of this mod's map layers, which are safe without it. Leaving
    /// <paramref name="lockTaken"/> false then makes the statement's <c>finally</c> skip the exit too.
    /// Public because the patched methods are in Watersheds' assembly.
    /// </summary>
    /// <param name="target">The object the statement locks.</param>
    /// <param name="lockTaken">Set when the lock is taken, as <see cref="Monitor.Enter(object, ref bool)"/>.</param>
    public static void EnterUnlessThreadSafe(object target, ref bool lockTaken)
    {
        if (target is DiffusionMapLayer) return;
        Monitor.Enter(target, ref lockTaken);
    }

    // ---------------------------------------------------------------- finding what to patch

    /// <summary>
    /// The methods and constructors one type declares, or none when the type is missing. Generic methods are
    /// left out: Harmony cannot patch an open one, and Watersheds' (its retry helper) builds no connections.
    /// </summary>
    private static IEnumerable<MethodBase> MethodsOf(string typeName)
    {
        Type type = AccessTools.TypeByName(typeName);
        if (type == null) return Enumerable.Empty<MethodBase>();
        return AccessTools.GetDeclaredMethods(type).Cast<MethodBase>()
                          .Concat(AccessTools.GetDeclaredConstructors(type))
                          .Where(method => !method.ContainsGenericParameters && method.GetMethodBody() != null);
    }

    /// <summary>
    /// The methods that lock a map layer: the map region pass, the region map cache's map builder, and the
    /// factory that builds a region's forest or shrub map in the column sampler (a lambda, so a method of a
    /// compiler-generated class).
    /// </summary>
    private static IEnumerable<MethodBase> LayerLockSites()
    {
        Type genMaps = AccessTools.TypeByName(GenMapsTypeName);
        MethodInfo regionPass = genMaps == null ? null : AccessTools.Method(genMaps, "OnMapRegionGen");
        if (regionPass != null) yield return regionPass;

        Type regionCache = AccessTools.TypeByName(MappingTypeName)
                                      ?.GetNestedType("ThreadSafeRegionCache", BindingFlags.Public | BindingFlags.NonPublic);
        MethodInfo mapBuilder = regionCache == null ? null : AccessTools.Method(regionCache, "GenerateNewMap");
        if (mapBuilder != null) yield return mapBuilder;

        Type genTerra = AccessTools.TypeByName(GenTerraTypeName);
        if (genTerra == null) yield break;

        const BindingFlags all = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static |
                                 BindingFlags.Public | BindingFlags.NonPublic;
        foreach (Type nested in genTerra.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        foreach (MethodInfo method in nested.GetMethods(all))
        {
            if (method.Name.Contains("<GetOrCreateClimateDerivedMap>", StringComparison.Ordinal)) yield return method;
        }
    }

    /// <summary>
    /// Runs the transpiler <paramref name="transpilerName"/> over each method in <paramref name="targets"/> that
    /// it changes, and counts the changes. A method it leaves alone is not patched.
    /// </summary>
    /// <returns>The number of instructions rewritten.</returns>
    private static int PatchEach(IEnumerable<MethodBase> targets, string transpilerName, ILogger logger)
    {
        var transpiler = new HarmonyMethod(AccessTools.Method(typeof(WatershedsContention), transpilerName));
        int total = 0;

        foreach (MethodBase target in targets)
        {
            try
            {
                _rewrites = 0;
                _harmony.Patch(target, transpiler: transpiler);
                total += _rewrites;
                if (_rewrites == 0) _harmony.Unpatch(target, HarmonyPatchType.Transpiler, HarmonyId);
            }
            catch (Exception e)
            {
                logger.Warning("[{0}] Could not patch Watersheds' {1}.{2}: {3}", WatershedsCompatModSystem.ModId,
                               target.DeclaringType?.Name, target.Name, e.Message);
            }
        }
        return total;
    }

    // ---------------------------------------------------------------- the transpilers

    /// <summary>
    /// Rewrites every connection string constant that asks for the shared cache to ask for a private one with
    /// no command timeout (<see cref="PrivateCacheNoTimeout"/>).
    /// </summary>
    private static IEnumerable<CodeInstruction> OpenPrivateCaches(IEnumerable<CodeInstruction> instructions)
    {
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.opcode == OpCodes.Ldstr && instruction.operand is string text && SharedCache.IsMatch(text))
            {
                instruction.operand = SharedCache.Replace(text, PrivateCacheNoTimeout);
                _rewrites++;
            }
            yield return instruction;
        }
    }

    /// <summary>Sends every lock statement's entry through <see cref="EnterUnlessThreadSafe"/>.</summary>
    private static IEnumerable<CodeInstruction> SkipLocksOnThreadSafeLayers(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo enterUnlessThreadSafe = AccessTools.Method(typeof(WatershedsContention), nameof(EnterUnlessThreadSafe));
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.Calls(MonitorEnter))
            {
                instruction.operand = enterUnlessThreadSafe;
                _rewrites++;
            }
            yield return instruction;
        }
    }
}
