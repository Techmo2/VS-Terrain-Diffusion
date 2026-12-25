using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using ILogger = Vintagestory.API.Common.ILogger;
using VSTerrainDiffusion.Core;

#nullable enable

namespace VSTerrainDiffusion.Native;

/// <summary>Failure reported by, or while talking to, the inference worker.</summary>
public sealed class InferenceWorkerException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">
    /// What failed, with the worker's recent output appended when there was any.
    /// </param>
    /// <param name="inner">The underlying failure, if any.</param>
    internal InferenceWorkerException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// ONNX Runtime in a process of its own, one per world (see <c>OnnxWorkerHost</c> in the worker).
///
/// Once a native library is bound into a .NET process it stays: the managed binding caches its
/// entry points and Vintage Story's mod assemblies are never unloaded. So the runtime lives in a
/// worker the world starts and ends, and a second world in the same session starts from nothing -
/// whichever device and build it asks for. A native crash also takes down the worker rather than
/// the game.
///
/// <para>A worker that fails - its process died, or a load or run failed inside it - is replaced by a
/// fresh <see cref="InferenceWorkerProcess"/> on the same runtime, which loads every model again under
/// the same ids, and the call that failed is made again there. Calls that failed with it go to the fresh
/// worker too; the first to fail does the restart. A call that fails on the fresh worker as well, or a
/// worker that will not restart, stops the game: nothing ever moves the world to another provider, which
/// would round differently and make terrain that does not match what is already built
/// (<see cref="RetryOnceThenStop"/>).</para>
/// </summary>
public sealed class InferenceWorker : IDisposable
{
    /// <summary>The runtime every worker this world starts loads.</summary>
    private readonly RuntimePlan _plan;

    /// <summary>The server log.</summary>
    private readonly ILogger _logger;

    /// <summary>
    /// Held by restarts and model loads, which take turns: a restart loads every model registered so far,
    /// and a load registers its model once it is in.
    /// </summary>
    private readonly object _restartGate = new();

    /// <summary>Every loaded model's spec, by its id; a restart loads them again in id order, which is load order.</summary>
    private readonly ConcurrentDictionary<int, ModelSpec> _models = new();

    /// <summary>Cancelled by <see cref="Dispose"/>, abandoning a restart or a load in progress.</summary>
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>The worker process calls go to; replaced under <see cref="_restartGate"/>.</summary>
    private volatile InferenceWorkerProcess _current;

    /// <summary>The last model id handed out. The game names the ids, so they survive restarts.</summary>
    private int _nextModel;

    /// <summary>Backing field of <see cref="Restarts"/>.</summary>
    private int _restarts;

    /// <summary>1 once <see cref="Dispose"/> has begun.</summary>
    private int _disposed;

    /// <summary>Wraps a started worker process.</summary>
    /// <param name="plan">The runtime it was started for.</param>
    /// <param name="logger">The server log.</param>
    /// <param name="process">The process.</param>
    private InferenceWorker(RuntimePlan plan, ILogger logger, InferenceWorkerProcess process)
    {
        _plan = plan;
        _logger = logger;
        _current = process;
    }

    /// <summary>The provider the worker was initialised for.</summary>
    internal InferenceProvider Provider => _plan.Provider;

    /// <summary>How many times a failed worker has been replaced in this world.</summary>
    public int Restarts => Volatile.Read(ref _restarts);

    /// <summary>
    /// Starts a worker and has it load the runtime <paramref name="plan"/> describes; a second try if the
    /// first fails, and the game stops if that fails too.
    /// </summary>
    /// <param name="plan">The runtime.</param>
    /// <param name="logger">The server log.</param>
    /// <param name="cancellation">Abandons the start.</param>
    /// <returns>The worker.</returns>
    internal static InferenceWorker Start(RuntimePlan plan, ILogger logger, CancellationToken cancellation)
    {
        var stopwatch = Stopwatch.StartNew();
        InferenceWorkerProcess process = RetryOnceThenStop.Run(logger,
            $"start the inference worker for {plan.Provider}",
            () => InferenceWorkerProcess.Start(plan, logger, cancellation), cancellation);

        logger.Notification("[{0}] Inference worker started (pid {1}) in {2} ms: {3} from {4}",
            DiffusionPaths.ModId, process.ProcessId, stopwatch.ElapsedMilliseconds, plan.Provider,
            plan.OnnxRuntimeDirectory);
        return new InferenceWorker(plan, logger, process);
    }

    /// <summary>Loads a model in the worker. Returns its id there and what it loaded on.</summary>
    /// <param name="spec">What to load.</param>
    /// <param name="cancellation">Abandons the load.</param>
    /// <returns>The model's id and what it loaded on.</returns>
    internal (int Model, ModelInfo Info) LoadModel(ModelSpec spec, CancellationToken cancellation)
    {
        lock (_restartGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _stopping.Token);
            int model = ++_nextModel;
            ModelInfo info = Call(process => process.LoadModel(model, spec, linked.Token),
                () => $"load the model '{spec.Name}'", linked.Token);
            _models[model] = spec;
            return (model, info);
        }
    }

    /// <summary>Runs a model. <paramref name="elapsedNanoseconds"/> is the run itself, inside the worker.</summary>
    /// <param name="model">The model's id.</param>
    /// <param name="inputs">Tensors in the graph's input order.</param>
    /// <param name="elapsedNanoseconds">Receives the time the run took inside the worker.</param>
    /// <returns>The graph's first output, flattened.</returns>
    internal float[] Run(int model, IReadOnlyList<(float[] Data, long[] Shape)> inputs, out long elapsedNanoseconds)
    {
        (float[] output, long elapsed) = Call(process =>
            {
                float[] result = process.Run(model, inputs, out long nanoseconds);
                return (result, nanoseconds);
            },
            () => $"run the model '{(_models.TryGetValue(model, out ModelSpec? spec) ? spec.Name : model.ToString())}'",
            CancellationToken.None);
        elapsedNanoseconds = elapsed;
        return output;
    }

    /// <summary>Drops a model and its session. Does nothing once the worker has stopped.</summary>
    /// <param name="model">The model's id.</param>
    internal void Unload(int model)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        lock (_restartGate) _models.TryRemove(model, out _);
        _current.Unload(model);
    }

    /// <summary>
    /// Makes a call on the current worker; on a worker that failed, replaces it (<see cref="Replace"/>) and
    /// makes the call again. A second failure stops the game.
    /// </summary>
    /// <typeparam name="T">What the call returns.</typeparam>
    /// <param name="call">The call, on a worker process.</param>
    /// <param name="describe">What the call does, to follow "could not", for the fatal message.</param>
    /// <param name="cancellation">The call's cancellation; a cancelled call is never retried or fatal.</param>
    /// <returns>What the call returned.</returns>
    private T Call<T>(Func<InferenceWorkerProcess, T> call, Func<string> describe, CancellationToken cancellation)
    {
        InferenceWorkerProcess process = _current;
        InferenceWorkerException first;
        try
        {
            return call(process);
        }
        catch (InferenceWorkerException e) when (!IsStopping(cancellation))
        {
            first = e;
        }

        InferenceWorkerProcess replacement = Replace(process, first);
        try
        {
            return call(replacement);
        }
        catch (InferenceWorkerException second) when (!IsStopping(cancellation))
        {
            throw DiffusionFailure.Fatal(_logger,
                $"The inference worker could not {describe()}, also after a restart." +
                MigraphxFusion.FailureHint(_plan.Provider, InferenceSettings.Current.MigraphxFusion),
                new AggregateException(first, second));
        }
    }

    /// <summary>
    /// Replaces <paramref name="failed"/> with a fresh worker on the same runtime, with every model loaded
    /// again, unless another call has already replaced it. Stops the game if the fresh worker will not start.
    /// </summary>
    /// <param name="failed">The worker a call failed on.</param>
    /// <param name="cause">Why it failed.</param>
    /// <returns>The worker to make the call again on.</returns>
    /// <exception cref="ObjectDisposedException">The world closed meanwhile.</exception>
    private InferenceWorkerProcess Replace(InferenceWorkerProcess failed, InferenceWorkerException cause)
    {
        lock (_restartGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            InferenceWorkerProcess current = _current;
            if (!ReferenceEquals(current, failed)) return current;

            _logger.Warning("[{0}] The inference worker failed; restarting it on the same {1} runtime. Cause: {2}",
                DiffusionPaths.ModId, _plan.Provider, cause.Message);
            var stopwatch = Stopwatch.StartNew();
            failed.Dispose();

            CancellationToken stopping = _stopping.Token;
            InferenceWorkerProcess? fresh = null;
            try
            {
                fresh = InferenceWorkerProcess.Start(_plan, _logger, stopping);
                foreach (KeyValuePair<int, ModelSpec> model in _models.OrderBy(pair => pair.Key))
                    fresh.LoadModel(model.Key, model.Value, stopping);
            }
            catch (Exception e) when (e is OperationCanceledException || stopping.IsCancellationRequested)
            {
                fresh?.Dispose();
                throw new ObjectDisposedException(nameof(InferenceWorker));
            }
            catch (Exception e)
            {
                throw DiffusionFailure.Fatal(_logger, "The inference worker could not be restarted.",
                    new AggregateException(cause, e));
            }

            _current = fresh;
            Interlocked.Increment(ref _restarts);
            _logger.Notification("[{0}] Inference worker restarted (pid {1}) in {2} ms with {3} models.",
                DiffusionPaths.ModId, fresh.ProcessId, stopwatch.ElapsedMilliseconds, _models.Count);
            return fresh;
        }
    }

    /// <summary>Whether a failure is the world closing rather than the worker failing.</summary>
    /// <param name="cancellation">The call's cancellation.</param>
    /// <returns>True once disposed or cancelled.</returns>
    private bool IsStopping(CancellationToken cancellation) =>
        Volatile.Read(ref _disposed) != 0 || cancellation.IsCancellationRequested;

    /// <summary>
    /// Abandons a restart or load in progress, then asks the worker to finish and exit, and kills it if it
    /// does not. The process exiting is what unloads the native runtime.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stopping.Cancel();
        lock (_restartGate)
        {
            _current.Dispose();
            _stopping.Dispose();
        }
    }
}
