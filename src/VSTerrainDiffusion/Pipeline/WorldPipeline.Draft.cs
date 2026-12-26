using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using VSTerrainDiffusion.Api;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Tensors;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.Pipeline;

/// <summary>
/// The draft: the terrain as the base model's first latent step sees it, before any river is drawn, for river
/// input sources that route their rivers on the model's own ground (<see cref="Api.IRoutedRiverSource"/>).
///
/// <para><b>The workflow</b>: draft, route, draw, finalize. The base model's first latent step runs without rivers:
/// that is the draft. Sources route their rivers over it, then draw them, and the latent steps the decoder reads are
/// steered along the drawing, as the sources' finish asks (<see cref="Finish"/>): both, from the same noise as the
/// draft, in a second and third base-model run (<see cref="DraftFinish.Redraw"/>); or only the second, keeping the
/// draft as the first (<see cref="DraftFinish.Refine"/>). The draft never depends on a drawing, so a drawing may read
/// the draft anywhere without waiting on itself.</para>
///
/// <para><b>What the draft is</b>: the unsteered first step's prediction of the clean latents, blended over its
/// windows, and of that only the low-frequency channel: the terrain's elevation at latent
/// resolution (<see cref="_latentCompression"/> native pixels, 240 m at 30 m), decoded from the model's signed
/// square root to metres. The decoder's detail is left out: it would cost a decoder run per window for what
/// routing barely uses (valleys narrower than a latent pixel), and the second step redraws the detail anyway.</para>
///
/// <para><b>In blocks.</b> The draft is computed in blocks (<see cref="DraftBlockPixels"/> latent pixels square,
/// 16 KB), on the device thread, as for any read (<see cref="ComputeDraftBlock"/>). The blocks are kept and published
/// by the provider's draft line, apart from the tile store, which drops windows under memory pressure and is the device
/// thread's alone: a drawing reads published blocks, on threads that never touch the device.</para>
///
/// <para><b>Deterministic</b>: a pixel of the first step is the sum of the same windows in the same order whatever
/// slice reads it, so a block is the same whichever request computes it.</para>
/// </summary>
public sealed partial class WorldPipeline
{
    /// <summary>Latent pixels along a draft block's side: one latent window, 512 native pixels.</summary>
    public const int DraftBlockPixels = LatentTileSize;

    /// <summary>The unsteered first step, the draft's source for <see cref="DraftFinish.Redraw"/>.</summary>
    private const string DraftLatentId = "draft_latent_map";

    /// <summary>The first latent step's map: the draft's source for <see cref="DraftFinish.Refine"/>, and the second step's.</summary>
    private InfiniteTensor _initialLatents;

    /// <summary>The unsteered first step, a map of its own: the draft's source for <see cref="DraftFinish.Redraw"/>.</summary>
    private InfiniteTensor _draftLatents;

    /// <summary>Draft blocks computed, for <see cref="DraftTimingSummary"/>.</summary>
    private long _draftBlocksComputed;

    /// <summary>Time spent computing them, stopwatch ticks, including the first step's model runs.</summary>
    private long _draftTicks;

    /// <summary>
    /// How the terrain is finished along a drawing routed on the draft, as the world's routed sources ask
    /// (<see cref="RiverInputSet.Finish"/>; see the class remarks). Null for a world without a routed source, whose
    /// drawings come from ground that exists before the model runs (the coarse map, the routing surface) and steer
    /// both steps. Read as each batch runs, so it may be set after the constructor.
    /// </summary>
    public DraftFinish? Finish { get; init; }

    /// <summary>Whether the first latent step the decoder's latents come from is the draft itself: unsteered.</summary>
    private bool FirstStepIsDraft => Finish == DraftFinish.Refine;

    /// <summary>What the draft is and how it is finished, for the river inputs' identity.</summary>
    /// <param name="finish">How the terrain is finished along the drawing.</param>
    public static string DraftIdentity(DraftFinish finish) =>
        $"draft(step1,lowfrequency,latent,{(finish == DraftFinish.Refine ? "refine" : "redraw")})";

    /// <summary>Native pixels per latent pixel: the draft's resolution.</summary>
    public int LatentCompression => _latentCompression;

    /// <summary>Whether this pipeline has a draft: its base model reads rivers.</summary>
    public bool HasDraft => RiverControlOn;

    /// <summary>
    /// Copies the draft over latent pixels [row0, row1) x [column0, column1) out of its blocks, metres, row-major.
    /// </summary>
    /// <param name="row0">First latent row.</param>
    /// <param name="column0">First latent column.</param>
    /// <param name="row1">Latent row after the last.</param>
    /// <param name="column1">Latent column after the last.</param>
    /// <param name="block">The block at (row, column) among blocks (<see cref="ComputeDraftBlock"/>'s), however had.</param>
    public static float[] AssembleDraft(int row0, int column0, int row1, int column1, Func<int, int, float[]> block)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(row1, row0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(column1, column0);

        const int b = DraftBlockPixels;
        int height = row1 - row0, width = column1 - column0;
        var output = new float[height * width];
        for (int blockRow = FloorDiv(row0, b); blockRow <= FloorDiv(row1 - 1, b); blockRow++)
        for (int blockColumn = FloorDiv(column0, b); blockColumn <= FloorDiv(column1 - 1, b); blockColumn++)
        {
            float[] values = block(blockRow, blockColumn);
            int r0 = Math.Max(row0, blockRow * b), r1 = Math.Min(row1, (blockRow + 1) * b);
            int c0 = Math.Max(column0, blockColumn * b), c1 = Math.Min(column1, (blockColumn + 1) * b);
            for (int r = r0; r < r1; r++)
                Array.Copy(values, (r - blockRow * b) * b + (c0 - blockColumn * b), output, (r - row0) * width + (c0 - column0), c1 - c0);
        }
        return output;
    }

    /// <summary>The blocks among draft blocks that cover latent pixels [row0, row1) x [column0, column1).</summary>
    public static IEnumerable<(int Row, int Column)> DraftBlocksCovering(int row0, int column0, int row1, int column1)
    {
        const int b = DraftBlockPixels;
        for (int blockRow = FloorDiv(row0, b); blockRow <= FloorDiv(row1 - 1, b); blockRow++)
        for (int blockColumn = FloorDiv(column0, b); blockColumn <= FloorDiv(column1 - 1, b); blockColumn++)
            yield return (blockRow, blockColumn);
    }

    /// <summary>Draft blocks computed and their cost, for <see cref="ModelTimingSummary"/>; empty before the first.</summary>
    private string DraftTimingSummary
    {
        get
        {
            long blocks = Interlocked.Read(ref _draftBlocksComputed);
            return blocks == 0 ? "" : $", draft {blocks} blocks/{Interlocked.Read(ref _draftTicks) * 1000 / Stopwatch.Frequency} ms";
        }
    }

    /// <summary>
    /// Builds the draft, when the latent steps can be steered: the unsteered first step as a map of its own (computed
    /// only if read), and the blocks over whichever map <see cref="Finish"/> calls for.
    /// </summary>
    /// <param name="initialLatents">The first step's map.</param>
    /// <param name="draftLatents">The unsteered first step's own map; null when the latent steps cannot be steered.</param>
    private void BuildDraft(InfiniteTensor initialLatents, InfiniteTensor draftLatents)
    {
        _initialLatents = initialLatents;
        _draftLatents = draftLatents;
    }

    /// <summary>The map the draft is read from, as <see cref="Finish"/> calls for.</summary>
    private InfiniteTensor DraftSource =>
        !RiverControlOn ? throw new InvalidOperationException("This pipeline has no draft: its base model reads no rivers.")
        : FirstStepIsDraft ? _initialLatents : _draftLatents;

    /// <summary>The latent pixels one draft block reads: channels 4 and 5 (low frequency, weight) over its square.</summary>
    private static int[][] DraftBlockRange(int blockRow, int blockColumn)
    {
        const int b = DraftBlockPixels;
        int row0 = blockRow * b, column0 = blockColumn * b;
        return new[] { new[] { 4, 6 }, new[] { row0, row0 + b }, new[] { column0, column0 + b } };
    }

    /// <summary>
    /// Computes, in one pass, the first-step windows every block of <paramref name="blocks"/> reads, so they share
    /// the base model's batches. The device thread only.
    /// </summary>
    /// <param name="blocks">The blocks about to be computed.</param>
    internal void EnsureDraftBlocks(IReadOnlyList<(int Row, int Column)> blocks)
    {
        var ranges = new List<int[][]>(blocks.Count);
        foreach ((int row, int column) in blocks) ranges.Add(DraftBlockRange(row, column));
        DraftSource.EnsureComputed(ranges);
    }

    /// <summary>
    /// The device time, in milliseconds, computing a draft block would cost (see <see cref="ElevationCost"/>). The
    /// device thread only.
    /// </summary>
    /// <param name="blockRow">The block's row.</param>
    /// <param name="blockColumn">The block's column.</param>
    /// <param name="planned">Windows already counted this round.</param>
    /// <param name="plan">Whether to add this block's windows to <paramref name="planned"/>.</param>
    internal double DraftBlockCost(int blockRow, int blockColumn, ISet<string> planned, bool plan)
    {
        double cost = 0;
        DraftSource.CollectUncomputed(new[] { DraftBlockRange(blockRow, blockColumn) }, TileStoreIds, (id, windowIndex) =>
        {
            string key = WindowKey(id, windowIndex);
            if (plan ? !planned.Add(key) : planned.Contains(key)) return;
            cost += WindowCost(id);
        });
        return cost;
    }

    /// <summary>
    /// One draft block: the first step's low-frequency channel over its latent pixels, divided by the blend weight
    /// and decoded to metres; a new array, never changed after. Runs the first step where it has not run, so the
    /// device thread only.
    /// </summary>
    /// <param name="blockRow">The block's row: its first latent row over <see cref="DraftBlockPixels"/>.</param>
    /// <param name="blockColumn">The block's column.</param>
    internal float[] ComputeDraftBlock(int blockRow, int blockColumn)
    {
        long start = Stopwatch.GetTimestamp();
        const int b = DraftBlockPixels, plane = b * b;
        int row0 = blockRow * b, column0 = blockColumn * b;

        using var work = new Scratch();
        // Channels 4 and 5: the low-frequency elevation and the blend weight.
        FloatTensor slice = DraftSource.GetSlice(new[] { 4, row0, column0 }, new[] { 6, row0 + b, column0 + b }, work);
        var block = new float[plane];
        for (int k = 0; k < plane; k++)
        {
            float weight = slice.Data[plane + k];
            float root = (weight > 1e-6f ? slice.Data[k] / weight : 0f) * LowFreqStd + LowFreqMean;
            block[k] = MathF.Sign(root) * root * root;
        }

        Interlocked.Increment(ref _draftBlocksComputed);
        Interlocked.Add(ref _draftTicks, Stopwatch.GetTimestamp() - start);
        return block;
    }
}
