using System;

namespace VSTerrainDiffusion.Scheduling;

/// <summary>
/// The wait order of Terrain Diffusion's threads, enforced: a thread marked with a layer may wait only for work of a
/// lower layer, so no chain of waits can come back round to where it started (resource ordering, which breaks the
/// circular wait every deadlock needs).
///
/// <list type="table">
/// <item><term>1 (<see cref="Producer"/>)</term><description>The device thread, finishing workers, the tile database
/// reader: they make products and wait for nothing.</description></item>
/// <item><term>2 (<see cref="Drawer"/>)</term><description>River drawing workers: they may wait for layer-1 work (the
/// draft, device jobs), never for a tile, since tiles wait for them.</description></item>
/// <item><term>unmarked</term><description>Everyone else - the game's threads, other mods': may wait for anything.
/// </description></item>
/// </list>
///
/// <para>A product line's <see cref="ProductLine.Layer"/> is the layer of the work it waits on: a request to it may come
/// only from a thread above it. Refusing a wrong wait turns what would be a hang in someone's world into an exception
/// at the first attempt, in testing.</para>
/// </summary>
internal static class SchedulerThreads
{
    /// <summary>Threads that make products and wait for nothing.</summary>
    public const int Producer = 1;

    /// <summary>Threads that draw rivers for tiles: they may wait for the draft and device jobs, never for a tile.</summary>
    public const int Drawer = 2;

    /// <summary>What the current thread does for the scheduler, for messages; null when unmarked.</summary>
    [ThreadStatic] private static string t_role;

    /// <summary>The current thread's layer; 0 when unmarked.</summary>
    [ThreadStatic] private static int t_layer;

    /// <summary>Marks the current thread, for its lifetime, as doing <paramref name="role"/> at <paramref name="layer"/>.</summary>
    /// <param name="role">What it does, for refusals ("device thread", "finishing worker").</param>
    /// <param name="layer">Its layer, at least 1.</param>
    public static void Mark(string role, int layer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        ArgumentOutOfRangeException.ThrowIfLessThan(layer, Producer);
        t_role = role;
        t_layer = layer;
    }

    /// <summary>Marks the current thread as making products, which waits for nothing.</summary>
    /// <param name="role">What it does, for refusals.</param>
    public static void MarkProducer(string role) => Mark(role, Producer);

    /// <summary>Whether the current thread makes products.</summary>
    public static bool IsProducer => t_layer == Producer;

    /// <summary>The current thread's layer; 0 for a thread not marked (which may wait for anything).</summary>
    public static int CurrentLayer => t_layer;

    /// <summary>Throws unless the current thread may wait for work of <paramref name="layer"/>.</summary>
    /// <param name="layer">The layer of the work.</param>
    /// <param name="what">What would be waited for, for the message.</param>
    /// <exception cref="InvalidOperationException">It may not: the work may be waiting on this thread.</exception>
    public static void ThrowIfMayNotWaitFor(int layer, string what)
    {
        if (t_layer == 0 || layer < t_layer) return;
        throw new InvalidOperationException(
            $"Terrain Diffusion's {t_role} asked to wait for {what}, which may itself be waiting on it. " +
            "A thread waits only for work below its own layer (SchedulerThreads); this is a bug in the caller.");
    }

    /// <summary>Throws if the current thread makes products and so must never wait.</summary>
    /// <exception cref="InvalidOperationException">It does.</exception>
    public static void ThrowIfProducer() => ThrowIfMayNotWaitFor(Producer, "a product");
}
