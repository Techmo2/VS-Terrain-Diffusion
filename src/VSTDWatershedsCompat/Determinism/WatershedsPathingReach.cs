using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;

namespace VSTDWatershedsCompat.Determinism;

/// <summary>
/// Makes Algernon's Watersheds wait, before it paths a stream, for every chunk its pathing will read.
/// </summary>
/// <remarks>
/// <para>Watersheds paths a stream upstream one chunk per work unit. Each step looks ahead
/// <c>PathingLookaheadDepth</c> chunks (default 6), reading each candidate's type, roughness, drain distance and final
/// water flow. The scheduler only waits for a chunk's four neighbours to finish the previous unit, so a step at
/// iteration i is sure of finished flow only within i + 1 chunks of the drain, while its lookahead reads up to
/// i + depth - 1 away. Beyond that, chunks may be mid-flow, and what the step saw (and, through Watersheds' neighbour
/// cache, every later step) depended on worker order.</para>
///
/// <para>Small chunks also read whether a chunk is a branch point of a large stream
/// (<c>CrossScaleStreamDrains.GetEffectiveType</c>), settled only once the large chunk above has finished. Watersheds
/// waits for the 3 × 3 large chunks around the drain; the lookahead reads small chunks whose large parents lie further
/// out.</para>
///
/// <para>This adds the missing waits to each scale's first pathing unit as extended dependencies, which the scheduler
/// generates like Watersheds' own:</para>
/// <list type="bullet">
/// <item>every chunk of the scale within <c>depth - 1</c> (Manhattan) must have finished the unit before pathing:
/// water flow (slope sampling at the massive scale, which has no flow stage);</item>
/// <item>every coarser chunk above those must have finished final preparation, as Watersheds requires of the 3 × 3
/// (large above small; massive too when massive streams branch).</item>
/// </list>
/// <para>That covers later steps: the scheduler makes the chunk i steps up a stream finish the first pathing unit
/// before the drain's step i, so its waits cover a further depth - 1 out, as far as that step reads. The scheduler may
/// finish flow in more chunks ahead of time; nothing else changes.</para>
///
/// <para>A transpiler passes the iterator each executor's dependency method returns to
/// <see cref="WithReach{TDependency}"/>, which yields Watersheds' dependencies first, then these. If the methods no
/// longer fit, the world generates as Watersheds has it and the log warns.</para>
/// </remarks>
public static class WatershedsPathingReach
{
    /// <summary>Owns the patches, so <see cref="Uninstall"/> removes only these.</summary>
    private const string HarmonyId = WatershedsCompatModSystem.ModId + ".watersheds-pathing-reach";

    /// <summary>Watersheds' pathing executors, one per scale, by full name.</summary>
    private static readonly string[] ExecutorTypeNames =
    [
        "Watersheds.WorldGen.WatershedGenerationPipeline.PathingStages.Small.SmallMainStreamPathingExecutor",
        "Watersheds.WorldGen.WatershedGenerationPipeline.PathingStages.Large.LargeMainStreamPathingExecutor",
        "Watersheds.WorldGen.WatershedGenerationPipeline.PathingStages.Massive.MassiveMainStreamPathingExecutor",
    ];

    /// <summary>How many small chunks span a large chunk, and a massive chunk, as powers of two.</summary>
    private const int SmallPerLargeShift = 1, SmallPerMassiveShift = 2, LargePerMassiveShift = 1;

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>Returns rewritten by the transpiler during the <see cref="Harmony.Patch"/> in progress.</summary>
    private static int _wrapped;

    /// <summary>The dependency type, for the transpiler.</summary>
    private static Type _dependencyType;

    // Watersheds' settings and layout, read on every call: it rebuilds its layout when a world's config loads.
    private static System.Func<int> _lookaheadDepth;
    private static System.Func<int> _smallPathBase, _largePathBase, _massivePathBase;
    private static System.Func<int> _largeFinalPrep, _massiveFinalPrep;
    private static System.Func<bool> _massiveBranching;

    /// <summary>
    /// Patches every scale's pathing executor when Watersheds is installed. Call before it generates anything.
    /// </summary>
    /// <param name="api">The game, for the mod list and the log.</param>
    public static void Install(ICoreAPI api)
    {
        Uninstall();
        if (!api.ModLoader.IsModEnabled(WatershedsCompatModSystem.WatershedsModId)) return;

        try
        {
            _dependencyType = WatershedsDependencies.PrepareDependencyType();
            _lookaheadDepth = WatershedsDependencies.Getter<int>(WatershedsDependencies.ConfigTypeName, "PATHING_LOOKAHEAD_DEPTH");
            _smallPathBase = WatershedsDependencies.Getter<int>(WatershedsDependencies.WorkUnitsTypeName, "SMALL_MAIN_STREAM_PATH_BASE");
            _largePathBase = WatershedsDependencies.Getter<int>(WatershedsDependencies.WorkUnitsTypeName, "LARGE_MAIN_STREAM_PATH_BASE");
            _massivePathBase = WatershedsDependencies.Getter<int>(WatershedsDependencies.WorkUnitsTypeName, "MASSIVE_MAIN_STREAM_PATH_BASE");
            _largeFinalPrep = WatershedsDependencies.Getter<int>(WatershedsDependencies.WorkUnitsTypeName, "LARGE_FINAL_PREPARATION");
            _massiveFinalPrep = WatershedsDependencies.Getter<int>(WatershedsDependencies.WorkUnitsTypeName, "MASSIVE_FINAL_PREPARATION");
            _massiveBranching = WatershedsDependencies.Getter<bool>(WatershedsDependencies.CrossScaleTypeName, "MassiveBranchingAvailable");
            if (_dependencyType == null || _lookaheadDepth == null || _smallPathBase == null || _largePathBase == null
                || _massivePathBase == null || _largeFinalPrep == null || _massiveFinalPrep == null
                || _massiveBranching == null)
            {
                Warn(api, "its scheduler no longer has the parts this mod expects");
                return;
            }
            _harmony = new Harmony(HarmonyId);
            foreach (string typeName in ExecutorTypeNames)
            {
                MethodInfo dependencies = AccessTools.DeclaredMethod(AccessTools.TypeByName(typeName),
                    "GetExtendedDependencies", [typeof(int), typeof(int), typeof(int)]);
                if (dependencies == null
                    || dependencies.ReturnType != typeof(IEnumerable<>).MakeGenericType(_dependencyType))
                {
                    Uninstall();
                    Warn(api, "its pathing no longer declares its dependencies the way this mod expects");
                    return;
                }

                _wrapped = 0;
                _harmony.Patch(dependencies, transpiler: new HarmonyMethod(typeof(WatershedsPathingReach), nameof(AddReach)));
                if (_wrapped == 0)
                {
                    Uninstall();
                    Warn(api, "its pathing no longer returns its dependencies where this mod expects");
                    return;
                }
            }
        }
        catch (Exception e)
        {
            Uninstall();
            Warn(api, "its pathing could not be patched: " + e.Message);
        }
    }

    /// <summary>Removes the patches. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
    }

    // ---------------------------------------------------------------- the patch

    /// <summary>
    /// Transpiler on a pathing executor's <c>GetExtendedDependencies(chunkX, chunkZ, targetWorkUnit)</c>: before
    /// every return, passes the dependencies and the arguments to <see cref="WithReach{TDependency}"/>.
    /// </summary>
    /// <param name="instructions">The method's body.</param>
    private static IEnumerable<CodeInstruction> AddReach(IEnumerable<CodeInstruction> instructions) =>
        WatershedsDependencies.PassReturnsThrough(instructions,
            AccessTools.Method(typeof(WatershedsPathingReach), nameof(WithReach)).MakeGenericMethod(_dependencyType),
            () => _wrapped++);

    /// <summary>
    /// Watersheds' dependencies for a work unit, followed, at the first pathing unit of a scale, by the chunks that
    /// pathing will read (see the class remarks).
    /// </summary>
    /// <typeparam name="TDependency">Watersheds' dependency struct.</typeparam>
    /// <param name="own">Watersheds' dependencies.</param>
    /// <param name="chunkX">The chunk's X, at its scale.</param>
    /// <param name="chunkZ">The chunk's Z, at its scale.</param>
    /// <param name="targetWorkUnit">The work unit the chunk is to run.</param>
    private static IEnumerable<TDependency> WithReach<TDependency>(
        IEnumerable<TDependency> own, int chunkX, int chunkZ, int targetWorkUnit)
    {
        int radius = Math.Max(_lookaheadDepth() - 1, 0);
        int massivePathBase = _massivePathBase();
        if (targetWorkUnit == _smallPathBase())
        {
            bool massive = _massiveBranching();
            return Reach<TDependency>(own, chunkX, chunkZ, radius, targetWorkUnit - 1,
                SmallPerLargeShift, _largeFinalPrep(),
                massive ? SmallPerMassiveShift : -1, massive ? _massiveFinalPrep() : -1);
        }
        if (targetWorkUnit == _largePathBase())
        {
            bool massive = _massiveBranching();
            return Reach<TDependency>(own, chunkX, chunkZ, radius, targetWorkUnit - 1,
                massive ? LargePerMassiveShift : -1, massive ? _massiveFinalPrep() : -1, -1, -1);
        }
        if (massivePathBase >= 0 && targetWorkUnit == massivePathBase)
            return Reach<TDependency>(own, chunkX, chunkZ, radius, targetWorkUnit - 1, -1, -1, -1, -1);
        return own;
    }

    /// <summary>
    /// <paramref name="own"/>, then the chunks of the diamond of <paramref name="radius"/> around the chunk (beyond
    /// its cardinal neighbours, which the scheduler already waits for) at <paramref name="ringUnit"/>, then up to two
    /// coarser scales' chunks above the diamond at their units.
    /// </summary>
    /// <typeparam name="TDependency">Watersheds' dependency struct.</typeparam>
    /// <param name="own">Watersheds' dependencies.</param>
    /// <param name="chunkX">The chunk's X, at its scale.</param>
    /// <param name="chunkZ">The chunk's Z, at its scale.</param>
    /// <param name="radius">The diamond's radius, in chunks.</param>
    /// <param name="ringUnit">The work unit the diamond's chunks must have finished.</param>
    /// <param name="firstParentShift">Chunks per first coarser chunk as a power of two; negative for none.</param>
    /// <param name="firstParentUnit">The work unit the first coarser chunks must have finished.</param>
    /// <param name="secondParentShift">Chunks per second coarser chunk as a power of two; negative for none.</param>
    /// <param name="secondParentUnit">The work unit the second coarser chunks must have finished.</param>
    private static IEnumerable<TDependency> Reach<TDependency>(IEnumerable<TDependency> own, int chunkX, int chunkZ,
        int radius, int ringUnit, int firstParentShift, int firstParentUnit, int secondParentShift,
        int secondParentUnit)
    {
        System.Func<int, int, int, TDependency> create = WatershedsDependencies.Factory<TDependency>.Create;
        foreach (TDependency dependency in own) yield return dependency;

        for (int dx = -radius; dx <= radius; dx++)
        {
            int halfHeight = radius - Math.Abs(dx);
            for (int dz = -halfHeight; dz <= halfHeight; dz++)
                if (Math.Abs(dx) + Math.Abs(dz) > 1)
                    yield return create(chunkX + dx, chunkZ + dz, ringUnit);
        }

        if (firstParentShift >= 0)
            foreach ((int x, int z) in ParentsOfDiamond(chunkX, chunkZ, radius, firstParentShift))
                yield return create(x, z, firstParentUnit);
        if (secondParentShift >= 0)
            foreach ((int x, int z) in ParentsOfDiamond(chunkX, chunkZ, radius, secondParentShift))
                yield return create(x, z, secondParentUnit);
    }

    /// <summary>
    /// Each coarser chunk (<paramref name="shift"/>: chunks per coarser chunk as a power of two) above at least one
    /// chunk of the diamond of <paramref name="radius"/> around (<paramref name="chunkX"/>, <paramref name="chunkZ"/>),
    /// once. Watersheds' chunk coordinates are never negative, so a shift is its division.
    /// </summary>
    /// <param name="chunkX">The diamond's centre X.</param>
    /// <param name="chunkZ">The diamond's centre Z.</param>
    /// <param name="radius">The diamond's radius.</param>
    /// <param name="shift">Chunks per coarser chunk, as a power of two.</param>
    private static IEnumerable<(int X, int Z)> ParentsOfDiamond(int chunkX, int chunkZ, int radius, int shift)
    {
        int ownColumn = chunkX >> shift;
        for (int column = (chunkX - radius) >> shift; column <= (chunkX + radius) >> shift; column++)
        {
            // The diamond is tallest in this coarser column at the column's fine X nearest the centre.
            int nearestX = column < ownColumn ? ((column + 1) << shift) - 1
                         : column > ownColumn ? column << shift
                         : chunkX;
            int halfHeight = radius - Math.Abs(nearestX - chunkX);
            for (int row = (chunkZ - halfHeight) >> shift; row <= (chunkZ + halfHeight) >> shift; row++)
                yield return (column, row);
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Logs that stream paths stay order-dependent, and why.</summary>
    private static void Warn(ICoreAPI api, string reason) =>
        api.Logger.Warning(
            "[{0}] Algernon's Watersheds: {1}, so its stream paths may differ between two generations of one world. " +
            "Update this mod.", WatershedsCompatModSystem.ModId, reason);
}
