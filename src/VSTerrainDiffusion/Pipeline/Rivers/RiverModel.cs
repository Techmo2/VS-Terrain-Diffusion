using System;
using System.Collections.Concurrent;
using System.Threading;

namespace VSTerrainDiffusion.Pipeline.Rivers;

/// <summary>
/// The river model (the base model with the river control adapter attached), loaded once and run two
/// ways:
/// <list type="bullet">
/// <item><see cref="Steered"/>: as exported, with the caller's control image and strength. The latent
/// steps run here, steered along the rivers.</item>
/// <item><see cref="Bare"/>: with the base model's signature, an empty control image and strength 0:
/// the base model. It fills the pipeline's base-model slot; a world that reads rivers steers both latent
/// steps, so nothing runs it there now that this mod no longer routes rivers on an unsteered draft.</item>
/// </list>
/// At strength 0 the graph is the base model: the strength multiplies every residual the adapter adds
/// to the base's skips and middle block (<c>skip + strength · residual</c>), so the base's own path is
/// all that is left. A world with river control on therefore loads this graph in place of the base
/// model and holds the base's weights once rather than twice (about 0.5 GB of VRAM at FP16).
/// <para>
/// Each view keeps its own counters, so the timings report the bare and the steered steps apart.
/// The graph belongs to this object; the views' <see cref="IDisposable.Dispose"/> does nothing.
/// </para>
/// </summary>
public sealed class RiverModel : IDisposable
{
    /// <summary>The graph both views run.</summary>
    private readonly OnnxModel _graph;

    /// <summary>Native pixels of the control image per latent pixel: its side is the latent tile's times this.</summary>
    private readonly int _controlPixelsPerLatent;

    /// <summary>
    /// Empty control images by length (one per batch size). All zeros and never written, so one array
    /// is shared by every call and thread.
    /// </summary>
    private readonly ConcurrentDictionary<long, float[]> _emptyControls = new();

    /// <summary>Strength 0 by batch size, shared like <see cref="_emptyControls"/>.</summary>
    private readonly ConcurrentDictionary<long, float[]> _zeroStrengths = new();

    /// <summary>Wraps a loaded river model graph.</summary>
    /// <param name="graph">The graph (<c>base_model.riveraware.fp16.onnx</c>); owned from now on.</param>
    /// <param name="controlPixelsPerLatent">Native pixels per latent pixel (the latent compression, 8).</param>
    public RiverModel(OnnxModel graph, int controlPixelsPerLatent)
    {
        _graph = graph ?? throw new ArgumentNullException(nameof(graph));
        if (controlPixelsPerLatent <= 0) throw new ArgumentOutOfRangeException(nameof(controlPixelsPerLatent));
        _controlPixelsPerLatent = controlPixelsPerLatent;
        Steered = new View(this, RunSteered);
        Bare = new View(this, RunBare);
    }

    /// <summary>
    /// The graph as exported: inputs x, noise_labels, then cond_0 [B, 58], control [B, 6, C, C] and
    /// control_scale [B] as the conditioning inputs.
    /// </summary>
    public IModelRunner Steered { get; }

    /// <summary>The base model: the base's inputs (x, noise_labels, cond_0), the adapter switched off.</summary>
    public IModelRunner Bare { get; }

    /// <summary>Unloads the graph. Safe to call twice.</summary>
    public void Dispose() => _graph.Dispose();

    /// <summary>The caller's inputs, passed through.</summary>
    private float[] RunSteered(float[] x, long[] xShape, float[] noiseLabels, float[][] condInputs,
                               long[][] condShapes, out long elapsedNanoseconds) =>
        _graph.RunModel(x, xShape, noiseLabels, condInputs, condShapes, out elapsedNanoseconds);

    /// <summary>The base's inputs, completed with an empty control image at strength 0.</summary>
    private float[] RunBare(float[] x, long[] xShape, float[] noiseLabels, float[][] condInputs,
                            long[][] condShapes, out long elapsedNanoseconds)
    {
        if (condInputs is not { Length: 1 } || condShapes is not { Length: 1 })
            throw new ArgumentException("The base model takes one conditioning input (cond_0)", nameof(condInputs));

        long batch = xShape[0];
        long side = xShape[2] * _controlPixelsPerLatent;
        long[] controlShape = { batch, ControlImage.Channels, side, side };
        float[] control = _emptyControls.GetOrAdd(batch * ControlImage.Channels * side * side, length => new float[length]);
        float[] strength = _zeroStrengths.GetOrAdd(batch, length => new float[length]);
        return _graph.RunModel(x, xShape, noiseLabels,
                               new[] { condInputs[0], control, strength },
                               new[] { condShapes[0], controlShape, new[] { batch } },
                               out elapsedNanoseconds);
    }

    /// <summary>One graph call with the pipeline's signature, also giving the time spent in the runtime.</summary>
    private delegate float[] GraphCall(float[] x, long[] xShape, float[] noiseLabels, float[][] condInputs,
                                       long[][] condShapes, out long elapsedNanoseconds);

    /// <summary>One way of running the graph, with counters of its own.</summary>
    private sealed class View : IModelRunner
    {
        /// <summary>The owner, whose graph this runs.</summary>
        private readonly RiverModel _owner;

        /// <summary>How this view runs the graph.</summary>
        private readonly GraphCall _call;

        /// <summary>Backing fields of the counters.</summary>
        private long _runCount, _runItems, _runNanoseconds;

        internal View(RiverModel owner, GraphCall call)
        {
            _owner = owner;
            _call = call;
        }

        /// <inheritdoc/>
        public string Backend => _owner._graph.Backend;

        /// <inheritdoc/>
        public long RunCount => Interlocked.Read(ref _runCount);

        /// <inheritdoc/>
        public long RunItems => Interlocked.Read(ref _runItems);

        /// <summary>Milliseconds this view's calls spent inside ONNX Runtime, as <see cref="OnnxModel.RunMilliseconds"/>.</summary>
        public long RunMilliseconds => Interlocked.Read(ref _runNanoseconds) / 1_000_000;

        /// <inheritdoc/>
        public float[] RunModel(float[] x, long[] xShape, float[] noiseLabels, float[][] condInputs, long[][] condShapes)
        {
            float[] output = _call(x, xShape, noiseLabels, condInputs, condShapes, out long elapsedNanoseconds);
            Interlocked.Add(ref _runNanoseconds, elapsedNanoseconds);
            Interlocked.Increment(ref _runCount);
            Interlocked.Add(ref _runItems, xShape[0]);
            return output;
        }

        /// <summary>Nothing: the graph belongs to the <see cref="RiverModel"/>.</summary>
        public void Dispose() { }
    }
}
