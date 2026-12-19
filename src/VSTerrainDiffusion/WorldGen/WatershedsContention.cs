using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Keeps Algernon's Watersheds from stalling world generation on its own locks.
///
/// <para>Found by profiling a world whose chunk generation stopped for minutes at a time with the CPU and
/// the GPU both idle (2026-12-19). Two things held it up, one inside the other:</para>
///
/// <list type="number">
/// <item><b>Its databases.</b> Watersheds keeps its chunks in SQLite, one connection per thread, opened in
/// shared-cache mode (<c>Cache=Shared</c>). There SQLite locks whole tables between the connections, and
/// a conflict fails at once with <c>SQLITE_LOCKED</c> instead of waiting in SQLite's busy handler; the
/// game's Microsoft.Data.Sqlite (10.0.9) answers that by sleeping 150 ms and trying again, for up to the
/// command timeout of 30 s, and Watersheds then tries the whole call three times. With a dozen threads
/// reading and writing the chunk table, its threads spent 80-90 % of their time asleep. The databases
/// are already in WAL mode, which lets readers run beside a writer, but only between connections with
/// caches of their own - so here they are opened with <c>Cache=Private</c>. Writers still take turns,
/// in SQLite's busy handler (Watersheds sets its timeout to 5 s), which retries within milliseconds.
/// Nothing Watersheds reads changes: a private connection sees every committed write, as a shared one
/// did (Watersheds does not read uncommitted data).</item>
/// <item><b>Its map layer locks.</b> Watersheds builds a region's maps under <c>lock (generator)</c>:
/// the chunk thread in its map region pass, and any thread in its region map cache and its column
/// sampler, which Algernon's Terrain Sampler - and through it Fast Map - calls for pages far from any
/// player. The lock is there
/// because vanilla's layers keep their input maps in fields. This mod's climate, forest and ocean
/// layers are among those generators, and they read the model's tiles: a Fast Map page could hold the
/// forest lock while a tile was made for it (and that tile waited on the databases above), and the
/// chunk thread waited behind it for the same lock. This mod's layers read nothing but the tiles and
/// are safe on any number of threads (<see cref="DiffusionMapLayer"/>), so they are not locked; every
/// other layer still is.</item>
/// </list>
///
/// <para>Installed in <c>StartPre</c>, before Watersheds opens its first database in its
/// <c>StartServerSide</c>. Each patch looks for what it changes, and says so if Watersheds no longer has
/// it - nothing else depends on these, so the world goes on either way.</para>
/// </summary>
public static class WatershedsContention
{
    /// <summary>Owns the patches, so <see cref="Uninstall"/> removes only these.</summary>
    private const string HarmonyId = DiffusionPaths.ModId + ".watersheds-contention";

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
        if (!api.ModLoader.IsModEnabled(WatershedsCompat.WatershedsModId)) return;

        _harmony = new Harmony(HarmonyId);
        ILogger logger = api.Logger;

        int connections = PatchEach(DatabaseTypeNames.SelectMany(MethodsOf), nameof(OpenPrivateCaches), logger);
        if (connections > 0)
        {
            logger.Notification("[{0}] Watersheds' databases open with caches of their own ({1} connection " +
                                "strings), so its threads stop waiting on each other's table locks.",
                                DiffusionPaths.ModId, connections);
        }
        else
        {
            logger.Notification("[{0}] Watersheds' databases no longer open in shared-cache mode; left as they are.",
                                DiffusionPaths.ModId);
        }

        int locks = PatchEach(LayerLockSites(), nameof(SkipLocksOnThreadSafeLayers), logger);
        if (locks > 0)
        {
            logger.Notification("[{0}] Watersheds no longer locks this mod's map layers ({1} lock statements), " +
                                "so a thread waiting for terrain does not hold up the chunk thread.",
                                DiffusionPaths.ModId, locks);
        }
        else
        {
            logger.Warning("[{0}] Could not find Watersheds' map layer locks. Fast Map pages may hold up chunk " +
                           "generation while they wait for terrain.", DiffusionPaths.ModId);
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
                logger.Warning("[{0}] Could not patch Watersheds' {1}.{2}: {3}", DiffusionPaths.ModId,
                               target.DeclaringType?.Name, target.Name, e.Message);
            }
        }
        return total;
    }

    // ---------------------------------------------------------------- the transpilers

    /// <summary>Rewrites every connection string constant that asks for the shared cache to ask for a private one.</summary>
    private static IEnumerable<CodeInstruction> OpenPrivateCaches(IEnumerable<CodeInstruction> instructions)
    {
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.opcode == OpCodes.Ldstr && instruction.operand is string text && SharedCache.IsMatch(text))
            {
                instruction.operand = SharedCache.Replace(text, "Cache=Private");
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
