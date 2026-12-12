using System;
using System.Collections.Generic;
using System.Threading;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Native;
using VSTerrainDiffusion.Pipeline.Rivers;

namespace VSTerrainDiffusion.Pipeline;

/// <summary>
/// Owns the model graphs used by <see cref="WorldPipeline"/> (coarse, base and decoder; in a world
/// that carves rivers, the river model in the base's place), and the <see cref="InferenceWorker"/> they run in. Loading happens once per world on a background
/// thread; anything that needs the models waits on <see cref="Await"/>. <see cref="Shutdown"/>
/// ends the worker, and the native runtime with it.
/// </summary>
public sealed class PipelineModels : IDisposable
{
    /// <summary>Guards every static load field below.</summary>
    private static readonly object Gate = new();

    /// <summary>The loaded models, or null.</summary>
    private static volatile PipelineModels _instance;

    /// <summary>The loader thread, while one owns the load.</summary>
    private static Thread _loadThread;

    /// <summary>Set when the current load finishes, succeeded or not. Replaced for each new load.</summary>
    private static volatile ManualResetEventSlim Loaded = new(false);

    /// <summary>Backing field of <see cref="LoadFailure"/>.</summary>
    private static volatile Exception _loadFailure;

    /// <summary>Cancels the current load; null when none is running.</summary>
    private static CancellationTokenSource _loadCancellation;

    /// <summary>
    /// A load requested while a cancelled one was still unwinding; started when it finishes.
    /// </summary>
    private static ILogger _pendingLoadLogger;

    /// <summary>
    /// Bumped by each load and by <see cref="Shutdown"/>, so a stale loader can tell it lost.
    /// </summary>
    private static int _loadGeneration;

    /// <summary>The coarse model: climate and low-resolution elevation from conditioning.</summary>
    public IModelRunner Coarse { get; private set; }

    /// <summary>Which coarse model <see cref="Coarse"/> is: its channels and their statistics.</summary>
    public CoarseModelSpec CoarseSpec { get; private set; } = CoarseModelSpec.Annual;

    /// <summary>The base model: latents at full resolution from the coarse output.</summary>
    public IModelRunner Base { get; private set; }

    /// <summary>The decoder: elevation from the base model's latents.</summary>
    public IModelRunner Decoder { get; private set; }

    /// <summary>
    /// The base model with the river control adapter (<see cref="RiverControlConfig"/>), or null unless
    /// the world's base model carves rivers. Its inputs are the base's plus the control image and its strength.
    /// </summary>
    public IModelRunner Controlled { get; private set; }

    /// <summary>
    /// The river model when the world's base model carves rivers, or null: <see cref="Controlled"/> is its steered view and
    /// <see cref="Base"/> its bare one, so the base model itself is not loaded. Owned here; a
    /// <see cref="WithCoarse"/> copy shares it without owning it.
    /// </summary>
    private RiverModel _riverModel;

    /// <summary>The process the models run in. Shared by <see cref="WithCoarse"/> copies, owned here.</summary>
    public InferenceWorker Worker { get; private set; }

    /// <summary>Built by <see cref="Load"/> and <see cref="WithCoarse"/> only.</summary>
    private PipelineModels() { }

    /// <summary>
    /// These models with a coarse model of its own, for a pipeline that only ever runs the coarse
    /// stage alongside another. The shared models are not owned by the copy: dispose
    /// <paramref name="coarse"/> separately, never the copy.
    /// </summary>
    internal PipelineModels WithCoarse(IModelRunner coarse) =>
        new() { Coarse = coarse, CoarseSpec = CoarseSpec, Base = Base, Decoder = Decoder, Controlled = Controlled, Worker = Worker };

    /// <summary>True once the models are resident and ready to run.</summary>
    public static bool IsReady => _instance != null;

    /// <summary>Set when loading failed; the mod reports this instead of stalling worldgen forever.</summary>
    public static Exception LoadFailure => _loadFailure;

    /// <summary>
    /// Kicks off asset download, native runtime preparation, the worker and model loading on a
    /// background thread. Returns immediately.
    /// </summary>
    public static void BeginLoad(ILogger logger)
    {
        lock (Gate)
        {
            if (_instance != null) return;
            if (_loadThread != null)
            {
                // Shutdown may invalidate a load that has not noticed yet, part way through a
                // download or a worker request. Queue this request; the old loader starts it once
                // its partial models and worker are disposed.
                if (_loadThread.IsAlive && _loadCancellation?.IsCancellationRequested == true)
                {
                    if (_pendingLoadLogger == null)
                    {
                        _pendingLoadLogger = logger;
                        Loaded = new ManualResetEventSlim(false);
                        _loadFailure = null;
                    }
                }
                return;
            }

            StartLoadLocked(logger);
        }
    }

    /// <summary>
    /// Starts a new loader thread for a new load generation. Called under <see cref="Gate"/>.
    /// </summary>
    /// <param name="logger">The server log.</param>
    /// <param name="completionAlreadyPrepared">
    /// True when <see cref="BeginLoad"/> already replaced <see cref="Loaded"/> and cleared the failure for a
    /// queued load.
    /// </param>
    private static void StartLoadLocked(ILogger logger, bool completionAlreadyPrepared = false)
    {
        if (!completionAlreadyPrepared)
        {
            Loaded = new ManualResetEventSlim(false);
            _loadFailure = null;
        }
        var cancellation = new CancellationTokenSource();
        _loadCancellation = cancellation;
        int generation = ++_loadGeneration;
        _loadThread = new Thread(() => Load(logger, generation, cancellation))
        {
            Name = "terrain-diffusion-model-load",
            IsBackground = true
        };
        _loadThread.Start();
    }

    /// <summary>
    /// ONNX Runtime's CPU kernels widen fp16 back to float, so on a CPU provider it costs speed and
    /// still changes the terrain.
    /// </summary>
    private static void WarnIfHalfPrecisionOnCpu(ILogger logger)
    {
        if (OnnxRuntimeBootstrap.Provider is not (InferenceProvider.Cpu or InferenceProvider.OpenVino)) return;

        InferenceSettings config = InferenceSettings.Current;
        BaseModelSpec baseModel = config.BaseSpec;
        var half = new List<string>();
        if (baseModel.Precision == "fp16") half.Add(baseModel.CarvesRivers ? "river base" : "base");
        if (config.DecoderPrecision == "fp16") half.Add("decoder");
        if (half.Count == 0) return;

        logger.Warning(
            "[{0}] FP16 is selected for the {1} model(s) but inference runs on {2}, which widens half precision " +
            "back to float: slower than FP32 and still different terrain. Use a GPU provider, or FP32 models " +
            "({3} for the base).",
            DiffusionPaths.ModId, string.Join(" and ", half), OnnxRuntimeBootstrap.Provider, BaseModelSpec.OriginalFp32.Code);
    }

    /// <summary>
    /// INT8 is a smaller decoder for CPU-only servers. Set on a world that resolved a GPU provider it
    /// still runs, but the choice was probably made for another machine, so say so.
    /// </summary>
    private static void WarnIfInt8OnGpu(ILogger logger)
    {
        if (InferenceSettings.Current.DecoderPrecision != "int8") return;
        if (OnnxRuntimeBootstrap.Provider is InferenceProvider.Cpu or InferenceProvider.OpenVino) return;

        logger.Warning(
            "[{0}] the decoder is set to INT8, which is meant for CPU-only servers, but inference runs on {1}. " +
            "Nothing selects INT8 on its own: it is this world's {2}.",
            DiffusionPaths.ModId, OnnxRuntimeBootstrap.Provider, InferenceSettings.Code(nameof(InferenceSettings.DecoderPrecision)));
    }

    /// <summary>
    /// The loader thread: assets, worker, then the three models. Publishes them unless <see cref="Shutdown"/>
    /// or a newer load overtook it, and disposes whatever it built otherwise.
    /// </summary>
    /// <param name="logger">The server log.</param>
    /// <param name="generation">This load's generation.</param>
    /// <param name="cancellation">This load's cancellation, which it disposes.</param>
    private static void Load(ILogger logger, int generation, CancellationTokenSource cancellation)
    {
        PipelineModels loading = null;
        try
        {
            CancellationToken token = cancellation.Token;
            ModelAssetManager.EnsureAssetsReady(logger, token);
            loading = new PipelineModels
            {
                Worker = StartWorker(logger, token),
                CoarseSpec = InferenceSettings.Current.CoarseModel
            };
            token.ThrowIfCancellationRequested();

            // Closes off whichever of the two downloads announced itself. Nothing is said at all on
            // a server that already had its files.
            if (ModelAssetManager.Downloaded || OnnxRuntimeBootstrap.Downloaded)
            {
                LoadingNotice.Post(logger, "Downloads complete.");
            }

            logger.Notification("[{0}] Model graph loading: {1}", DiffusionPaths.ModId,
                InferenceSettings.Current.ModelLoadMode);
            string decoderPath = ModelAssetManager.ResolveDecoderPath(logger);
            string coarsePath = ModelAssetManager.ResolveCoarsePath(logger);
            // The river model is the base model too (RiverModel.Bare), so a world that carves rivers
            // loads no other base model.
            string basePath = ModelAssetManager.ResolveBasePath(logger);
            bool carvesRivers = InferenceSettings.Current.BaseSpec.CarvesRivers;
            WarnIfHalfPrecisionOnCpu(logger);
            WarnIfInt8OnGpu(logger);
            if (OnnxRuntimeBootstrap.Provider == InferenceProvider.OpenVino)
            {
                loading.Decoder = LoadOpenVinoOrCpu(
                    loading.Worker, decoderPath, decoderPath, "decoder", logger, token);
                token.ThrowIfCancellationRequested();

                // OpenVINO is effectively tied with ONNX Runtime on the FP32 coarse and base
                // graphs, while compiling the 1.9 GB base graph needs substantially more memory.
                // Load the decoder first so its temporary compilation work does not overlap the
                // base model's resident CPU session.
                loading.Coarse = new OnnxModel(loading.Worker, coarsePath, "coarse", logger, token);
                token.ThrowIfCancellationRequested();
                loading.LoadBase(basePath, carvesRivers, logger, token);
            }
            else
            {
                loading.Coarse = new OnnxModel(loading.Worker, coarsePath, "coarse", logger, token);
                token.ThrowIfCancellationRequested();
                loading.LoadBase(basePath, carvesRivers, logger, token);
                token.ThrowIfCancellationRequested();
                loading.Decoder = new OnnxModel(loading.Worker, decoderPath, "decoder", logger, token);
            }

            token.ThrowIfCancellationRequested();
            lock (Gate)
            {
                if (generation != _loadGeneration || !ReferenceEquals(_loadCancellation, cancellation)) return;
                logger.Notification(
                    "[{0}] Terrain Diffusion models ready (coarse: {1}, {2}: {3}, decoder: {4})",
                    DiffusionPaths.ModId, loading.Coarse.Backend,
                    loading._riverModel == null ? "base" : "river model, also the base",
                    loading.Base.Backend, loading.Decoder.Backend);
                _instance = loading;
                loading = null;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Server shutdown invalidated this load generation. Its partial models are disposed below.
        }
        catch (Exception e)
        {
            bool current;
            lock (Gate)
            {
                current = generation == _loadGeneration && ReferenceEquals(_loadCancellation, cancellation);
                if (current) _loadFailure = e;
            }
            if (current)
                logger.Error("[{0}] Failed to load the Terrain Diffusion models: {1}", DiffusionPaths.ModId, e);
        }
        finally
        {
            try
            {
                loading?.Dispose();
            }
            finally
            {
                lock (Gate)
                {
                    bool current = generation == _loadGeneration &&
                                   ReferenceEquals(_loadCancellation, cancellation);
                    if (current)
                    {
                        // Model construction and partial cleanup are complete before this lock.
                        // Clear ownership here, rather than on physical thread exit, so Shutdown
                        // cannot catch the thread in its harmless epilogue and defer cleanup forever.
                        _loadCancellation = null;
                        _loadThread = null;
                        Loaded.Set();
                    }
                    else if (ReferenceEquals(_loadThread, Thread.CurrentThread))
                    {
                        if (ReferenceEquals(_loadCancellation, cancellation)) _loadCancellation = null;
                        _loadThread = null;

                        ILogger pending = _pendingLoadLogger;
                        _pendingLoadLogger = null;
                        if (pending != null) StartLoadLocked(pending, completionAlreadyPrepared: true);
                    }
                }
                cancellation.Dispose();
            }
        }
    }

    /// <summary>
    /// A worker running the runtime this world asked for. A compatible provider whose runtime does
    /// not load there - a library that will not open, a plugin that will not register - gives way
    /// to <see cref="OnnxRuntimeBootstrap.FallbackFor"/> in a fresh worker, for this world only.
    /// </summary>
    private static InferenceWorker StartWorker(ILogger logger, CancellationToken cancellation)
    {
        RuntimePlan plan = OnnxRuntimeBootstrap.Prepare(logger, cancellation);
        InferenceWorker worker;
        try
        {
            worker = InferenceWorker.Start(plan, logger, cancellation);
        }
        catch (InferenceWorkerException e) when (plan.Provider != InferenceProvider.Cpu)
        {
            InferenceProvider fallback = OnnxRuntimeBootstrap.FallbackFor(plan.Provider, logger);
            OnnxRuntimeBootstrap.WarnFallback(plan.Provider, fallback, e, logger);
            plan = OnnxRuntimeBootstrap.Prepare(fallback, logger, cancellation);
            worker = InferenceWorker.Start(plan, logger, cancellation);
        }

        OnnxRuntimeBootstrap.Use(plan);
        return worker;
    }

    /// <summary>
    /// Compiles a model with OpenVINO, falling back to ONNX Runtime on the CPU if it will not compile.
    /// </summary>
    /// <param name="worker">The ONNX Runtime worker.</param>
    /// <param name="openVinoPath">The graph for OpenVINO.</param>
    /// <param name="cpuPath">
    /// The graph for the CPU fallback; null to reuse <paramref name="openVinoPath"/>.
    /// </param>
    /// <param name="name">The model's role.</param>
    /// <param name="logger">The server log.</param>
    /// <param name="cancellation">Abandons the load.</param>
    private static IModelRunner LoadOpenVinoOrCpu(InferenceWorker worker, string openVinoPath, string cpuPath,
                                                   string name, ILogger logger,
                                                   CancellationToken cancellation)
    {
        try
        {
            return new OpenVinoModel(
                worker, openVinoPath, cpuPath ?? openVinoPath, name, logger, cancellation);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            cancellation.ThrowIfCancellationRequested();
            logger.Warning(
                "[{0}] OpenVINO could not compile '{1}' ({2}); using ONNX Runtime CPU for this model. " +
                "This provider change can alter newly generated terrain slightly.",
                DiffusionPaths.ModId, name, e.Message);
            return new OnnxModel(worker, cpuPath ?? openVinoPath, name, logger, cancellation);
        }
    }

    /// <summary>Blocks until loading finishes, then returns the models or throws the load failure.</summary>
    public static PipelineModels Await()
    {
        if (_instance != null) return _instance;
        ManualResetEventSlim loaded = Loaded;
        loaded.Wait();
        if (_instance != null) return _instance;
        throw new InvalidOperationException(
            "Terrain Diffusion models are unavailable", _loadFailure);
    }

    /// <summary>
    /// Loads the world's base model. The river model (<see cref="BaseModelSpec.RiversFp16"/>) is loaded
    /// in the base's place: its steered view becomes <see cref="Controlled"/> and its bare view, the
    /// adapter switched off, <see cref="Base"/>, so one graph holds the base's weights, not two.
    /// </summary>
    /// <param name="path">The base model's file (<see cref="ModelAssetManager.ResolveBasePath"/>).</param>
    /// <param name="carvesRivers">Whether it is the river model.</param>
    /// <param name="logger">The server log.</param>
    /// <param name="cancellation">Cancels the load.</param>
    private void LoadBase(string path, bool carvesRivers, ILogger logger, CancellationToken cancellation)
    {
        if (!carvesRivers)
        {
            Base = new OnnxModel(Worker, path, "base", logger, cancellation);
            return;
        }

        _riverModel = new RiverModel(new OnnxModel(Worker, path, "controlled", logger, cancellation),
                                     WorldPipelineModelConfig.Instance.LatentCompression);
        Base = _riverModel.Bare;
        Controlled = _riverModel.Steered;
    }

    /// <summary>Disposes the models, then the worker they ran in.</summary>
    public void Dispose()
    {
        Coarse?.Dispose();
        Base?.Dispose();
        Decoder?.Dispose();
        Controlled?.Dispose();
        _riverModel?.Dispose();

        // Last: the models above unload in it, and its exit is what frees the native runtime.
        Worker?.Dispose();
        if (ReferenceEquals(_instance, this)) _instance = null;
    }

    /// <summary>Drops the shared instance; used when the server shuts down.</summary>
    public static void Shutdown()
    {
        lock (Gate)
        {
            ++_loadGeneration;
            _loadCancellation?.Cancel();
            _pendingLoadLogger = null;
            _instance?.Dispose();
            _instance = null;
            _loadFailure = new OperationCanceledException(
                "Terrain Diffusion model loading was cancelled because the server is shutting down.");
            Loaded.Set();

            // A live loader disposes its partial models and worker, and clears the thread, in its
            // finally block. If it is already stopped, there is nothing left to wait for.
            if (_loadThread == null || !_loadThread.IsAlive)
            {
                _loadThread = null;
                _loadCancellation = null;
            }
        }
    }
}
