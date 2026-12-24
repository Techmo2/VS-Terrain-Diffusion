using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using ILogger = Vintagestory.API.Common.ILogger;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Native;

namespace VSTerrainDiffusion.Pipeline;

/// <summary>
/// A model hosted by an isolated OpenVINO worker.
///
/// <para>A worker that fails is replaced by a fresh one, which compiles the graph again (from OpenVINO's
/// cache, so quickly), and the run is made again there. If the fresh worker will not compile, or the run
/// fails on it too, the game stops. Nothing moves the model to another runtime: ONNX Runtime rounds
/// differently, and the terrain would stop matching what is already built.</para>
/// </summary>
public sealed class OpenVinoModel : IModelRunner
{
    /// <summary>Serialises runs, restarts and disposal.</summary>
    private readonly object _gate = new();

    /// <summary>Starts a worker that compiles the graph, and waits until it is ready.</summary>
    private readonly Func<CancellationToken, OpenVinoWorkerClient> _startWorker;

    /// <summary>The model's role ("coarse", "base" or "decoder").</summary>
    private readonly string _name;

    /// <summary>The server log.</summary>
    private readonly ILogger _logger;

    /// <summary>Cancelled by <see cref="Dispose"/>, abandoning a restart in progress.</summary>
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>The OpenVINO worker; null after disposal.</summary>
    private OpenVinoWorkerClient _runtime;

    /// <summary>Set by <see cref="Dispose"/> under <see cref="_gate"/>.</summary>
    private bool _disposed;

    /// <summary>1 once <see cref="Dispose"/> has begun.</summary>
    private int _disposeStarted;

    /// <summary>Backing field of <see cref="Restarts"/>.</summary>
    private int _restarts;

    /// <summary>Backing field of <see cref="RunCount"/>.</summary>
    private long _runCount;

    /// <summary>Backing field of <see cref="RunItems"/>.</summary>
    private long _runItems;

    /// <summary>Wall time of every run, in <see cref="System.Diagnostics.Stopwatch"/> ticks.</summary>
    private long _runStopwatchTicks;

    /// <summary>
    /// Compiles a graph in a new OpenVINO worker process; a second worker if the first fails, and the game
    /// stops if that fails too.
    /// </summary>
    /// <param name="modelPath">The graph OpenVINO compiles.</param>
    /// <param name="name">The model's role.</param>
    /// <param name="logger">The server log.</param>
    /// <param name="cancellation">Abandons the compile.</param>
    internal OpenVinoModel(string modelPath, string name, ILogger logger, CancellationToken cancellation)
    {
        _name = name;
        _logger = logger;
        string cacheDirectory = Path.Combine(DiffusionPaths.OptimizedModelDirectory, "openvino");
        int threads = InferenceSettings.Current.CpuThreadsOr(Environment.ProcessorCount);
        _startWorker = token => new OpenVinoWorkerClient(
            modelPath, name, cacheDirectory, OnnxRuntimeBootstrap.OpenVinoDirectory, threads,
            message => logger.Notification("[{0}] OpenVINO '{1}': {2}", DiffusionPaths.ModId, name, message),
            token);

        var stopwatch = Stopwatch.StartNew();
        _runtime = RetryOnceThenStop.Run(logger, $"compile '{name}' with OpenVINO",
            () => _startWorker(cancellation), cancellation);
        Backend = $"OpenVINO {OnnxRuntimeBootstrap.OpenVinoVersion}";
        logger.Notification("[{0}] Model '{1}' compiled by OpenVINO ({2}) in {3} ms",
            DiffusionPaths.ModId, name, ModelAssetManager.HumanBytes(new FileInfo(modelPath).Length),
            stopwatch.ElapsedMilliseconds);
    }

    /// <inheritdoc/>
    public string Backend { get; }

    /// <summary>How many times a failed worker has been replaced.</summary>
    public int Restarts => Volatile.Read(ref _restarts);

    /// <inheritdoc/>
    public long RunCount => Interlocked.Read(ref _runCount);

    /// <inheritdoc/>
    public long RunItems => Interlocked.Read(ref _runItems);

    /// <inheritdoc/>
    public long RunMilliseconds =>
        Interlocked.Read(ref _runStopwatchTicks) * 1000 / Stopwatch.Frequency;

    /// <inheritdoc/>
    public float[] RunModel(float[] x, long[] xShape, float[] noiseLabels,
                            float[][] condInputs, long[][] condShapes)
    {
        int condCount = condInputs?.Length ?? 0;
        var inputs = new List<(float[], long[])>(2 + condCount)
        {
            (x, xShape),
            (noiseLabels, new long[] { noiseLabels.Length })
        };
        for (int i = 0; i < condCount; i++) inputs.Add((condInputs[i], condShapes[i]));

        long started = Stopwatch.GetTimestamp();
        long inferenceTicks = 0;
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                long inferenceStarted = Stopwatch.GetTimestamp();
                float[] output = RunOrRestart(inputs);
                inferenceTicks = Stopwatch.GetTimestamp() - inferenceStarted;
                return output;
            }
        }
        finally
        {
            Interlocked.Increment(ref _runCount);
            Interlocked.Add(ref _runItems,
                xShape != null && xShape.Length > 0 ? xShape[0] : 0);
            Interlocked.Add(ref _runStopwatchTicks, Stopwatch.GetTimestamp() - started);

            // The device was busy for the run; time spent waiting on the gate leaves it idle.
            if (inferenceTicks > 0) InferenceThrottle.AfterRun(inferenceTicks);
        }
    }

    /// <summary>
    /// Runs the model; if its worker fails, replaces the worker and runs it again. Stops the game if the
    /// fresh worker will not compile or fails the run too. Called under <see cref="_gate"/>.
    /// </summary>
    /// <param name="inputs">Tensors in the graph's input order.</param>
    /// <returns>The model's output.</returns>
    /// <exception cref="ObjectDisposedException">The world closed during a restart.</exception>
    private float[] RunOrRestart(IReadOnlyList<(float[] Data, long[] Shape)> inputs)
    {
        OpenVinoWorkerException first;
        try
        {
            return _runtime.Run(inputs);
        }
        catch (OpenVinoWorkerException e)
        {
            first = e;
        }

        _logger.Warning("[{0}] OpenVINO failed while running '{1}'; restarting its worker. Cause: {2}",
            DiffusionPaths.ModId, _name, first.Message);
        _runtime.Dispose();
        _runtime = null;

        try
        {
            _runtime = _startWorker(_stopping.Token);
            Interlocked.Increment(ref _restarts);
            return _runtime.Run(inputs);
        }
        catch (Exception e) when (e is OperationCanceledException || _stopping.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(OpenVinoModel));
        }
        catch (Exception second)
        {
            throw DiffusionFailure.Fatal(_logger,
                $"OpenVINO failed while running '{_name}', also after restarting its worker.",
                new AggregateException(first, second));
        }
    }

    /// <summary>Abandons a restart in progress, then ends the worker. Safe to call twice.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0) return;
        _stopping.Cancel();
        lock (_gate)
        {
            _disposed = true;
            _runtime?.Dispose();
            _runtime = null;
            _stopping.Dispose();
        }
    }
}
