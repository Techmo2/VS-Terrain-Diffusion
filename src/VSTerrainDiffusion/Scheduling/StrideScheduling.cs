using System;
using System.Collections.Generic;

namespace VSTerrainDiffusion.Scheduling;

/// <summary>
/// Stride scheduling (Waldspurger and Weihl, "Stride Scheduling: Deterministic Proportional-Share Resource
/// Management", 1995): fair shares of a pool of workers among queues whose items cost different amounts, picking one
/// item at a time, as workers come free.
///
/// <para>Each queue keeps a <see cref="IQueue.Pass"/>: the service it has had, divided by its weight. The queue with
/// work and the smallest pass goes next, and is charged what its item costs (<see cref="Charge"/>), so over any
/// stretch of time each busy queue's service is within one item of its weighted share. Where
/// <see cref="DeficitRoundRobin"/> plans a whole round at once, for the device, this picks one item per idle worker,
/// so an item queued after a pick still competes for the next worker.</para>
///
/// <para><b>Costs known afterwards.</b> An item's true cost (a river drawing's time) is known only once it is done.
/// The queue is charged an estimate when its item is picked, and the difference when it is done; a charge may be
/// negative.</para>
///
/// <para><b>Idle queues bank nothing.</b> The scheduler's virtual time is the pass of the last queue picked. A queue
/// that had no work at the last pick (or is new) and whose pass is behind the virtual time is brought up to it, so
/// returning from idleness gives it its share from then on, not a burst for the time it was away. A queue that stayed
/// busy keeps its pass as charged, refunds included.</para>
///
/// <para>Pure: it knows only <see cref="IQueue"/>, so it is tested on its own (<c>tools/SchedulingCheck</c>). Not
/// thread-safe: one owner thread picks and charges.</para>
/// </summary>
internal static class StrideScheduling
{
    /// <summary>One queue, as the picker sees it.</summary>
    internal interface IQueue
    {
        /// <summary>Its share relative to the other queues'; positive.</summary>
        double Weight { get; }

        /// <summary>Service it has had, over its weight; kept by the queue, written only by the picker.</summary>
        double Pass { get; set; }

        /// <summary>Whether it had work at the last pick; written only by the picker. False for a new queue.</summary>
        bool Active { get; set; }

        /// <summary>Whether it has an item waiting. May drop stale items from its head.</summary>
        bool HasWork();
    }

    /// <summary>
    /// The queue to serve next: the one with work and the smallest pass, after bringing any queue returning from
    /// idleness up to <paramref name="virtualTime"/>; ties go to the earliest in <paramref name="queues"/>. Advances
    /// <paramref name="virtualTime"/> to the picked queue's pass, if that is later. The caller serves its head and
    /// charges it.
    /// </summary>
    /// <typeparam name="TQueue">The queue type.</typeparam>
    /// <param name="queues">The queues.</param>
    /// <param name="virtualTime">The scheduler's virtual time, kept by the caller between picks.</param>
    /// <returns>The index of the queue to serve, or -1 when none has work.</returns>
    public static int Pick<TQueue>(IReadOnlyList<TQueue> queues, ref double virtualTime) where TQueue : IQueue
    {
        int picked = -1;
        double smallest = double.PositiveInfinity;
        for (int i = 0; i < queues.Count; i++)
        {
            TQueue queue = queues[i];
            if (!queue.HasWork())
            {
                queue.Active = false;
                continue;
            }

            if (!queue.Active)
            {
                queue.Active = true;
                if (queue.Pass < virtualTime) queue.Pass = virtualTime; // back from idleness: no credit for it
            }
            if (queue.Pass < smallest)
            {
                smallest = queue.Pass;
                picked = i;
            }
        }
        // Never back: a busy queue refunded below it does not let returning queues in early.
        if (picked >= 0) virtualTime = Math.Max(virtualTime, smallest);
        return picked;
    }

    /// <summary>Charges <paramref name="queue"/> <paramref name="cost"/> of service (negative to refund an estimate).</summary>
    public static void Charge(IQueue queue, double cost) => queue.Pass += cost / queue.Weight;
}
