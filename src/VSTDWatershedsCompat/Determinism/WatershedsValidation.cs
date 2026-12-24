using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;

namespace VSTDWatershedsCompat.Determinism;

/// <summary>
/// Makes Algernon's Watersheds settle each stream's conflicts the same way whichever streams its workers settled
/// first.
/// </summary>
/// <remarks>
/// <para><b>Watersheds.</b> After pathing, each chunk's validation unit validates every stream pathed through it
/// (<c>TryCompleteStage</c>). A stream W is checked against coarser scales, then against same-scale streams whose paths
/// come within its buffer (<c>FindConflictingStreams</c>); the stronger ones decide it
/// (<c>ResolveConflictsAndFinalize</c>; <c>ValidateStreamSystemAgainstConflicts</c> at the massive scale):</para>
/// <list type="number">
/// <item>a stronger stream heading a conflict chain <c>StreamConflictChainDepth</c> deep overrides W outright;</item>
/// <item>otherwise each stronger stream is validated in turn; the first that still meets and beats W truncates it
/// before its buffer (W is revalidated) or, if too little would remain, overrides it;</item>
/// <item>a stream nothing stronger stops is valid and cuts its valley.</item>
/// </list>
/// <para>Every input depended on timing: conflicts were gathered in hash-set order from streams still standing, with
/// current flows (truncation lowers flow), and cached; chain depths were cached as first computed; validating a
/// stronger stream returned early if another worker held it, or read streams beyond the chunks the scheduler had
/// finished.</para>
///
/// <para><b>Replacement.</b> The resolving step reads only what pathing left, identical in every generation
/// (<see cref="PathedStreamGraph"/>), and anything else only once final:</para>
/// <list type="bullet">
/// <item>Stronger streams: those pathed within the buffer of W's current path, at least the minimum length, and
/// stronger than W as pathed (Watersheds' rule: more flow, ties to the larger drain coordinates), strongest
/// first.</item>
/// <item>Chain depths: Watersheds' measure, over the streams as pathed.</item>
/// <item>A stronger stream is validated to completion under a per-stream lock before comparison, then compared as it
/// stands, as Watersheds does: still valid, still within W's buffer, still beating W's current flow. An overridden,
/// removed stream counts as invalid.</item>
/// <item>W's conflict coordinate, recorded with its truncation or override, is the first chunk of the stronger
/// stream's pathed path within W's buffer.</item>
/// </list>
/// <para>Everything else (coarser-scale checks, truncation, override, marking valid) is Watersheds' code. Prefixes on
/// the coarser-stream scans (<see cref="CanonicalLargeBuffer"/>, <see cref="CanonicalMassiveBuffer"/>) fix their
/// search order.</para>
///
/// <para><b>Termination, no deadlock.</b> A validation waits for and recurses into only streams stronger than its own
/// as pathed, a fixed total order, so locks are taken weaker to stronger. Each recursion reaches a stream heading a
/// chain at least one deeper, and one at the chain limit overrides without recursing, so depth is bounded by the
/// chain limit.</para>
///
/// <para><b>Scheduling</b> (<see cref="WatershedsValidationReach"/>): validating stronger streams and measuring chain
/// depths read beyond the chunks Watersheds waits for, so validation units wait for those too.</para>
///
/// <para>On first validation, each rebuilt stream not yet cut is checked against Watersheds' own: path and flow must
/// match the pathing records. Mismatches are logged, as the outcome may then vary between generations.</para>
///
/// <para>Patches sit on the scales' non-generic stage classes.</para>
/// </remarks>
public static class WatershedsValidation
{
    /// <summary>Owns the patches, so <see cref="Uninstall"/> removes only these.</summary>
    private const string HarmonyId = WatershedsCompatModSystem.ModId + ".watersheds-validation";

    /// <summary>Watersheds' scan for a valid massive stream buffering a massive chunk.</summary>
    private const string MassiveScanTypeName =
        "Watersheds.WorldGen.WatershedGenerationPipeline.MainStreamValidationStages.MassiveBufferZoneScan";

    /// <summary>How many rebuild mismatches are logged in full before the log goes quiet.</summary>
    private const int LoggedMismatches = 10;

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>The server log, while installed.</summary>
    private static ILogger _logger;

    /// <summary>The three scales, by Watersheds' scale number; null while not installed.</summary>
    private static volatile WatershedsStreamScale[] _scales;

    /// <summary>Each scale by its validation stage type.</summary>
    private static volatile Dictionary<Type, WatershedsStreamScale> _scalesByStage = new();

    /// <summary>Watersheds' settings and layout.</summary>
    private static volatile WatershedsValidationRules _rules;

    /// <summary>Watersheds' <c>ValidationResult</c> values, boxed, and the numbers they stand for.</summary>
    private static object _boxedCompleted, _boxedNeedsRestart;

    /// <inheritdoc cref="_boxedCompleted"/>
    private static int _completed, _needsRestart;

    /// <summary>One lock per stream being validated, by scale and drain.</summary>
    private static readonly KeyedLocks<(int Scale, int X, int Z)> Locks = new();

    /// <summary>This thread's validations in progress and what they have read.</summary>
    [ThreadStatic]
    private static Context _context;

    /// <summary>Rebuilt streams that did not match Watersheds' own, and validations resolved here.</summary>
    private static int _mismatches, _resolved;

    /// <summary>
    /// Patches every scale's validation, and has its work units wait for what it reads
    /// (<see cref="WatershedsValidationReach"/>), when Watersheds is installed; both or neither. Call before
    /// Watersheds generates anything.
    /// </summary>
    /// <param name="api">The game, for the mod list and the log.</param>
    public static void Install(ICoreAPI api)
    {
        Uninstall();
        if (!api.ModLoader.IsModEnabled(WatershedsCompatModSystem.WatershedsModId)) return;

        try
        {
            WatershedsStreamScale[] scales = WatershedsStreamScale.BuildAll();
            var rules = new WatershedsValidationRules(scales);
            var byStage = new Dictionary<Type, WatershedsStreamScale>();
            var validations = new List<MethodInfo>();
            var resolvers = new List<MethodInfo>();
            Type resultType = null;
            foreach (WatershedsStreamScale scale in scales)
            {
                MethodInfo validate = AccessTools.DeclaredMethod(scale.StageType, "ValidateMainStream");
                MethodInfo resolve = AccessTools.DeclaredMethod(scale.StageType,
                    scale.Index == WatershedsStreamScale.Massive ? "ValidateStreamSystemAgainstConflicts" : "ResolveConflictsAndFinalize");
                if (validate == null || validate.GetParameters().Length != 1 || resolve == null
                    || resolve.GetParameters().Length != 2 || !resolve.ReturnType.IsEnum
                    || (resultType != null && resolve.ReturnType != resultType))
                {
                    Warn(api, "its stream validation no longer has the parts this mod expects");
                    return;
                }
                resultType = resolve.ReturnType;
                byStage[scale.StageType] = scale;
                validations.Add(validate);
                resolvers.Add(resolve);
            }

            MethodInfo largeScan = AccessTools.DeclaredMethod(scales[WatershedsStreamScale.Small].StageType, "FindBufferingLargeStream");
            MethodInfo massiveScan = AccessTools.TypeByName(MassiveScanTypeName) is { } scanType
                ? AccessTools.DeclaredMethod(scanType, "FindBufferingMassiveStream")
                : null;
            if (largeScan == null || largeScan.GetParameters().Length != 2
                || massiveScan == null || massiveScan.GetParameters().Length != 3)
            {
                Warn(api, "its scans for coarser streams no longer have the shape this mod expects");
                return;
            }

            _completed = (int)Enum.Parse(resultType, "Completed");
            _needsRestart = (int)Enum.Parse(resultType, "NeedsRestart");
            _boxedCompleted = Enum.ToObject(resultType, _completed);
            _boxedNeedsRestart = Enum.ToObject(resultType, _needsRestart);
            _scalesByStage = byStage;
            _rules = rules;
            _scales = scales;
            _logger = api.Logger;
            _mismatches = _resolved = 0;

            _harmony = new Harmony(HarmonyId);
            foreach (MethodInfo validate in validations)
                _harmony.Patch(validate, prefix: Method(nameof(EnterValidation)), finalizer: Method(nameof(ExitValidation)));
            foreach (MethodInfo resolve in resolvers)
                _harmony.Patch(resolve, prefix: Method(nameof(Resolve)));
            _harmony.Patch(largeScan, prefix: Method(nameof(CanonicalLargeBuffer)));
            _harmony.Patch(massiveScan, prefix: Method(nameof(CanonicalMassiveBuffer)));

            if (!WatershedsValidationReach.Install(api, scales, rules))
            {
                Uninstall();
                Warn(api, "its validation work units no longer declare their dependencies the way this mod expects");
            }
        }
        catch (Exception e)
        {
            Uninstall();
            Warn(api, "its stream validation could not be patched: " + e.Message);
        }
    }

    /// <summary>Removes the patches. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        WatershedsValidationReach.Uninstall();
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        _scales = null;
    }

    /// <summary>For <c>/tdiff status</c>: whether it is on, and how its checks have gone; null when off.</summary>
    public static string Describe() => _scales == null
        ? null
        : $"on, {Volatile.Read(ref _resolved)} conflicts settled, {Volatile.Read(ref _mismatches)} rebuild mismatches";

    // ---------------------------------------------------------------- the lock and the context

    /// <summary>A validation in progress: its stream's lock and scale.</summary>
    private readonly record struct Entry((int Scale, int X, int Z) Key, KeyedLocks<(int Scale, int X, int Z)>.Holder Holder,
        WatershedsStreamScale Scale);

    /// <summary>
    /// Prefix on a stage's <c>ValidateMainStream</c>: takes the stream's lock, so one stream is validated by one
    /// worker at a time and a validation that waits for it sees it finished.
    /// </summary>
    /// <param name="__instance">The stage.</param>
    /// <param name="__0">The stream.</param>
    /// <param name="__state">The lock taken, for <see cref="ExitValidation"/>.</param>
    private static void EnterValidation(object __instance, object __0, out Entry __state)
    {
        __state = default;
        if (!_scalesByStage.TryGetValue(__instance.GetType(), out WatershedsStreamScale scale)) return;

        (int X, int Z) drain = scale.Drain(__0);
        (int, int, int) key = (scale.Index, drain.X, drain.Z);
        KeyedLocks<(int Scale, int X, int Z)>.Holder holder = Locks.Enter(key);
        (_context ??= new Context()).Enter(scale.Index);
        __state = new Entry(key, holder, scale);
    }

    /// <summary>Finalizer on a stage's <c>ValidateMainStream</c>: releases what <see cref="EnterValidation"/> took.</summary>
    private static void ExitValidation(Entry __state)
    {
        if (__state.Holder == null) return;
        _context.Exit(__state.Scale.Index);
        Locks.Exit(__state.Key, __state.Holder);
    }

    /// <summary>
    /// One thread's validations in progress, per scale: how deep they are nested, and the graph of streams as
    /// pathing left them that they share, kept until the outermost one returns.
    /// </summary>
    private sealed class Context
    {
        private readonly int[] _depths = new int[3];
        private readonly PathedStreamGraph[] _graphs = new PathedStreamGraph[3];

        /// <summary>Notes a validation of the scale starting.</summary>
        public void Enter(int scale) => _depths[scale]++;

        /// <summary>Notes a validation of the scale ending; the graph goes with the outermost.</summary>
        public void Exit(int scale)
        {
            if (--_depths[scale] == 0) _graphs[scale] = null;
        }

        /// <summary>The scale's graph for the validations in progress.</summary>
        public PathedStreamGraph Graph(WatershedsStreamScale scale, WatershedsValidationRules rules, object storage) =>
            _graphs[scale.Index] ??= new PathedStreamGraph(scale, storage, rules.Buffer, rules.MinLength(scale.Index),
                rules.MaxLength);
    }

    // ---------------------------------------------------------------- resolving conflicts

    /// <summary>
    /// Prefix on a stage's resolving step (<c>ResolveConflictsAndFinalize</c>, the massive stage's
    /// <c>ValidateStreamSystemAgainstConflicts</c>): settles the stream's conflicts as the class remarks
    /// describe, in place of Watersheds' own.
    /// </summary>
    /// <param name="__instance">The stage.</param>
    /// <param name="__0">The stream being validated.</param>
    /// <param name="__result">Watersheds' <c>ValidationResult</c>.</param>
    /// <returns>Whether Watersheds' own step runs: only when the stream could not be rebuilt.</returns>
    private static bool Resolve(object __instance, object __0, ref object __result)
    {
        WatershedsValidationRules rules = _rules;
        if (_context == null || rules == null || !_scalesByStage.TryGetValue(__instance.GetType(), out WatershedsStreamScale scale))
            return true;
        object storage = rules.Storage();
        if (storage == null) return true;

        int? outcome = ResolveConflicts(scale, __instance, __0, _context.Graph(scale, rules, storage), rules.ChainDepth);
        if (outcome is not { } result) return true;
        Interlocked.Increment(ref _resolved);
        __result = result == _needsRestart ? _boxedNeedsRestart : _boxedCompleted;
        return false;
    }

    /// <summary>
    /// Settles <paramref name="weaker"/>'s conflicts with the stronger streams of its scale.
    /// </summary>
    /// <returns>Watersheds' <c>ValidationResult</c> as a number, or null when the stream cannot be rebuilt.</returns>
    private static int? ResolveConflicts(WatershedsStreamScale scale, object stage, object weaker, PathedStreamGraph graph,
        int chainLimit)
    {
        (int X, int Z) drain = scale.Drain(weaker);
        PathedStream self = graph.Stream(drain);
        (int X, int Z)[] path = scale.Path(weaker);
        if (self == null)
        {
            ReportMismatch(scale, drain, "has no pathing records");
            return null;
        }
        CheckRebuild(scale, weaker, self, path);

        List<PathedStream> stronger = graph.StrongerMeeting(path, self);

        // A chain too deep to follow: overridden outright, by the strongest stream heading one.
        foreach (PathedStream other in stronger)
        {
            if (graph.ChainDepth(other, chainLimit) < chainLimit) continue;
            scale.OverrideByStronger(stage, weaker, graph.FirstMeeting(path, other.Path).Value, other.Drain, other.Flow);
            return _completed;
        }

        // The stronger streams, strongest first, each finished before it is compared as it then stands.
        double flow = scale.TotalFlow(weaker);
        foreach (PathedStream other in stronger)
        {
            object live = graph.LiveStream(other.Drain);
            if (live == null) continue;
            scale.Validate(stage, live);
            if (scale.IsInvalidStatus(stage, scale.Status(live))
                || !graph.Meet(path, scale.Path(live))
                || PathedStream.Beats(flow, drain, scale.TotalFlow(live), other.Drain))
                continue;

            bool truncated = scale.TruncateOrOverride(stage, live, weaker, graph.FirstMeeting(path, other.Path).Value);
            return truncated ? _needsRestart : _completed;
        }

        return scale.MarkValid(stage, weaker);
    }

    /// <summary>
    /// Checks the stream as pathing left it, rebuilt from the records, against Watersheds' own while nothing has
    /// cut it yet: the same path and the same flow.
    /// </summary>
    private static void CheckRebuild(WatershedsStreamScale scale, object stream, PathedStream rebuilt, (int X, int Z)[] path)
    {
        if (path.Length != rebuilt.Length) return;

        bool samePath = true;
        for (int i = 0; i < path.Length && samePath; i++) samePath = path[i] == rebuilt.Path[i];
        double flow = scale.TotalFlow(stream);
        if (samePath && flow == rebuilt.Flow) return;

        ReportMismatch(scale, rebuilt.Drain, samePath
            ? $"has flow {flow:R} where its pathing records give {rebuilt.Flow:R}"
            : "has a path its pathing records do not give");
    }

    /// <summary>Counts a stream that does not match its pathing records, and logs the first few.</summary>
    private static void ReportMismatch(WatershedsStreamScale scale, (int X, int Z) drain, string what)
    {
        int count = Interlocked.Increment(ref _mismatches);
        if (count > LoggedMismatches) return;
        _logger?.Warning(
            "[{0}] Algernon's Watersheds' {1} stream draining at ({2}, {3}) {4}, so its validation may differ between " +
            "two generations of this world.{5}", WatershedsCompatModSystem.ModId, scale.Name, drain.X, drain.Z, what,
            count == LoggedMismatches ? " Further mismatches are counted in /tdiff status but not logged." : "");
    }

    // ---------------------------------------------------------------- the coarser-stream scans

    /// <summary>
    /// Prefix on the small stage's <c>FindBufferingLargeStream(parentLarge, excludedDrain)</c>: the same scan in a
    /// fixed order (<see cref="WatershedsValidationRules.BufferingStream"/>).
    /// </summary>
    private static bool CanonicalLargeBuffer(object __0, object __1, ref object __result) =>
        CanonicalBuffer(WatershedsStreamScale.Large, _rules?.Storage(), __0, __1, ref __result);

    /// <summary>
    /// Prefix on <c>MassiveBufferZoneScan.FindBufferingMassiveStream(chunkStorage, parentMassive, excludedDrain)</c>:
    /// the same scan in a fixed order.
    /// </summary>
    private static bool CanonicalMassiveBuffer(object __0, object __1, object __2, ref object __result) =>
        CanonicalBuffer(WatershedsStreamScale.Massive, __0, __1, __2, ref __result);

    /// <summary>Answers a coarser-stream scan of <paramref name="coarseScale"/> with the scan in a fixed order.</summary>
    /// <returns>Whether Watersheds' own scan runs: only when the arguments cannot be read.</returns>
    private static bool CanonicalBuffer(int coarseScale, object storage, object parent, object excluded, ref object __result)
    {
        WatershedsStreamScale[] scales = _scales;
        WatershedsValidationRules rules = _rules;
        if (scales == null || rules == null || storage == null) return true;
        WatershedsStreamScale scale = scales[coarseScale];
        if (scale.UnboxCoordinate(parent) is not { } at) return true;

        (int X, int Z)? found = rules.BufferingStream(coarseScale, storage, at, scale.UnboxCoordinate(excluded));
        __result = found is { } drain ? scale.BoxCoordinate(drain.X, drain.Z) : null;
        return false;
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>One of this class's patch methods.</summary>
    private static HarmonyMethod Method(string name) => new(AccessTools.Method(typeof(WatershedsValidation), name));

    /// <summary>Logs that stream validation stays order-dependent, and why.</summary>
    private static void Warn(ICoreAPI api, string reason) =>
        api.Logger.Warning(
            "[{0}] Algernon's Watersheds: {1}, so which of its streams are kept may differ between two generations of " +
            "one world. Update this mod.", WatershedsCompatModSystem.ModId, reason);
}
