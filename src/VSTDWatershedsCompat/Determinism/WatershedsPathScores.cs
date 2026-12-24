using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.ExceptionServices;
using HarmonyLib;
using Vintagestory.API.Common;

namespace VSTDWatershedsCompat.Determinism;

/// <summary>
/// Makes Algernon's Watersheds path each stream the same way whichever other stream reached a chunk first.
/// </summary>
/// <remarks>
/// <para>Watersheds paths a stream upstream one chunk per iteration, choosing among inflowing neighbours by a
/// lookahead score: flow weighted by alignment with the drain, plus the best score a few chunks beyond
/// (<c>MainStreamPathingStage.EvaluatePathWithLookahead</c>). Scores are memoised on the scale's pathing object
/// (<c>pathScoreCache</c>), keyed by candidate, depth and iteration, shared by all streams and workers and never
/// cleared. A score also depends on the stream (drain, previous chunk, chunks already on the path), so the first
/// stream to score a chunk decided it for the rest, and paths depended on worker order.</para>
///
/// <para>Each step (one <c>IterateStreamStartingOnThisChunk</c> call, the only pathing entry) runs on the worker's own
/// pathing object with an emptied score cache, so it scores as if its stream were alone. Within a step, exploration
/// order is fixed (candidates by flow, then coordinates). The objects otherwise hold only the world generator,
/// copied each step, and a parent-cell cache that rebuilds identically.</para>
///
/// <para>Patches sit on the scales' non-generic pathing classes. The scoring is a method of their generic base, whose
/// shared compiled code drops Harmony patches after tiered recompilation.</para>
/// </remarks>
public static class WatershedsPathScores
{
    /// <summary>Owns the patches, so <see cref="Uninstall"/> removes only these.</summary>
    private const string HarmonyId = WatershedsCompatModSystem.ModId + ".watersheds-path-scores";

    /// <summary>Watersheds' pathing classes, one per scale, by full name.</summary>
    private static readonly string[] PathingTypeNames =
    [
        "Watersheds.WorldGen.WatershedGenerationPipeline.PathingStages.Small.SmallMainStreamPathingGeneration",
        "Watersheds.WorldGen.WatershedGenerationPipeline.PathingStages.Large.LargeMainStreamPathingGeneration",
        "Watersheds.WorldGen.WatershedGenerationPipeline.PathingStages.Massive.MassiveMainStreamPathingGeneration",
    ];

    /// <summary>The method a step runs in.</summary>
    private const string StepMethodName = "IterateStreamStartingOnThisChunk";

    /// <summary>The shared score cache's field, and the world generator's.</summary>
    private const string CacheFieldName = "pathScoreCache", GeneratorFieldName = "watershedGeneration";

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>Each patched class's step method and fields, by class; replaced whole at install.</summary>
    private static volatile Dictionary<Type, PathingClass> _classes = new();

    /// <summary>This worker's own pathing object of each class.</summary>
    [ThreadStatic]
    private static Dictionary<Type, object> _ownObjects;

    /// <summary>Whether this thread is running a step on its own pathing object (so the patch lets it through).</summary>
    [ThreadStatic]
    private static bool _onOwnObject;

    /// <summary>
    /// Patches every scale's pathing class when Watersheds is installed. Call before it generates anything.
    /// </summary>
    /// <param name="api">The game, for the mod list and the log.</param>
    public static void Install(ICoreAPI api)
    {
        Uninstall();
        if (!api.ModLoader.IsModEnabled(WatershedsCompatModSystem.WatershedsModId)) return;

        try
        {
            var found = new Dictionary<Type, PathingClass>();
            foreach (string typeName in PathingTypeNames)
            {
                Type type = AccessTools.TypeByName(typeName);
                MethodInfo step = type == null ? null : AccessTools.DeclaredMethod(type, StepMethodName);
                FieldInfo cache = type == null ? null : AccessTools.Field(type, CacheFieldName);
                FieldInfo generator = type == null ? null : AccessTools.Field(type, GeneratorFieldName);
                if (step == null || step.ReturnType != typeof(bool) || cache == null
                    || !typeof(IDictionary).IsAssignableFrom(cache.FieldType) || generator == null
                    || type.GetConstructor(Type.EmptyTypes) == null)
                {
                    Warn(api, "its stream pathing no longer has the parts this mod expects");
                    return;
                }
                found[type] = new PathingClass(step, cache, generator);
            }

            _classes = found;
            _harmony = new Harmony(HarmonyId);
            foreach (PathingClass pathing in found.Values)
                _harmony.Patch(pathing.Step, prefix: new HarmonyMethod(typeof(WatershedsPathScores), nameof(StepOnOwnObject)));
        }
        catch (Exception e)
        {
            Uninstall();
            Warn(api, "its stream pathing could not be patched: " + e.Message);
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
    /// Prefix on a pathing class's step: runs the step on this worker's own pathing object, its score cache emptied
    /// and its generator set to the shared object's, in place of the shared object. Lets the step through when it
    /// already runs on the worker's own object.
    /// </summary>
    /// <param name="__instance">The shared pathing object.</param>
    /// <param name="__args">The step's arguments: chunk X, chunk Z, iteration, chunk.</param>
    /// <param name="__result">The step's result, from the worker's own object.</param>
    /// <returns>Whether to run the step on <paramref name="__instance"/>: only on the worker's own object.</returns>
    private static bool StepOnOwnObject(object __instance, object[] __args, ref bool __result)
    {
        if (_onOwnObject) return true;

        Type type = __instance.GetType();
        if (!_classes.TryGetValue(type, out PathingClass pathing)) return true; // a subclass this fix does not know

        _ownObjects ??= new Dictionary<Type, object>();
        if (!_ownObjects.TryGetValue(type, out object own))
            _ownObjects[type] = own = Activator.CreateInstance(type);
        ((IDictionary)pathing.Cache.GetValue(own))!.Clear();
        pathing.Generator.SetValue(own, pathing.Generator.GetValue(__instance));

        _onOwnObject = true;
        try
        {
            __result = (bool)pathing.Step.Invoke(own, __args)!;
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            // Watersheds' own failure handling expects its own exception, not the reflection wrapper.
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
        }
        finally
        {
            _onOwnObject = false;
        }
        return false;
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>A pathing class's step method, score cache field and world generator field.</summary>
    private sealed record PathingClass(MethodInfo Step, FieldInfo Cache, FieldInfo Generator);

    /// <summary>Logs that stream paths stay order-dependent, and why.</summary>
    private static void Warn(ICoreAPI api, string reason) =>
        api.Logger.Warning(
            "[{0}] Algernon's Watersheds: {1}, so its stream paths may differ between two generations of one world. " +
            "Update this mod.", WatershedsCompatModSystem.ModId, reason);
}
