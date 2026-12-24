using System;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using ICoreAPI = Vintagestory.API.Common.ICoreAPI;
using VSTDWatershedsCompat.Rivers;

namespace VSTDWatershedsCompat.Scheduling;

/// <summary>
/// Makes what Algernon's Watersheds builds independent of world generation pauses.
///
/// <para>The game pauses world generation for the single-player pause menu, translocator chunk peeks and a full
/// request queue. During a pause, Watersheds' chunk requests (<c>Ensure*ChunkAtWorkUnit</c>) on threads not building a
/// chunk column return the chunk as it stands, finished or not (<see cref="WatershedsColumnMark"/>):</para>
/// <list type="bullet">
/// <item><b>Watersheds' work items</b> read half-built neighbours: chunk types, drain area checks, slope samples. The
/// first two enter permanent caches; the item fails, or saves results built on wrong data. Here each work item runs
/// as column work and waits for what it reads, generating it if needed. Workers still take no new items during a
/// pause.</item>
/// <item><b>Other callers</b> (Terrain Sampler, Fast Map, Watersheds' commands and debug maps) receive a half-built
/// chunk as finished, and its type enters the cache the next column reads. Here such a request returns null, which
/// Watersheds returns for any chunk it cannot provide and its callers handle.</item>
/// </list>
///
/// <para>This mod's stream reads already run as column work (<see cref="WatershedsStreams.AsColumnWork"/>). Only
/// non-generic methods are patched (<see cref="WatershedsChunkPins"/>).</para>
/// </summary>
public static class WatershedsPauseReads
{
    /// <summary>Owns the patches, so <see cref="Uninstall"/> removes only these.</summary>
    private const string HarmonyId = WatershedsCompatModSystem.ModId + ".watersheds-pause-reads";

    /// <summary>Watersheds' work queue: runs work items and answers chunk requests.</summary>
    private const string CoordinatorTypeName =
        "Watersheds.WorldGen.WatershedGenerationPipeline.WorkQueue.WorkCoordinator.WorkCoordinator";

    /// <summary>The base of Watersheds' three chunk classes, which carries the last finished work unit.</summary>
    private const string ChunkTypeName = "Watersheds.WorldGen.WatershedChunks.WatershedChunk";

    /// <summary>The chunk requests, one per scale. Each is non-generic and calls the generic one underneath.</summary>
    private static readonly string[] RequestMethodNames =
        { "EnsureSmallChunkAtWorkUnit", "EnsureLargeChunkAtWorkUnit", "EnsureMassiveChunkAtWorkUnit" };

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>Watersheds' column mark, raised for each work item.</summary>
    private static Action _beginColumnWork, _endColumnWork;

    /// <summary>A chunk's last finished work unit (<c>WatershedChunk.CompletedWorkUnit</c>).</summary>
    private static Func<object, int> _completedWorkUnit;

    /// <summary>Requests answered with null rather than an unfinished chunk, since install.</summary>
    private static long _unfinishedRefused;

    /// <summary>
    /// Patches Watersheds' work items and chunk requests. Does nothing without Watersheds; safe to call again,
    /// for the next world. If Watersheds has changed shape, nothing is patched and a warning says what is lost.
    /// </summary>
    /// <param name="api">The game, for Watersheds' presence and the log.</param>
    public static void Install(ICoreAPI api)
    {
        Uninstall();
        if (!api.ModLoader.IsModEnabled(WatershedsCompatModSystem.WatershedsModId)) return;

        Type coordinator = AccessTools.TypeByName(CoordinatorTypeName);
        Type chunk = AccessTools.TypeByName(ChunkTypeName);
        MethodInfo processItem = coordinator == null ? null : AccessTools.Method(coordinator, "ProcessWorkItem");
        PropertyInfo completed = chunk == null ? null : AccessTools.Property(chunk, "CompletedWorkUnit");
        (Action Begin, Action End)? mark = WatershedsColumnMark.Find();
        MethodInfo[] requests = coordinator == null
            ? null
            : Array.ConvertAll(RequestMethodNames, name => AccessTools.Method(coordinator, name,
                                   new[] { typeof(int), typeof(int), typeof(int) }));

        if (processItem == null || completed?.PropertyType != typeof(int) || mark == null || requests == null
            || Array.Exists(requests, request => request == null || !chunk.IsAssignableFrom(request.ReturnType)))
        {
            api.Logger.Warning("[{0}] Could not find how Algernon's Watersheds handles world generation pauses. " +
                               "Pausing the game while it generates may change its streams.", WatershedsCompatModSystem.ModId);
            return;
        }

        (_beginColumnWork, _endColumnWork) = mark.Value;
        _completedWorkUnit = CompileGetter(chunk, completed);
        _harmony = new Harmony(HarmonyId);
        try
        {
            _harmony.Patch(processItem,
                prefix: new HarmonyMethod(typeof(WatershedsPauseReads), nameof(BeginItem)),
                finalizer: new HarmonyMethod(typeof(WatershedsPauseReads), nameof(EndItem)));
            var refuse = new HarmonyMethod(typeof(WatershedsPauseReads), nameof(RefuseUnfinished));
            foreach (MethodInfo request in requests) _harmony.Patch(request, postfix: refuse);
        }
        catch (Exception e)
        {
            Uninstall();
            api.Logger.Warning("[{0}] Could not patch how Algernon's Watersheds handles world generation pauses " +
                               "({1}). Pausing the game while it generates may change its streams.",
                               WatershedsCompatModSystem.ModId, e.Message);
        }
    }

    /// <summary>Removes the patches. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
    }

    /// <summary>For the status command: how many unfinished chunks were refused, or null when not installed.</summary>
    public static string Describe() =>
        _harmony == null ? null : $"{Interlocked.Read(ref _unfinishedRefused):N0} unfinished chunks refused during pauses";

    // ---------------------------------------------------------------- the patches

    /// <summary>
    /// Marks the worker as building a chunk column for the length of one work item, so the item's chunk
    /// requests wait through a pause. Public because the patched method is in Watersheds' assembly.
    /// </summary>
    public static void BeginItem() => _beginColumnWork();

    /// <summary>Clears <see cref="BeginItem"/>'s mark, however the item ended.</summary>
    public static void EndItem() => _endColumnWork();

    /// <summary>
    /// Turns an unfinished chunk into null. A request only returns a chunk short of its target when it stopped
    /// waiting for a pause; every other way out either has the chunk finished or returns null already.
    /// </summary>
    /// <param name="targetWorkUnit">The work unit the caller asked the chunk to have finished.</param>
    /// <param name="__result">The chunk the request returned, typed as the scale's chunk class.</param>
    public static void RefuseUnfinished(int targetWorkUnit, ref object __result)
    {
        if (__result == null || _completedWorkUnit(__result) >= targetWorkUnit) return;
        __result = null;
        Interlocked.Increment(ref _unfinishedRefused);
    }

    /// <summary>Compiles <c>((WatershedChunk)chunk).CompletedWorkUnit</c>.</summary>
    private static Func<object, int> CompileGetter(Type chunk, PropertyInfo completed)
    {
        ParameterExpression instance = Expression.Parameter(typeof(object), "chunk");
        Expression read = Expression.Property(Expression.Convert(instance, chunk), completed);
        return Expression.Lambda<Func<object, int>>(read, instance).Compile();
    }
}
