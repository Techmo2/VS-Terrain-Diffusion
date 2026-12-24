using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;

namespace VSTDWatershedsCompat.Determinism;

/// <summary>
/// Makes Algernon's Watersheds' validation work units wait for every chunk the deterministic validation
/// (<see cref="WatershedsValidation"/>) reads.
/// </summary>
/// <remarks>
/// <para>Watersheds starts a chunk's first validation unit once its validation apron (chunks within
/// <c>2 x MaxStreamLength + 2</c>, where streams through it can come from) has finished pathing and the coarser chunks
/// above its paths have finished validating. That covers every stream meeting a stream through the chunk. Validation
/// reads further:</para>
/// <list type="bullet">
/// <item>a stronger stream is validated first, reading the streams meeting it and its coarser chunks;</item>
/// <item>a chain depth reads the weaker streams meeting each stream of the chain, a few levels deep.</item>
/// </list>
/// <para>This plans those reads as <see cref="WatershedsValidation"/> makes them, over the paths as pathed (a superset
/// of the paths as they stand), and adds them to the first validation unit's dependencies: each stream's drain chunk,
/// cardinal neighbours and validation apron at the scale's last pathing unit, and the coarser chunks (each with its
/// influence diamond) above the validated streams' paths at their last validation unit.</para>
///
/// <para>Planning reads streams whose surroundings may not have finished pathing. Those are read only once their apron
/// has been requested: plan with what is readable, request the aprons of streams it could not look around, replan,
/// until a plan reads nothing unreadable. Sound because the scheduler checks each dependency as yielded and runs a
/// chunk only after a full enumeration finds nothing missing (<see cref="WatershedsDependencies"/>).</para>
/// </remarks>
public static class WatershedsValidationReach
{
    /// <summary>Owns the patches, so <see cref="Uninstall"/> removes only these.</summary>
    private const string HarmonyId = WatershedsCompatModSystem.ModId + ".watersheds-validation-reach";

    /// <summary>Watersheds' validation executors, one per scale, by full name.</summary>
    private static readonly string[] ExecutorTypeNames =
    [
        "Watersheds.WorldGen.WatershedGenerationPipeline.MainStreamValidationStages.Small.SmallMainStreamValidationExecutor",
        "Watersheds.WorldGen.WatershedGenerationPipeline.MainStreamValidationStages.Large.LargeMainStreamValidationExecutor",
        "Watersheds.WorldGen.WatershedGenerationPipeline.MainStreamValidationStages.Massive.MassiveMainStreamValidationExecutor",
    ];

    /// <summary>Watersheds' validation apron, whose dependencies it prunes to the chunks streams can reach from.</summary>
    private const string ApronTypeName = "Watersheds.WorldGen.WatershedGenerationPipeline.WorkQueue.ValidationApronGeometry";

    /// <summary>The four cardinal steps.</summary>
    private static readonly (int X, int Z)[] Cardinals = [(0, -1), (1, 0), (0, 1), (-1, 0)];

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>Returns rewritten by the transpiler during the <see cref="Harmony.Patch"/> in progress.</summary>
    private static int _wrapped;

    /// <summary>The dependency type, for the transpiler.</summary>
    private static Type _dependencyType;

    /// <summary>The scales and Watersheds' settings, from <see cref="WatershedsValidation"/>; null while off.</summary>
    private static volatile WatershedsStreamScale[] _scales;

    /// <inheritdoc cref="_scales"/>
    private static volatile WatershedsValidationRules _rules;

    /// <summary>Watersheds' pruned validation apron of a chunk: (chunk X, chunk Z, scale, work unit) to the
    /// dependencies as (X, Z, work unit).</summary>
    private static System.Func<int, int, int, int, IEnumerable<(int X, int Z, int Unit)>> _prunedApron;

    /// <summary>
    /// Patches every scale's validation executor. Called by <see cref="WatershedsValidation.Install"/>.
    /// </summary>
    /// <returns>Whether every executor was patched; nothing is left patched otherwise.</returns>
    internal static bool Install(ICoreAPI api, WatershedsStreamScale[] scales, WatershedsValidationRules rules)
    {
        Uninstall();
        _dependencyType = WatershedsDependencies.PrepareDependencyType();
        _prunedApron = PrepareApron(_dependencyType);
        if (_dependencyType == null || _prunedApron == null) return false;
        _scales = scales;
        _rules = rules;

        _harmony = new Harmony(HarmonyId);
        foreach (string typeName in ExecutorTypeNames)
        {
            MethodInfo dependencies = AccessTools.DeclaredMethod(AccessTools.TypeByName(typeName),
                "GetExtendedDependencies", [typeof(int), typeof(int), typeof(int)]);
            if (dependencies == null || dependencies.ReturnType != typeof(IEnumerable<>).MakeGenericType(_dependencyType))
            {
                Uninstall();
                return false;
            }

            _wrapped = 0;
            _harmony.Patch(dependencies, transpiler: new HarmonyMethod(typeof(WatershedsValidationReach), nameof(AddReach)));
            if (_wrapped == 0)
            {
                Uninstall();
                return false;
            }
        }
        return true;
    }

    /// <summary>Removes the patches. Safe to call when nothing is installed.</summary>
    internal static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        _scales = null;
        _rules = null;
    }

    // ---------------------------------------------------------------- the patch

    /// <summary>
    /// Transpiler on a validation executor's <c>GetExtendedDependencies(chunkX, chunkZ, targetWorkUnit)</c>:
    /// before every return, passes the dependencies and the arguments to <see cref="WithReach{TDependency}"/>.
    /// </summary>
    private static IEnumerable<CodeInstruction> AddReach(IEnumerable<CodeInstruction> instructions) =>
        WatershedsDependencies.PassReturnsThrough(instructions,
            AccessTools.Method(typeof(WatershedsValidationReach), nameof(WithReach)).MakeGenericMethod(_dependencyType),
            () => _wrapped++);

    /// <summary>
    /// Watersheds' dependencies for a work unit, followed, at the first validation unit of a scale, by what the
    /// validation will read (see the class remarks).
    /// </summary>
    /// <typeparam name="TDependency">Watersheds' dependency struct.</typeparam>
    private static IEnumerable<TDependency> WithReach<TDependency>(IEnumerable<TDependency> own, int chunkX, int chunkZ,
        int targetWorkUnit)
    {
        WatershedsStreamScale[] scales = _scales;
        WatershedsValidationRules rules = _rules;
        int scale = rules?.ScaleValidatedAt(targetWorkUnit) ?? -1;
        return scale < 0 || scales == null ? own : Reach(own, scales[scale], rules, chunkX, chunkZ);
    }

    /// <summary><paramref name="own"/>, then the plan's dependencies, as they are planned.</summary>
    private static IEnumerable<TDependency> Reach<TDependency>(IEnumerable<TDependency> own, WatershedsStreamScale scale,
        WatershedsValidationRules rules, int chunkX, int chunkZ)
    {
        foreach (TDependency dependency in own) yield return dependency;

        object storage = rules.Storage();
        if (storage == null) yield break;
        System.Func<int, int, int, TDependency> create = WatershedsDependencies.Factory<TDependency>.Create;
        foreach ((int x, int z, int unit) in Plan(scale, rules, storage, chunkX, chunkZ))
            yield return create(x, z, unit);
    }

    // ---------------------------------------------------------------- the plan

    /// <summary>
    /// What validating the streams through a chunk reads beyond what Watersheds waits for, as (X, Z, work unit),
    /// each once, yielded as soon as it is known (see the class remarks).
    /// </summary>
    private static IEnumerable<(int X, int Z, int Unit)> Plan(WatershedsStreamScale scale, WatershedsValidationRules rules,
        object storage, int chunkX, int chunkZ)
    {
        var ready = new HashSet<(int X, int Z)>();
        var graph = new PathedStreamGraph(scale, storage, rules.Buffer, rules.MinLength(scale.Index), rules.MaxLength,
            stream => ready.Contains(stream.Drain));
        var emitted = new HashSet<(int X, int Z, int Unit)>();
        int chainLimit = rules.ChainDepth;
        int lastPathing = rules.LastPathingUnit(scale.Index);

        // The streams through the chunk: Watersheds' own apron covers everything meeting them.
        var roots = new List<PathedStream>();
        foreach ((int X, int Z) drain in graph.PathsThrough((chunkX, chunkZ)))
        {
            if (graph.Stream(drain) is not { } stream || stream.Length < graph.MinLength) continue;
            roots.Add(stream);
            ready.Add(stream.Drain);
        }
        if (roots.Count == 0) yield break;

        List<PathedStream> validated;
        while (true)
        {
            validated = Validated(graph, roots, chainLimit);
            if (graph.Blocked.Count == 0) break;

            PathedStream[] blocked = graph.Blocked.ToArray();
            graph.ForgetDecisions();
            foreach (PathedStream stream in blocked)
            {
                ready.Add(stream.Drain);
                foreach ((int X, int Z, int Unit) dependency in Surroundings(scale, stream.Drain, lastPathing))
                    if (emitted.Add(dependency)) yield return dependency;
            }
        }

        // The roots' coarser chunks are Watersheds' own dependencies.
        for (int i = roots.Count; i < validated.Count; i++)
            foreach ((int X, int Z, int Unit) dependency in CoarserChunks(scale, rules, validated[i]))
                if (emitted.Add(dependency)) yield return dependency;
    }

    /// <summary>
    /// The streams validating <paramref name="roots"/> validates, roots first, as far as what is ready shows: each
    /// stream's stronger streams that do not head a chain at the limit (one that does overrides without
    /// validating anything). Once a read is blocked, the rest of the pass only finds more blocked reads, so it adds
    /// no stream on an answer that may change.
    /// </summary>
    private static List<PathedStream> Validated(PathedStreamGraph graph, List<PathedStream> roots, int chainLimit)
    {
        var order = new List<PathedStream>(roots);
        var seen = new HashSet<(int X, int Z)>();
        foreach (PathedStream root in roots) seen.Add(root.Drain);

        for (int i = 0; i < order.Count; i++)
        {
            foreach (PathedStream stronger in graph.StrongerThan(order[i]))
            {
                int depth = graph.ChainDepth(stronger, chainLimit);
                if (graph.Blocked.Count == 0 && depth < chainLimit && seen.Add(stronger.Drain)) order.Add(stronger);
            }
        }
        return order;
    }

    /// <summary>
    /// What must have finished pathing before the streams meeting the stream draining at <paramref name="drain"/>
    /// are known: its drain chunk and cardinal neighbours, and its validation apron, at the last pathing unit.
    /// </summary>
    private static IEnumerable<(int X, int Z, int Unit)> Surroundings(WatershedsStreamScale scale, (int X, int Z) drain,
        int lastPathing)
    {
        yield return (drain.X, drain.Z, lastPathing);
        foreach ((int dx, int dz) in Cardinals) yield return (drain.X + dx, drain.Z + dz, lastPathing);
        foreach ((int X, int Z, int Unit) dependency in _prunedApron(drain.X, drain.Z, scale.Index, lastPathing))
            yield return dependency;
    }

    /// <summary>
    /// The coarser chunks validating <paramref name="stream"/> reads, as Watersheds asks for those of the streams
    /// through a chunk: above each chunk of its path, with the influence diamond around it, at the coarser scale's
    /// last validation unit (large chunks above small streams, massive ones above both when massive streams are
    /// on). Watersheds' coordinates are never negative, so halving is its integer division.
    /// </summary>
    private static IEnumerable<(int X, int Z, int Unit)> CoarserChunks(WatershedsStreamScale scale,
        WatershedsValidationRules rules, PathedStream stream)
    {
        if (scale.Index == WatershedsStreamScale.Massive) yield break;
        int lastLarge = rules.LastValidationUnit(WatershedsStreamScale.Large);
        int lastMassive = rules.LastValidationUnit(WatershedsStreamScale.Massive);
        (sbyte Dx, sbyte Dz)[] diamond = rules.InfluenceDiamond;

        foreach ((int x, int z) in stream.Path)
        {
            (int X, int Z) up = (x / 2, z / 2);
            if (scale.Index == WatershedsStreamScale.Small)
            {
                foreach ((int X, int Z, int Unit) dependency in WithDiamond(up, diamond, lastLarge)) yield return dependency;
                up = (up.X / 2, up.Z / 2);
            }
            if (lastMassive >= 0)
                foreach ((int X, int Z, int Unit) dependency in WithDiamond(up, diamond, lastMassive)) yield return dependency;
        }
    }

    /// <summary>A chunk and the influence diamond around it, at a work unit.</summary>
    private static IEnumerable<(int X, int Z, int Unit)> WithDiamond((int X, int Z) centre, (sbyte Dx, sbyte Dz)[] diamond,
        int unit)
    {
        yield return (centre.X, centre.Z, unit);
        foreach ((sbyte dx, sbyte dz) in diamond) yield return (centre.X + dx, centre.Z + dz, unit);
    }

    // ---------------------------------------------------------------- building

    /// <summary>
    /// Compiles a call of Watersheds' <c>ValidationApronGeometry.PrunedApronDependencies(chunkX, chunkZ, scale,
    /// requiredWorkUnit)</c>, its dependencies read as (X, Z, work unit); null when it is not there in that shape.
    /// </summary>
    private static System.Func<int, int, int, int, IEnumerable<(int X, int Z, int Unit)>> PrepareApron(Type dependencyType)
    {
        Type apron = AccessTools.TypeByName(ApronTypeName);
        Type chunkScale = AccessTools.TypeByName("Watersheds.WorldGen.ChunkScale");
        MethodInfo pruned = apron == null || chunkScale == null || dependencyType == null
            ? null
            : AccessTools.Method(apron, "PrunedApronDependencies", [typeof(int), typeof(int), chunkScale, typeof(int)]);
        FieldInfo x = AccessTools.Field(dependencyType, "ChunkX"), z = AccessTools.Field(dependencyType, "ChunkZ"),
                  unit = AccessTools.Field(dependencyType, "RequiredWorkUnit");
        if (pruned == null || x == null || z == null || unit == null
            || pruned.ReturnType != typeof(IEnumerable<>).MakeGenericType(dependencyType))
            return null;

        ParameterExpression chunkX = Expression.Parameter(typeof(int)), chunkZ = Expression.Parameter(typeof(int)),
                            scale = Expression.Parameter(typeof(int)), workUnit = Expression.Parameter(typeof(int)),
                            dependency = Expression.Parameter(dependencyType);
        ConstructorInfo triple = typeof(ValueTuple<int, int, int>).GetConstructor([typeof(int), typeof(int), typeof(int)]);
        Delegate read = Expression.Lambda(Expression.New(triple, Expression.Field(dependency, x),
            Expression.Field(dependency, z), Expression.Field(dependency, unit)), dependency).Compile();
        MethodInfo readAll = AccessTools.Method(typeof(WatershedsValidationReach), nameof(ReadAll)).MakeGenericMethod(dependencyType);
        return Expression.Lambda<System.Func<int, int, int, int, IEnumerable<(int, int, int)>>>(
            Expression.Call(readAll,
                Expression.Call(pruned, chunkX, chunkZ, Expression.Convert(scale, chunkScale), workUnit),
                Expression.Constant(read)),
            chunkX, chunkZ, scale, workUnit).Compile();
    }

    /// <summary>Reads Watersheds' dependencies as (X, Z, work unit).</summary>
    private static IEnumerable<(int X, int Z, int Unit)> ReadAll<TDependency>(IEnumerable<TDependency> dependencies,
        System.Func<TDependency, (int, int, int)> read)
    {
        foreach (TDependency dependency in dependencies) yield return read(dependency);
    }
}
