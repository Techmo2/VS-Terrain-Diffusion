using System.Collections.Generic;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Pipeline.Rivers;
using VSTerrainDiffusion.Tensors;

namespace VSTerrainDiffusion.Pipeline;

/// <summary>
/// River control (<see cref="RiverControlConfig"/>): the latent steps steered along rivers routed on
/// the world itself, as terrain-diffusion's conditioning lab does in its routed modes
/// (<c>inference/stream_field.py</c>). The world's <see cref="RiverRouting"/> says what is routed.
///
/// On the draft (<see cref="RiverRouting.Draft"/>, the lab's "draft" mode; <c>world_pipeline.py</c>,
/// <c>_separate_draft</c>), the stages are:
/// <list type="number">
/// <item><c>draft_latent_map</c>: the base model's first step, from the world's noise. With river control
/// on, the base model is the river model with its adapter switched off (<see cref="RiverModel.Bare"/>), so
/// only one graph holds the base's weights;</item>
/// <item><c>draft_residual_map</c>: its decoding, which with the draft's low frequencies is the
/// draft's elevation (<see cref="_draft"/>, kept in blocks);</item>
/// <item>the rivers routed on that elevation (<see cref="_streams"/>, in regions);</item>
/// <item><c>init_latent_map</c> and <c>step_latent_map_0</c>: both steps again from the same noise,
/// through the river-controlled model, given the rivers under each window.</item>
/// </list>
/// On the coarse map (<see cref="RiverRouting.CoarseMap"/>, the lab's "coarse" mode) there is no
/// draft: the rivers are routed on the coarse map, roughened (<see cref="CoarseRoutingTerrain"/>),
/// and both steps are steered along them from the start, so no model runs twice.
/// The decoder then decodes the steered latents as usual.
/// </summary>
public sealed partial class WorldPipeline
{
    /// <summary>The base model with the river control adapter; null when river control is off.</summary>
    private readonly IModelRunner _controlledModel;

    /// <summary>The machine's river control settings this pipeline was built with.</summary>
    private readonly RiverControlConfig _riverConfig;

    /// <summary>What the world's rivers are routed on.</summary>
    private readonly RiverRouting _riverRouting;

    /// <summary>How strongly the world's adapter steers.</summary>
    private readonly float _riverStrength;

    /// <summary>The draft's latents: the bare first step. Null unless rivers are routed on the draft.</summary>
    private readonly InfiniteTensor _draftLatents;

    /// <summary>The draft's decoder residual. Null unless rivers are routed on the draft.</summary>
    private readonly InfiniteTensor _draftResidual;

    /// <summary>The draft's elevation, in blocks. Null unless rivers are routed on the draft.</summary>
    private readonly DraftTerrain _draft;

    /// <summary>The rivers. Null when river control is off.</summary>
    private readonly StreamField _streams;

    /// <summary>Whether the latent steps are steered along the draft's rivers.</summary>
    internal bool RiverControlOn => _controlledModel != null;

    /// <summary>The rivers the latent steps are steered along, or null when river control is off.</summary>
    public StreamField Streams => _streams;

    /// <summary>What the rivers are routed on; null when river control is off.</summary>
    public RiverRouting RiverRouting => RiverControlOn ? _riverRouting : null;

    /// <summary>
    /// The elevation the rivers are routed on over [i1, i2) x [j1, j2), metres: the draft or the
    /// roughened coarse map. Null when river control is off.
    /// </summary>
    public float[] RoutedElevation(int i1, int j1, int i2, int j2) => _streams?.RoutedElevation(i1, j1, i2, j2);

    /// <summary>
    /// Builds the rivers and what they are routed on, when river control is on and its model is
    /// loaded: on the draft, its stages too. Called by the constructor once the coarse map exists.
    /// </summary>
    /// <param name="draftLatents">The draft's latents.</param>
    /// <param name="draftResidual">The draft's residual.</param>
    /// <param name="draft">The draft's elevation.</param>
    /// <param name="streams">The rivers.</param>
    private void BuildRiverStages(out InfiniteTensor draftLatents, out InfiniteTensor draftResidual,
                                  out DraftTerrain draft, out StreamField streams)
    {
        if (!RiverControlOn)
        {
            draftLatents = draftResidual = null;
            draft = null;
            streams = null;
            return;
        }

        RiverControlConfig rivers = _riverConfig;
        StreamField.TerrainSource terrain;
        string terrainName;
        if (_riverRouting.UsesDraft)
        {
            InfiniteTensor latents = BuildDraftLatentStage();
            InfiniteTensor residual = BuildDecoderStage(latents, "draft_residual_map");
            draftLatents = latents;
            draftResidual = residual;
            draft = new DraftTerrain((i1, j1, i2, j2) => ComputeElevation(residual, latents, i1, j1, i2, j2),
                                     rivers.RegionPixels, DraftTerrain.CapacityFor(rivers.RegionPixels, rivers.HaloPixels));
            terrain = StreamField.SeaAtOrBelowZero(draft.Window);
            terrainName = "draft";
        }
        else
        {
            draftLatents = draftResidual = null;
            draft = null;
            var coarse = new CoarseRoutingTerrain(GetCoarseSlice, _coarseSpec.WeightChannel, () => _seed,
                                                  _config.NativeResolution, LatentTileStride * _latentCompression);
            terrain = coarse.Window;
            terrainName = "coarse map";
        }
        streams = new StreamField(terrain, terrainName, _config.NativeResolution, rivers.MinOrder, rivers.Stroke,
                                  rivers.RegionPixels, rivers.HaloPixels, rivers.CachedRegions, rivers.Levels,
                                  rivers.Curves);
    }

    /// <summary>
    /// The control images of a batch of latent windows and the strength each is steered at: the rivers
    /// under each window's 64 latent pixels, which are 64 x <see cref="_latentCompression"/> native
    /// pixels from its first.
    /// </summary>
    /// <param name="windowIndices">The windows (channel, I, J).</param>
    /// <returns>[batch, <see cref="ControlImage.Channels"/>, size, size] and [batch].</returns>
    private (float[] Control, float[] Scale) RiverControlBatch(IReadOnlyList<int[]> windowIndices)
    {
        int size = LatentTileSize * _latentCompression;
        int batch = windowIndices.Count, image = ControlImage.Channels * size * size;
        var control = new float[batch * image];
        var scale = new float[batch];
        var streams = new byte[size * size];
        float[] levels = _streams.Levels ? new float[size * size] : null;

        for (int b = 0; b < batch; b++)
        {
            int[] windowIndex = windowIndices[b];
            int i0 = windowIndex[1] * LatentTileStride * _latentCompression;
            int j0 = windowIndex[2] * LatentTileStride * _latentCompression;
            _streams.Window(i0, j0, size, streams, levels);
            ControlImage.Encode(streams, levels, size, control, b * image);
            scale[b] = _riverStrength;
        }
        return (control, scale);
    }

    /// <summary>The controlled model's timings and the rivers' progress, for <see cref="ModelTimingSummary"/>; empty when off.</summary>
    private string RiverTimingSummary => !RiverControlOn
        ? ""
        : $", river control [{_controlledModel.Backend}] {_controlledModel.RunCount} calls/{_controlledModel.RunItems} items/" +
          $"{_controlledModel.RunMilliseconds} ms, {_streams.Status}";

    /// <summary>Forgets the draft and its rivers (the world or its seed changed).</summary>
    private void ResetRivers()
    {
        _draft?.Reset();
        _streams?.Reset();
    }
}
