using System;
using System.Collections.Generic;

namespace VSTerrainDiffusion.Scheduling;

/// <summary>
/// Deficit Round Robin (Shreedhar and Varghese, "Efficient Fair Queuing using Deficit Round Robin", 1995): fair
/// shares of one server among queues whose items cost different amounts, in constant work per item.
///
/// <para>Each round, every queue with work gets a quantum (times its weight) added to its deficit, and serves items
/// from its head while the next one costs no more than the deficit, paying for each. What is left carries to the next
/// round, so an item dearer than a quantum is served after enough rounds, and over any stretch of time each busy
/// queue's service is within one quantum plus one item of its weighted share. A queue that is empty when its turn
/// comes is skipped and its deficit reset to zero: idle queues bank nothing, and the device time they did not use
/// goes to the queues that had work.</para>
///
/// <para><b>Rounds with nothing affordable.</b> When no busy queue can afford its head after one more quantum, the
/// rounds that would pass doing nothing are added in one step (every busy queue gets the same number of quanta), so
/// a round always serves something if anything is waiting, and the shares come out exactly as if those idle rounds
/// had run.</para>
///
/// <para>Pure: it knows only the <see cref="IQueue"/> interface, so it is tested on its own
/// (<c>tools/SchedulingCheck</c>). Costs are asked for again after every item served, so a queue's next item may cost
/// less because of what was just planned (shared work).</para>
/// </summary>
internal static class DeficitRoundRobin
{
    /// <summary>One queue, as the round sees it.</summary>
    internal interface IQueue
    {
        /// <summary>Its share relative to the other queues'; positive.</summary>
        double Weight { get; }

        /// <summary>Service it may still use; kept by the queue between rounds, written only by the round.</summary>
        double Deficit { get; set; }

        /// <summary>What its head item costs now, if it has one.</summary>
        bool TryPeekCost(out double cost);

        /// <summary>Serves its head item.</summary>
        void TakeHead();
    }

    /// <summary>
    /// Runs one round over <paramref name="queues"/>, starting at <paramref name="start"/> and going round once.
    /// </summary>
    /// <typeparam name="TQueue">The queue type.</typeparam>
    /// <param name="queues">The queues, in their fixed round-robin order.</param>
    /// <param name="quantum">Service added per round per unit of weight; positive.</param>
    /// <param name="start">Which queue goes first: rotating it each round evens out who waits least within a round.</param>
    /// <returns>Items served.</returns>
    public static int RunRound<TQueue>(IReadOnlyList<TQueue> queues, double quantum, int start)
        where TQueue : IQueue
    {
        if (!(quantum > 0)) throw new ArgumentOutOfRangeException(nameof(quantum), quantum, "The quantum must be positive.");
        int count = queues.Count;
        if (count == 0) return 0;

        double idleRounds = IdleRoundsAhead(queues, quantum);

        int served = 0;
        for (int n = 0; n < count; n++)
        {
            TQueue queue = queues[(((start + n) % count) + count) % count];
            if (!queue.TryPeekCost(out double cost))
            {
                queue.Deficit = 0;
                continue;
            }

            queue.Deficit += quantum * queue.Weight * (1 + idleRounds);
            while (cost <= queue.Deficit)
            {
                queue.TakeHead();
                queue.Deficit -= cost;
                served++;
                if (!queue.TryPeekCost(out cost))
                {
                    queue.Deficit = 0; // emptied: it banks nothing
                    break;
                }
            }
        }
        return served;
    }

    /// <summary>
    /// How many whole rounds would pass with no busy queue able to afford its head: zero when some queue can afford
    /// it with one more quantum.
    /// </summary>
    private static double IdleRoundsAhead<TQueue>(IReadOnlyList<TQueue> queues, double quantum)
        where TQueue : IQueue
    {
        double fewest = double.PositiveInfinity;
        foreach (TQueue queue in queues)
        {
            if (!queue.TryPeekCost(out double cost)) continue;

            double perRound = quantum * queue.Weight;
            double roundsToAfford = Math.Ceiling((cost - queue.Deficit) / perRound);
            fewest = Math.Min(fewest, Math.Max(1, roundsToAfford));
            if (fewest <= 1) return 0;
        }
        return double.IsPositiveInfinity(fewest) ? 0 : fewest - 1;
    }
}
