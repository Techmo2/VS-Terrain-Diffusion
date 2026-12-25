using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Native;

namespace VSTerrainDiffusion.Pipeline;

/// <summary>
/// A single ONNX graph, run in the <see cref="InferenceWorker"/>. The session and its execution
/// provider live there; this side names the graph, sends the tensors and keeps the counts.
/// </summary>
public sealed class OnnxModel : IModelRunner
{
    /// <summary>Backing field of <see cref="ActiveProvider"/>.</summary>
    private static volatile InferenceProvider _activeProvider = InferenceProvider.Cpu;

    /// <summary>The worker process the session lives in.</summary>
    private readonly InferenceWorker _worker;

    /// <summary>The worker's handle for this model.</summary>
    private readonly int _id;

    /// <summary>Set once the worker has been told to unload the model.</summary>
    private bool _disposed;

    /// <summary>Backing field of <see cref="RunCount"/>.</summary>
    private long _runCount;

    /// <summary>Backing field of <see cref="RunItems"/>.</summary>
    private long _runItems;

    /// <summary>Run time reported by the worker, summed.</summary>
    private long _runNanoseconds;

    /// <summary>
    /// Loads a graph into the worker, which creates its session on the worker's provider. A provider that
    /// cannot take it fails the load (<see cref="InferenceWorker"/> restarts the worker once, then stops the
    /// game).
    /// </summary>
    /// <param name="worker">The worker to load into.</param>
    /// <param name="modelFilePath">The .onnx file.</param>
    /// <param name="name">
    /// The model's role ("coarse", "base" or "decoder"); names the optimised cache file and the TensorRT RTX
    /// shape profile.
    /// </param>
    /// <param name="logger">The server log.</param>
    /// <param name="cancellation">Abandons the load.</param>
    public OnnxModel(InferenceWorker worker, string modelFilePath, string name, ILogger logger,
                     CancellationToken cancellation = default)
    {
        _worker = worker;
        InferenceSettings settings = InferenceSettings.Current;
        (string Min, string Max)? profile = TensorRtShapeProfiles.For(name);

        var spec = new ModelSpec
        {
            Name = name,
            SourcePath = Path.GetFullPath(modelFilePath),
            // TensorRT RTX cannot import ONNX Runtime's contrib ops (QuickGelu and friends), and
            // every fused node it cannot take splits the engine. Hand it the model as exported, and
            // MIGraphX likewise, which compiles whole graphs and has no kernels for those ops either.
            OptimizedPath = worker.Provider is InferenceProvider.TensorRtRtx or InferenceProvider.Migraphx
                ? null
                : OptimizedPath(modelFilePath, name, worker.Provider, logger),
            BasicOptimizationsOnly = !CachesExtendedOptimizations(worker.Provider),
            LoadFromFile = settings.ModelLoadMode != "memory",
            Offload = settings.OffloadModels,
            CpuThreads = settings.CpuThreadsOr(0),
            TensorRtRtxCacheDirectory = OnnxRuntimeBootstrap.TensorRtRtxCacheDirectory,
            MigraphxCacheDirectory = MigraphxFusion.CacheDirectory(OnnxRuntimeBootstrap.MigraphxCacheDirectory, settings.MigraphxFusion),
            TensorRtRtxProfileMin = profile?.Min,
            TensorRtRtxProfileMax = profile?.Max
        };

        (_id, ModelInfo info) = worker.LoadModel(spec, cancellation);
        Backend = info.Backend;
        _activeProvider = info.ActiveProvider;
    }

    /// <summary>
    /// The provider the latest model loaded on: the plan's, or the CPU for OpenVINO's ONNX Runtime models.
    /// Sizes the pipeline's batches and tiles.
    /// </summary>
    public static InferenceProvider ActiveProvider => _activeProvider;

    /// <inheritdoc/>
    public string Backend { get; }

    /// <summary>Number of completed inference calls since this model was loaded.</summary>
    public long RunCount => Interlocked.Read(ref _runCount);

    /// <summary>Milliseconds spent inside ONNX Runtime, in the worker, not counting the trip there.</summary>
    public long RunMilliseconds => Interlocked.Read(ref _runNanoseconds) / 1_000_000;

    /// <summary>Total batch items processed by completed inference calls.</summary>
    public long RunItems => Interlocked.Read(ref _runItems);

    /// <summary>Runs the graph with the pipeline's (x, noise_labels, cond_0..cond_n) signature.</summary>
    public float[] RunModel(float[] x, long[] xShape, float[] noiseLabels,
                            float[][] condInputs, long[][] condShapes) =>
        RunModel(x, xShape, noiseLabels, condInputs, condShapes, out _);

    /// <summary>
    /// <see cref="RunModel(float[], long[], float[], float[][], long[][])"/>, also giving the time this call
    /// spent inside ONNX Runtime, for a caller that keeps counters of its own (one graph run two ways).
    /// </summary>
    /// <param name="x">The noisy input, NCHW.</param>
    /// <param name="xShape">Shape of <paramref name="x"/>; its first dimension is the batch size.</param>
    /// <param name="noiseLabels">One noise level per batch item.</param>
    /// <param name="condInputs">The conditioning tensors, in graph input order; may be null.</param>
    /// <param name="condShapes">Shape of each conditioning tensor.</param>
    /// <param name="elapsedNanoseconds">Nanoseconds inside ONNX Runtime, in the worker.</param>
    /// <returns>The graph's single output, flattened.</returns>
    public float[] RunModel(float[] x, long[] xShape, float[] noiseLabels,
                            float[][] condInputs, long[][] condShapes, out long elapsedNanoseconds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int condCount = condInputs?.Length ?? 0;
        var inputs = new List<(float[], long[])>(2 + condCount)
        {
            (x, xShape),
            (noiseLabels, new long[] { noiseLabels.Length })
        };
        for (int i = 0; i < condCount; i++) inputs.Add((condInputs[i], condShapes[i]));

        float[] output = _worker.Run(_id, inputs, out elapsedNanoseconds);

        Interlocked.Add(ref _runNanoseconds, elapsedNanoseconds);
        Interlocked.Increment(ref _runCount);
        Interlocked.Add(ref _runItems, xShape[0]);

        // The device was busy for the run itself; the trip through the pipes left it idle.
        InferenceThrottle.AfterRun(elapsedNanoseconds * Stopwatch.Frequency / 1_000_000_000);
        return output;
    }

    /// <summary>
    /// Whether the cached graph may carry ONNX Runtime's extended optimisations, or only its basic ones.
    ///
    /// The extended level fuses nodes according to the provider each one is assigned to, and the worker
    /// writes the cache from a session with no provider appended, so every fusion in it is the CPU's.
    /// That is only safe where the session runs on the CPU (OpenVINO shares the CPU cache). Anywhere
    /// else the fused nodes may have no kernel: the river-aware base model has a convolution feeding a
    /// Tanh, the CPU fuses the pair, the CUDA provider's fused convolution supports no Tanh, and new
    /// worlds, which run that model by default, fell back to the CPU on "auto" on Linux. Other
    /// providers therefore cache only the basic, provider-independent passes, such as constant
    /// folding; their sessions still load at the full level and fuse what their own provider supports.
    /// </summary>
    /// <param name="provider">The provider sessions are planned to run on.</param>
    /// <returns>True for the CPU and OpenVINO.</returns>
    private static bool CachesExtendedOptimizations(InferenceProvider provider) =>
        provider is InferenceProvider.Cpu or InferenceProvider.OpenVino;

    /// <summary>
    /// Where the worker caches this graph after ONNX Runtime's optimiser has run over it, keyed by
    /// the graph's contents, the runtime version, the provider it was optimised for and, for an
    /// accelerated provider, "basic" (<see cref="CachesExtendedOptimizations"/>).
    ///
    /// Deletes the cache an accelerated provider kept under the old name, without the level: built
    /// at the extended level, it is the one that could carry fusions the provider cannot run, and
    /// nothing reads it any more.
    /// </summary>
    /// <param name="sourcePath">The graph as downloaded.</param>
    /// <param name="name">The model's role, which starts the file name.</param>
    /// <param name="provider">The provider sessions are planned to run on.</param>
    /// <param name="logger">The server log, for the deletion.</param>
    /// <returns>The cache file's path.</returns>
    private static string OptimizedPath(string sourcePath, string name, InferenceProvider provider, ILogger logger)
    {
        string hash = ModelAssetManager.Sha256Hex(sourcePath)[..16];
        if (provider == InferenceProvider.OpenVino) provider = InferenceProvider.Cpu;
        string stem = $"{name}-{OnnxRuntimeBootstrap.OnnxRuntimeVersion}-{provider}";
        if (CachesExtendedOptimizations(provider))
            return CachePath($"{stem}-{hash}.onnx");

        DeleteStaleCache(CachePath($"{stem}-{hash}.onnx"), logger);
        return CachePath($"{stem}-basic-{hash}.onnx");
    }

    /// <summary>A file in the optimised graph cache, named in lower case.</summary>
    /// <param name="fileName">The file's name.</param>
    /// <returns>Its path.</returns>
    private static string CachePath(string fileName) =>
        Path.Combine(DiffusionPaths.OptimizedModelDirectory, fileName.ToLowerInvariant());

    /// <summary>Deletes an obsolete cache file if there is one. A file that will not go is left.</summary>
    /// <param name="path">The file.</param>
    /// <param name="logger">The server log.</param>
    private static void DeleteStaleCache(string path, ILogger logger)
    {
        if (!File.Exists(path)) return;
        try
        {
            File.Delete(path);
            logger.Notification("[{0}] Deleted the obsolete optimised graph '{1}'.",
                DiffusionPaths.ModId, Path.GetFileName(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.Warning("[{0}] Could not delete the obsolete optimised graph '{1}': {2}",
                DiffusionPaths.ModId, Path.GetFileName(path), e.Message);
        }
    }

    /// <summary>Unloads the model from the worker. Safe to call twice.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _worker.Unload(_id);
    }
}
