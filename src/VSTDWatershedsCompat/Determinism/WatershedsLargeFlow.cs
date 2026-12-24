using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Common;

namespace VSTDWatershedsCompat.Determinism;

/// <summary>
/// Makes Algernon's Watersheds spread water over its large chunks the same way whatever order its workers run in.
/// </summary>
/// <remarks>
/// <para>Watersheds accumulates a chunk's water over iterations, one work unit each: iteration k is the chunk's flow at
/// k - 1 plus its four neighbours' inflow at k - 1. The scheduler starts iteration k only once the neighbours have
/// finished k - 1 (<c>ScaleStageExecutorBase.GetRequiredNeighborWorkUnit</c>). Small chunks do this
/// (<c>SmallWaterFlowStages</c>). Large chunks in 7.0.6 compute every iteration in their first flow work unit, each from
/// the neighbours' <em>same</em> iteration (<c>LargeWaterFlowStages.CalculateFlowStageIteration</c>), which a neighbour
/// has only if a worker reached it first; otherwise it counts as carrying nothing. Large-chunk flow, and the streams
/// pathed down it, depended on worker order.</para>
///
/// <para>This gives large chunks the small chunks' scheme, Watersheds' code still doing the arithmetic:</para>
/// <list type="bullet">
/// <item>Each large flow work unit computes only its own iteration, <see cref="FirstFlowIteration"/> plus its index in
/// the flow block. Iterations 0 and 1 remain the drain pressure stage's. (A prefix on the executor records the
/// iteration; a prefix on <c>TryIterateFlowStage</c>, which recurses down from the last iteration, starts there.)</item>
/// <item>An iteration reads the neighbours at the previous iteration, which the scheduler guarantees. (A transpiler
/// subtracts one from the iteration <c>CalculateFlowStageIteration</c> passes to
/// <c>WaterFlowCalculator.CalculateCardinalInflow</c>.)</item>
/// </list>
///
/// <para>All patches install or none: either half alone stays order-dependent. If they no longer fit, the world
/// generates as Watersheds has it and the log warns. Chunks stored before keep their flow.</para>
/// </remarks>
public static class WatershedsLargeFlow
{
    /// <summary>Owns the patches, so <see cref="Uninstall"/> removes only these.</summary>
    private const string HarmonyId = WatershedsCompatModSystem.ModId + ".watersheds-large-flow";

    private const string ExecutorTypeName =
        "Watersheds.WorldGen.WatershedGenerationPipeline.WaterFlowStages.Large.LargeWaterFlowExecutor";

    private const string StageTypeName =
        "Watersheds.WorldGen.WatershedGenerationPipeline.WaterFlowStages.Large.LargeWaterFlowStages";

    private const string CalculatorTypeName =
        "Watersheds.WorldGen.WatershedGenerationPipeline.WaterFlowStages.WaterFlowCalculator";

    private const string DefinitionsTypeName =
        "Watersheds.WorldGen.WatershedGenerationPipeline.WorkQueue.WorkUnitDefinitions";

    /// <summary>The iteration a chunk's first flow work unit computes; iterations 0 and 1 come from drain pressure.</summary>
    private const int FirstFlowIteration = 2;

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>
    /// Reads <c>WorkUnitDefinitions.LARGE_WATER_FLOW_BASE</c>, the large chunks' first flow work unit. Read on each
    /// work unit: Watersheds rebuilds its work unit layout when its config changes.
    /// </summary>
    private static Func<int> _flowBase;

    /// <summary>
    /// Inflow calls shifted by the transpiler during the <see cref="Harmony.Patch"/> in progress, which runs it
    /// synchronously on the installing thread.
    /// </summary>
    private static int _shifted;

    /// <summary>
    /// The iteration the large flow work unit running on this thread computes, or 0 outside one (no work unit
    /// computes iteration 0).
    /// </summary>
    [ThreadStatic]
    private static int _iterationOfWorkUnit;

    /// <summary>
    /// Patches Watersheds' large-chunk water flow when Watersheds is installed. Call before it generates anything.
    /// </summary>
    /// <param name="api">The game, for the mod list and the log.</param>
    public static void Install(ICoreAPI api)
    {
        Uninstall();
        if (!api.ModLoader.IsModEnabled(WatershedsCompatModSystem.WatershedsModId)) return;

        try
        {
            // Declared on these types only: the executor also inherits Execute's six-argument overload.
            Type executor = AccessTools.TypeByName(ExecutorTypeName);
            Type stage = AccessTools.TypeByName(StageTypeName);
            MethodInfo execute = executor == null ? null : AccessTools.DeclaredMethod(executor, "Execute");
            MethodInfo iterate = stage == null ? null : AccessTools.DeclaredMethod(stage, "TryIterateFlowStage");
            MethodInfo calculate = stage == null ? null : AccessTools.DeclaredMethod(stage, "CalculateFlowStageIteration");
            PropertyInfo flowBase = AccessTools.TypeByName(DefinitionsTypeName) is { } definitions
                ? AccessTools.Property(definitions, "LARGE_WATER_FLOW_BASE")
                : null;
            if (AccessTools.TypeByName(CalculatorTypeName) == null || flowBase?.GetMethod == null
                || !HasIntParameter(execute, "workUnit") || !HasIntParameter(iterate, "flowStageIndexGoal")
                || calculate == null)
            {
                Warn(api, "its large-chunk water flow is no longer shaped the way this mod expects");
                return;
            }

            _flowBase = (Func<int>)flowBase.GetMethod.CreateDelegate(typeof(Func<int>));
            _harmony = new Harmony(HarmonyId);

            _shifted = 0;
            _harmony.Patch(calculate, transpiler: Method(nameof(ReadPreviousIteration)));
            if (_shifted != 1)
            {
                Uninstall();
                Warn(api, $"its large-chunk water flow reads its neighbours in {_shifted} places, not one");
                return;
            }

            _harmony.Patch(iterate, prefix: Method(nameof(StartAtWorkUnitIteration)));
            _harmony.Patch(execute, prefix: Method(nameof(BeforeFlowWorkUnit)), finalizer: Method(nameof(AfterFlowWorkUnit)));
        }
        catch (Exception e)
        {
            Uninstall();
            Warn(api, "its large-chunk water flow could not be patched: " + e.Message);
        }
    }

    /// <summary>Removes the patches. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
    }

    // ---------------------------------------------------------------- the patches

    /// <summary>
    /// Prefix on <c>LargeWaterFlowExecutor.Execute</c>: notes the iteration this work unit computes, keeping
    /// whatever an enclosing work unit on this thread noted, for <see cref="AfterFlowWorkUnit"/> to put back.
    /// </summary>
    /// <param name="workUnit">The work unit being executed, one of the large chunks' flow block.</param>
    /// <param name="__state">The enclosing work unit's iteration.</param>
    private static void BeforeFlowWorkUnit(int workUnit, out int __state)
    {
        __state = _iterationOfWorkUnit;
        _iterationOfWorkUnit = FirstFlowIteration + workUnit - _flowBase();
    }

    /// <summary>
    /// Finalizer on <c>LargeWaterFlowExecutor.Execute</c>: puts back the enclosing work unit's iteration, whether
    /// the work unit returned or threw (a void finalizer lets the exception go on).
    /// </summary>
    /// <param name="__state">The enclosing work unit's iteration.</param>
    private static void AfterFlowWorkUnit(int __state) => _iterationOfWorkUnit = __state;

    /// <summary>
    /// Prefix on <c>LargeWaterFlowStages.TryIterateFlowStage</c>: inside a flow work unit, computes no iteration
    /// past the work unit's own. Watersheds asks for the last iteration and recurses down from it; the earlier
    /// iterations are then already there, computed by the earlier work units.
    /// </summary>
    /// <param name="flowStageIndexGoal">The iteration asked for.</param>
    private static void StartAtWorkUnitIteration(ref int flowStageIndexGoal)
    {
        int limit = _iterationOfWorkUnit;
        if (limit > 0 && flowStageIndexGoal > limit) flowStageIndexGoal = limit;
    }

    /// <summary>
    /// Transpiler on <c>LargeWaterFlowStages.CalculateFlowStageIteration</c>: takes one off the iteration handed
    /// to <c>WaterFlowCalculator.CalculateCardinalInflow</c>, so iteration k reads the neighbours at k - 1. The
    /// iteration is that call's last argument, on top of the stack just before it.
    /// </summary>
    /// <param name="instructions">The method's body.</param>
    private static IEnumerable<CodeInstruction> ReadPreviousIteration(IEnumerable<CodeInstruction> instructions)
    {
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.operand is MethodInfo { Name: "CalculateCardinalInflow" } called
                && called.DeclaringType?.FullName == CalculatorTypeName)
            {
                // Labels move to the inserted code, so a branch to the call still subtracts.
                var one = new CodeInstruction(OpCodes.Ldc_I4_1);
                one.labels.AddRange(instruction.labels);
                instruction.labels.Clear();
                yield return one;
                yield return new CodeInstruction(OpCodes.Sub);
                _shifted++;
            }
            yield return instruction;
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Whether <paramref name="method"/> exists and takes an int named <paramref name="name"/>.</summary>
    private static bool HasIntParameter(MethodInfo method, string name) =>
        method != null && method.GetParameters().Any(p => p.Name == name && p.ParameterType == typeof(int));

    /// <summary>One of this class's patch methods, for Harmony.</summary>
    private static HarmonyMethod Method(string name) => new(typeof(WatershedsLargeFlow), name);

    /// <summary>Logs that the large flow stays order-dependent, and why.</summary>
    private static void Warn(ICoreAPI api, string reason) =>
        api.Logger.Warning(
            "[{0}] Algernon's Watersheds: {1}, so its large streams may differ between two generations of one " +
            "world. Update this mod.", WatershedsCompatModSystem.ModId, reason);
}
