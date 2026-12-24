using System;
using System.Threading;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.Native;

/// <summary>
/// What a failed inference step gets: one more try, then the game stops.
///
/// <para>Each step this guards - preparing the runtime, starting a worker, compiling a model - used to give
/// way to a different provider when it failed: another GPU runtime, or ONNX Runtime on the CPU. Each provider
/// rounds differently, so the world went on with terrain that no longer matched what it had already written,
/// and a regenerated chunk did not match itself. The only trace was a warning in the server log.</para>
///
/// <para>A failure of the moment - a download cut off, a worker that crashed, a GPU that was short of memory
/// for a moment - is gone on the second try, with the same provider. A failure that survives it will not go
/// away by itself, so <see cref="DiffusionFailure.Fatal(ILogger,string,Exception)"/> stops the game with both
/// causes in the log rather than letting the world carry on with a different generator.</para>
/// </summary>
internal static class RetryOnceThenStop
{
    /// <summary>Runs <paramref name="attempt"/>, once more if it fails, and stops the game if it fails again.</summary>
    /// <typeparam name="T">What the step makes.</typeparam>
    /// <param name="logger">The server log.</param>
    /// <param name="step">What the step does, to follow "Could not": "start the inference worker".</param>
    /// <param name="attempt">The step. Must clean up after itself when it throws.</param>
    /// <param name="cancellation">
    /// The step's cancellation. A cancelled step is never retried or fatal: the world is closing.
    /// </param>
    /// <returns>What the step made.</returns>
    internal static T Run<T>(ILogger logger, string step, Func<T> attempt, CancellationToken cancellation)
    {
        Exception first;
        try
        {
            return attempt();
        }
        catch (Exception e) when (IsFailure(e, cancellation))
        {
            first = e;
        }

        logger.Warning("[{0}] Could not {1}; trying once more. Cause: {2}", DiffusionPaths.ModId, step, first.Message);
        try
        {
            return attempt();
        }
        catch (Exception second) when (IsFailure(second, cancellation))
        {
            throw DiffusionFailure.Fatal(logger, $"Could not {step}, also on a second try.",
                new AggregateException(first, second));
        }
    }

    /// <summary>Whether an exception is the step failing, rather than the world closing under it.</summary>
    /// <param name="exception">What the step threw.</param>
    /// <param name="cancellation">The step's cancellation.</param>
    /// <returns>False for a cancellation.</returns>
    private static bool IsFailure(Exception exception, CancellationToken cancellation) =>
        exception is not OperationCanceledException && !cancellation.IsCancellationRequested;
}
