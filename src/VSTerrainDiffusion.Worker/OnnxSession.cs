using System.Diagnostics;
using Microsoft.ML.OnnxRuntime;

namespace VSTerrainDiffusion.Native;

/// <summary>
/// A single ONNX graph plus its inference session, inside the worker.
///
/// Normally every model keeps its session for the life of the worker, because generating one
/// terrain tile runs two or three of them and rebuilding a session for a graph of most of a
/// gigabyte costs far more than the inference does. <see cref="ModelSpec.Offload"/> trades that
/// away on a card too small to hold all three: a session is created on demand, evicting whichever
/// model held the accelerated-provider slot before. Graphs may stay in memory to make that switch
/// cheap, or be opened from their files to save system RAM.
/// </summary>
internal sealed class OnnxSession : IDisposable
{
    /// <summary>Guards the accelerated-provider slot shared by offloaded models.</summary>
    private static readonly object ProviderSlotLock = new();

    /// <summary>The offloaded model whose session holds the slot, or null.</summary>
    private static OnnxSession? _providerSlotHolder;

    /// <summary>The session in the slot, or null.</summary>
    private static InferenceSession? _activeProviderSession;

    /// <summary>
    /// Set the first time an accelerated session cannot be created (a mismatched runtime, missing
    /// device or exhausted memory). Everything falls back to CPU rather than failing world generation.
    /// </summary>
    private static volatile bool _providerUnavailable;

    /// <summary>The provider sessions are created with, from the game's plan.</summary>
    internal static InferenceProvider Provider { get; set; } = InferenceProvider.Cpu;

    /// <summary>
    /// The name the TensorRT RTX plugin registered its devices under, from the game's plan.
    /// </summary>
    internal static string? TensorRtRtxEpName { get; set; }

    /// <summary>What the game asked for.</summary>
    private readonly ModelSpec _spec;

    /// <summary>
    /// The graph sessions are created from: the optimised copy if there is one, else the source.
    /// </summary>
    private readonly string _graphPath;

    /// <summary>
    /// The graph in memory, for offloaded models that recreate sessions often; null when opened from file.
    /// </summary>
    private byte[]? _graphBytes;

    /// <summary>The graph's size, for the log.</summary>
    private readonly long _graphSize;

    /// <summary>The session used for every run, unless the model is offloaded.</summary>
    private InferenceSession? _residentSession;

    /// <summary>Whether <see cref="Dispose"/> has run.</summary>
    private bool _disposed;

    /// <summary>
    /// Set when TensorRT RTX refused this graph and its sessions run on the CUDA provider instead
    /// (<see cref="CreateCudaInstead"/>); the other models keep TensorRT RTX.
    /// </summary>
    private bool _onCuda;

    /// <summary>Names of this graph's inputs, in declaration order.</summary>
    private readonly List<string> _inputNames = new();

    /// <summary>The one output fetched (the graph's first), or none.</summary>
    private readonly string[] _outputNames;

    /// <summary>Reused across runs, which the worker serialises per model.</summary>
    private readonly RunOptions _runOptions = new();

    /// <summary>Input tensors of the run in progress; reused to avoid a list per run.</summary>
    private readonly List<OrtValue> _inputValues = new();

    /// <summary>
    /// Prepares the graph, optimising it once if asked, and creates the first session. A cached optimised
    /// graph that will not load is rebuilt.
    /// </summary>
    /// <param name="spec">What to load.</param>
    internal OnnxSession(ModelSpec spec)
    {
        _spec = spec;

        var stopwatch = Stopwatch.StartNew();
        bool offloadProvider = ConfiguredProviderEnabled && !spec.CpuOnly && spec.Offload;
        _graphPath = spec.OptimizedPath == null
            ? spec.SourcePath
            : OptimizeAtRuntime(spec.SourcePath, spec.OptimizedPath, spec.Name, CacheLevel(spec));
        _graphSize = new FileInfo(_graphPath).Length;
        _graphBytes = spec.LoadFromFile ? null : File.ReadAllBytes(_graphPath);

        // Always create one session up front: it validates the graph and, for the CPU/no-offload
        // paths, is the session used for every run.
        InferenceSession probe;
        bool providerUnavailableBeforeProbe = _providerUnavailable;
        try
        {
            probe = CreateSession(configured: !offloadProvider);
        }
        catch (Exception e) when (!SamePath(_graphPath, spec.SourcePath))
        {
            WorkerLog.Warning($"Cached optimised graph for '{spec.Name}' could not be loaded ({e.Message}); rebuilding it");
            _providerUnavailable = providerUnavailableBeforeProbe;
            _graphPath = OptimizeAtRuntime(spec.SourcePath, spec.OptimizedPath!, spec.Name, CacheLevel(spec), rebuild: true);
            _graphSize = new FileInfo(_graphPath).Length;
            _graphBytes = spec.LoadFromFile ? null : File.ReadAllBytes(_graphPath);
            probe = CreateSession(configured: !offloadProvider);
        }

        foreach (string inputName in probe.InputNames) _inputNames.Add(inputName);
        _outputNames = probe.OutputNames.Count > 0 ? new[] { probe.OutputNames[0] } : Array.Empty<string>();

        if (offloadProvider)
        {
            // Only the metadata was needed; accelerated sessions are created per slot claim.
            probe.Dispose();
            WorkerLog.Notification($"Model '{spec.Name}' prepared ({Bytes(_graphSize)}) in {stopwatch.ElapsedMilliseconds} ms");
        }
        else
        {
            _residentSession = probe;

            // This session lasts as long as the model does, so nothing will ask for the graph again.
            _graphBytes = null;

            WorkerLog.Notification($"Model '{spec.Name}' loaded on {ModelProvider} " +
                                   $"({Bytes(_graphSize)}) in {stopwatch.ElapsedMilliseconds} ms");
        }
    }

    /// <summary>
    /// Whether sessions may use the planned accelerated provider: it is not the CPU and has not failed.
    /// </summary>
    private static bool ConfiguredProviderEnabled =>
        Provider is not (InferenceProvider.Cpu or InferenceProvider.OpenVino) && !_providerUnavailable;

    /// <summary>Whether this model's sessions use the accelerated provider.</summary>
    private bool UsesConfiguredProvider => ConfiguredProviderEnabled && !_spec.CpuOnly;

    /// <summary>The provider actually in use, which is CPU if the requested provider was unusable.</summary>
    internal static InferenceProvider ActiveProvider => _providerUnavailable ? InferenceProvider.Cpu : Provider;

    /// <summary>The provider this model's sessions run on.</summary>
    private InferenceProvider ModelProvider =>
        !UsesConfiguredProvider ? InferenceProvider.Cpu : _onCuda ? InferenceProvider.Cuda : ActiveProvider;

    /// <summary>What to report to the game about this model.</summary>
    internal ModelInfo Info => new()
    {
        Backend = $"ONNX Runtime {ModelProvider}",
        ActiveProvider = ModelProvider
    };

    /// <summary>
    /// Creates a session, on the accelerated provider if asked and available. A provider that fails is marked
    /// unusable for the rest of the worker's life and the session falls back to the CPU - except that a graph
    /// TensorRT RTX refuses runs on the CUDA provider when it can (<see cref="CreateCudaInstead"/>).
    /// </summary>
    /// <param name="configured">Whether to try the accelerated provider.</param>
    /// <returns>The session.</returns>
    private InferenceSession CreateSession(bool configured)
    {
        if (configured && UsesConfiguredProvider)
        {
            if (_onCuda) return CreateSessionCore(InferenceProvider.Cuda);
            try
            {
                return CreateSessionCore(Provider);
            }
            catch (Exception e)
            {
                InferenceSession? cuda = Provider == InferenceProvider.TensorRtRtx ? CreateCudaInstead(e) : null;
                if (cuda != null) return cuda;

                _providerUnavailable = true;
                WorkerLog.Warning(
                    $"The {Provider} execution provider could not be initialised, so terrain generation will run on the CPU " +
                    $"(much slower). This provider change can alter newly generated terrain slightly. Cause: {e.Message}");
            }
        }

        return CreateSessionCore(null);
    }

    /// <summary>
    /// TensorRT RTX builds an engine per graph, and refuses some graphs outright while running the rest:
    /// FP8 needs an RTX 40-series or newer, and some quantized layer layouts it cannot compile at all (the
    /// quantization study's W8A8 and block-scaled graphs). Such a graph runs on ONNX Runtime's CUDA provider
    /// instead, which the TensorRT RTX worker's runtime build carries, still on the GPU: quantized layers are
    /// dequantized and run in float, slower than a fused kernel but far faster than the CPU. Only this model
    /// moves; the others keep TensorRT RTX.
    /// </summary>
    /// <param name="tensorRtError">Why TensorRT RTX refused the graph, for the log.</param>
    /// <returns>The CUDA session, or null when the CUDA provider cannot run it either.</returns>
    private InferenceSession? CreateCudaInstead(Exception tensorRtError)
    {
        try
        {
            InferenceSession session = CreateSessionCore(InferenceProvider.Cuda);
            _onCuda = true;
            WorkerLog.Warning(
                $"TensorRT RTX could not build '{_spec.Name}', so that model runs on the CUDA provider instead (slower); " +
                $"the other models stay on TensorRT RTX. Cause: {tensorRtError.Message}");
            return session;
        }
        catch (Exception cudaError)
        {
            WorkerLog.Warning($"The CUDA provider could not run '{_spec.Name}' either: {cudaError.Message}");
            return null;
        }
    }

    /// <summary>
    /// Selects the TensorRT RTX plugin provider, which is chosen by device rather than by name and
    /// needs a shape profile before it will build an engine.
    /// </summary>
    private void AppendTensorRtRtx(SessionOptions options)
    {
        string cache = _spec.TensorRtRtxCacheDirectory
                       ?? throw new InvalidOperationException("No TensorRT RTX engine cache directory");
        Directory.CreateDirectory(cache);
        var providerOptions = new Dictionary<string, string>
        {
            // Engines are built for this GPU and driver, then reused.
            { "nv_runtime_cache_path", cache },
            // Measured the same as the unbounded default; kept as a bound, since this mod has form
            // for workspace requests a 6 GB card cannot satisfy (see the cuDNN options below).
            { "nv_max_workspace_size", (256L * 1024 * 1024).ToString() }
        };

        if (_spec.TensorRtRtxProfileMin != null && _spec.TensorRtRtxProfileMax != null)
        {
            providerOptions["nv_profile_min_shapes"] = _spec.TensorRtRtxProfileMin;
            providerOptions["nv_profile_opt_shapes"] = _spec.TensorRtRtxProfileMax;
            providerOptions["nv_profile_max_shapes"] = _spec.TensorRtRtxProfileMax;
        }

        OrtEnv environment = OrtEnv.Instance();
        var devices = new List<OrtEpDevice>();
        foreach (OrtEpDevice device in environment.GetEpDevices())
        {
            if (device.EpName == TensorRtRtxEpName) devices.Add(device);
        }

        if (devices.Count == 0)
            throw new InvalidOperationException("The TensorRT RTX provider registered no devices");

        options.AppendExecutionProvider(environment, devices, providerOptions);
    }

    /// <summary>
    /// MIGraphX compiles each graph for the GPU the first time it sees an input shape, which can take
    /// minutes, so the compiled programs are cached on disk and reused by every later world.
    /// </summary>
    private void AppendMigraphx(SessionOptions options)
    {
        string cache = _spec.RocmCacheDirectory
                       ?? throw new InvalidOperationException("No MIGraphX cache directory");
        Directory.CreateDirectory(cache);
        options.AppendExecutionProvider("MIGraphX", new Dictionary<string, string>
        {
            { "device_id", "0" },
            { "migraphx_model_cache_dir", cache }
        });
    }

    /// <summary>Creates a session with the options for one provider.</summary>
    /// <param name="provider">The provider: the planned one, CUDA in its place (<see cref="CreateCudaInstead"/>), or null for the CPU.</param>
    /// <returns>The session.</returns>
    private InferenceSession CreateSessionCore(InferenceProvider? provider)
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
        };
        if (provider == null && _spec.CpuThreads > 0) options.IntraOpNumThreads = _spec.CpuThreads;

        if (provider != null)
        {
            switch (provider)
            {
                case InferenceProvider.Cuda:
                    using (var cuda = new OrtCUDAProviderOptions())
                    {
                        cuda.UpdateOptions(new Dictionary<string, string>
                        {
                            // Grow the arena only by what is requested; never pre-allocate all VRAM.
                            { "arena_extend_strategy", "kSameAsRequested" },
                            // Heuristic search starts fast and keeps cuDNN workspaces small. Both
                            // of the obvious alternatives were measured and rejected: EXHAUSTIVE
                            // with cudnn_conv_use_max_workspace bought about 2% overall and then
                            // asked for a 5 GB workspace for one decoder convolution, which fails
                            // outright on a 6 GB card; and turning off use_tf32 (on by default, and
                            // worth roughly a factor of two here) sends the same convolution down
                            // an algorithm that wants the same 5 GB. The default is the fast path.
                            { "cudnn_conv_algo_search", "HEURISTIC" },
                            { "do_copy_in_default_stream", "1" }
                        });
                        options.AppendExecutionProvider_CUDA(cuda);
                    }
                    break;

                case InferenceProvider.DirectMl:
                    // DirectML requires sequential execution and no memory-pattern reuse.
                    options.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
                    options.EnableMemoryPattern = false;
                    options.AppendExecutionProvider_DML(0);
                    break;

                case InferenceProvider.CoreMl:
                    // Subgraph mode lets CoreML take what it can and leaves the rest on CPU.
                    options.AppendExecutionProvider_CoreML(CoreMLFlags.COREML_FLAG_ENABLE_ON_SUBGRAPH);
                    break;

                case InferenceProvider.TensorRtRtx:
                    AppendTensorRtRtx(options);
                    break;

                case InferenceProvider.Rocm:
                    AppendMigraphx(options);
                    break;
            }
        }

        try
        {
            return _graphBytes == null
                ? new InferenceSession(_graphPath, options)
                : new InferenceSession(_graphBytes, options);
        }
        finally
        {
            options.Dispose();
        }
    }

    /// <summary>
    /// Runs the graph. <paramref name="inputs"/> must supply one entry per graph input, in the
    /// order the graph declares them. Returns the first output and how long the run took.
    /// </summary>
    internal float[] Run(IReadOnlyList<(float[] Data, long[] Shape)> inputs, out long elapsedNanoseconds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        InferenceSession? resident = _residentSession;
        if (resident != null) return RunWithSession(resident, inputs, out elapsedNanoseconds);

        lock (ProviderSlotLock)
        {
            ClaimProviderSlot();

            // ClaimProviderSlot promotes the session to _residentSession if the provider turned
            // out to be unusable, in which case there is nothing in the shared slot to run.
            resident = _residentSession;
            return RunWithSession(resident ?? _activeProviderSession!, inputs, out elapsedNanoseconds);
        }
    }

    /// <summary>Runs one inference on a session, wrapping the inputs without copying them.</summary>
    /// <param name="session">The session.</param>
    /// <param name="inputs">Tensors in the graph's input order.</param>
    /// <param name="elapsedNanoseconds">Receives the time spent in ONNX Runtime.</param>
    /// <returns>The first output, flattened.</returns>
    /// <exception cref="ArgumentException">The input count is wrong.</exception>
    private float[] RunWithSession(InferenceSession session, IReadOnlyList<(float[] Data, long[] Shape)> inputs,
                                   out long elapsedNanoseconds)
    {
        if (inputs.Count != _inputNames.Count)
        {
            throw new ArgumentException(
                $"Model '{_spec.Name}' expects {_inputNames.Count} inputs ({string.Join(", ", _inputNames)}) but got {inputs.Count}");
        }

        // CreateTensorValueFromMemory pins the caller's array rather than copying it, so the only
        // copy on the way in is the one the execution provider makes onto the device.
        List<OrtValue> values = _inputValues;
        values.Clear();
        try
        {
            foreach ((float[] data, long[] shape) in inputs)
                values.Add(OrtValue.CreateTensorValueFromMemory(data, shape));

            long started = Stopwatch.GetTimestamp();
            using IDisposableReadOnlyCollection<OrtValue> results =
                session.Run(_runOptions, _inputNames, values, _outputNames);
            elapsedNanoseconds = (long)Stopwatch.GetElapsedTime(started).TotalNanoseconds;

            return results[0].GetTensorDataAsSpan<float>().ToArray();
        }
        finally
        {
            foreach (OrtValue value in values) value.Dispose();
            values.Clear();
        }
    }

    /// <summary>
    /// Makes this model the active accelerated one, disposing whichever session held the slot.
    /// Must be called under <see cref="ProviderSlotLock"/>.
    /// </summary>
    private void ClaimProviderSlot()
    {
        if (_providerSlotHolder == this && _activeProviderSession != null) return;

        if (_activeProviderSession != null)
        {
            _activeProviderSession.Dispose();
            _activeProviderSession = null;
            _providerSlotHolder = null;
        }

        InferenceSession session = CreateSession(configured: true);

        if (_providerUnavailable)
        {
            // The configured provider failed and we got a CPU session instead. Keep it resident:
            // there is no reason to tear it down and rebuild it every time another model runs.
            _residentSession = session;
            return;
        }

        _activeProviderSession = session;
        _providerSlotHolder = this;
    }

    /// <summary>
    /// How far the cached graph is optimised: the extended level for a session on the CPU, the basic
    /// level when the game asks (<see cref="ModelSpec.BasicOptimizationsOnly"/>). The cache is written
    /// by a session with no provider, so extended fusions in it are the CPU's, which an accelerated
    /// provider may have no kernel for.
    /// </summary>
    /// <param name="spec">The model being loaded.</param>
    /// <returns>The level to cache at.</returns>
    private static GraphOptimizationLevel CacheLevel(ModelSpec spec) => spec.BasicOptimizationsOnly
        ? GraphOptimizationLevel.ORT_ENABLE_BASIC
        : GraphOptimizationLevel.ORT_ENABLE_EXTENDED;

    /// <summary>
    /// Runs the graph optimiser once and caches the result on disk, so later starts skip the
    /// (slow) constant folding and fusion passes. Falls back to the raw graph on any failure.
    /// </summary>
    /// <param name="sourcePath">The graph as downloaded.</param>
    /// <param name="cachePath">Where the optimised graph is kept.</param>
    /// <param name="name">The model's role, for the log.</param>
    /// <param name="level">How far to optimise (<see cref="CacheLevel"/>).</param>
    /// <param name="rebuild">Replace a cached graph that would not load.</param>
    /// <returns>The graph to create sessions from.</returns>
    private static string OptimizeAtRuntime(string sourcePath, string cachePath, string name,
                                            GraphOptimizationLevel level, bool rebuild = false)
    {
        try
        {
            if (File.Exists(cachePath))
            {
                if (!rebuild) return cachePath;
                File.Delete(cachePath);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            string tempPath = cachePath + ".tmp";
            if (File.Exists(tempPath)) File.Delete(tempPath);

            using (var options = new SessionOptions
                   {
                       GraphOptimizationLevel = level,
                       OptimizedModelFilePath = tempPath,
                       LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
                   })
            using (new InferenceSession(sourcePath, options))
            {
                // Creating the session writes the optimised graph to disk.
            }

            long sourceSize = new FileInfo(sourcePath).Length;
            long optimizedSize = new FileInfo(tempPath).Length;
            File.Move(tempPath, cachePath, overwrite: true);
            WorkerLog.Notification($"Optimised '{name}' ({Bytes(sourceSize)} -> {Bytes(optimizedSize)})");
            return cachePath;
        }
        catch (Exception e)
        {
            WorkerLog.Warning($"Graph optimisation failed for '{name}', using the unoptimised model: {e.Message}");
            return sourcePath;
        }
    }

    /// <summary>Whether two paths name the same file, compared as the platform does.</summary>
    /// <param name="left">A path.</param>
    /// <param name="right">Another path.</param>
    /// <returns>True if they are the same.</returns>
    private static bool SamePath(string left, string right) => string.Equals(
        Path.GetFullPath(left), Path.GetFullPath(right),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>A size in MB or GB, for the log.</summary>
    /// <param name="bytes">The size.</param>
    /// <returns>The text.</returns>
    private static string Bytes(long bytes) => bytes >= 1L << 30
        ? $"{bytes / (double)(1L << 30):0.##} GB"
        : $"{bytes / (double)(1L << 20):0.##} MB";

    /// <summary>Releases this model's session, and the shared slot if it holds it.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        lock (ProviderSlotLock)
        {
            if (_providerSlotHolder == this && _activeProviderSession != null)
            {
                _activeProviderSession.Dispose();
                _activeProviderSession = null;
                _providerSlotHolder = null;
            }
        }

        _residentSession?.Dispose();
        _residentSession = null;
        _runOptions.Dispose();
    }
}
