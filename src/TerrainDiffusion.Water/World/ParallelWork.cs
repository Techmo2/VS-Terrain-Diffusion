using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace TerrainDiffusion.Water.World;

/// <summary>
/// Runs per-tile work on up to a set number of threads, with results in item order and exceptions unwrapped,
/// so the result never depends on the threads.
/// </summary>
internal sealed class ParallelWork
{
    /// <summary>Most threads at once.</summary>
    private readonly int degree;
    /// <summary>Cancels the work.</summary>
    private readonly CancellationToken token;

    /// <summary>Work on up to <paramref name="degree"/> threads, cancelled by <paramref name="token"/>.</summary>
    /// <param name="degree">Most threads at once (1 is sequential).</param>
    /// <param name="token">Cancellation.</param>
    public ParallelWork(int degree, CancellationToken token)
    {
        this.degree = degree;
        this.token = token;
    }

    /// <summary>Runs <paramref name="work"/> on each item, in parallel when there are several.</summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="items">The tiles.</param>
    /// <param name="work">The work for one tile; must touch only that tile's state.</param>
    /// <returns>The results, in item order.</returns>
    /// <exception cref="OperationCanceledException">The work was cancelled.</exception>
    public T[] Map<T>(IReadOnlyList<TileState> items, Func<TileState, T> work)
    {
        var results = new T[items.Count];
        if (items.Count <= 1 || degree == 1)
        {
            for (int i = 0; i < items.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                results[i] = work(items[i]);
            }
            return results;
        }
        var options = new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = token };
        try
        {
            Parallel.For(0, items.Count, options, i => results[i] = work(items[i]));
        }
        catch (AggregateException error) when (error.InnerExceptions.Count == 1)
        {
            ExceptionDispatchInfo.Capture(error.InnerExceptions[0]).Throw();
        }
        return results;
    }
}
