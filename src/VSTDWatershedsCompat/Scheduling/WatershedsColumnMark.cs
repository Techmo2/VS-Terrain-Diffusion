using System;
using System.Reflection;
using HarmonyLib;
using VSTDWatershedsCompat.Rivers;

namespace VSTDWatershedsCompat.Scheduling;

/// <summary>
/// Algernon's Watersheds' mark for a thread that is building a chunk column.
///
/// <para>While the game pauses its world generation, Watersheds' chunk requests stop waiting on every thread
/// without this mark and return whatever copy of the chunk exists, finished or not
/// (<c>WorldgenPauseCoordination.ShouldBailForPause</c>). A thread with the mark waits for the chunk as it
/// would at any other time. Watersheds sets it with the prefix and finaliser it puts on the game's
/// <c>runGenerators</c>, which raise and lower a per-thread depth, so it nests.</para>
///
/// <para>Used by <see cref="WatershedsStreams.AsColumnWork"/> for this mod's stream reads and by
/// <see cref="WatershedsPauseReads"/> for Watersheds' own work items.</para>
/// </summary>
internal static class WatershedsColumnMark
{
    /// <summary>Watersheds' pause bookkeeping, which owns the mark.</summary>
    private const string PauseCoordinationTypeName = "Watersheds.Patches.WorldgenPauseCoordination";

    /// <summary>
    /// Finds the mark's set and clear and checks them once, by setting the mark and reading it back
    /// (<c>CurrentThreadIsGeneratingColumn</c>). A Watersheds whose mark works differently is found here, at
    /// startup, rather than in a world whose reads quietly change during pauses.
    /// </summary>
    /// <returns>Set and clear, or null when they are missing or do not do that.</returns>
    public static (Action Begin, Action End)? Find()
    {
        Type pause = AccessTools.TypeByName(PauseCoordinationTypeName);
        MethodInfo begin = pause == null ? null : AccessTools.Method(pause, "RunGeneratorsPrefix", Type.EmptyTypes);
        MethodInfo end = pause == null ? null : AccessTools.Method(pause, "RunGeneratorsFinalizer", Type.EmptyTypes);
        PropertyInfo marked = pause == null ? null : AccessTools.Property(pause, "CurrentThreadIsGeneratingColumn");
        if (begin is not { IsStatic: true } || end is not { IsStatic: true } || marked?.PropertyType != typeof(bool)
            || begin.ReturnType != typeof(void) || end.ReturnType != typeof(void))
            return null;

        var beginMark = (Action)Delegate.CreateDelegate(typeof(Action), begin);
        var endMark = (Action)Delegate.CreateDelegate(typeof(Action), end);
        bool before = (bool)marked.GetValue(null);
        beginMark();
        bool during;
        try
        {
            during = (bool)marked.GetValue(null);
        }
        finally
        {
            endMark();
        }
        bool after = (bool)marked.GetValue(null);
        return during && after == before ? (beginMark, endMark) : null;
    }
}
