using System.Collections.Generic;
using System.Threading;
using VSTerrainDiffusion.Pipeline;
using VSTerrainDiffusion.Scheduling;

namespace VSTerrainDiffusion.WorldGen.Device;

/// <summary>
/// The model's draft (<see cref="WorldPipeline"/>'s draft remarks) as a product line: blocks of it made on the device
/// for the river sources that route on it and for <see cref="Api.DraftMap"/>, then published, so any thread reads a
/// made block without asking anyone.
///
/// <para><b>A round</b> computes the first latent step's windows every block in it reads in one pass, so they share
/// the base model's batches (<see cref="WorldPipeline.EnsureDraftBlocks"/>), then each block. Blocks wait on nothing but
/// the device, so the line is layer 1 (<see cref="SchedulerThreads"/>): river drawing workers may wait for them.</para>
///
/// <para><b>Kept</b>: the last <see cref="KeptBlocks"/> blocks found, the stalest dropped first. A block is the same
/// whichever request computes it, so one dropped and made again changes nothing.</para>
/// </summary>
internal sealed class DraftLine : ProductLine<float[]>
{
    /// <summary>
    /// Draft blocks kept: 16 MB, some 240,000 km² at 30 m - far more than the drawings around the generated area read,
    /// so a block is computed once in a session however the drawings come.
    /// </summary>
    private const int KeptBlocks = 1024;

    /// <summary>A block far from anything made, for <see cref="NominalCost"/>: its windows are never cached.</summary>
    private const int FarBlock = 1 << 20;

    /// <summary>The pipeline the draft is read from; its latent stages are the device thread's.</summary>
    private readonly WorldPipeline _pipeline;

    /// <summary>The made blocks, by <see cref="KeyOf"/>; written by the device thread, read by anyone.</summary>
    private readonly PublishedMap<float[]> _published = new();

    /// <summary>The first-step windows the round planned so far computes. Device thread only.</summary>
    private readonly HashSet<string> _planned = new();

    /// <summary>The round's blocks, reused between rounds. Device thread only.</summary>
    private readonly List<(int Row, int Column)> _blocks = new();

    /// <summary><see cref="NominalCost"/>, as last measured on the device thread; NaN before.</summary>
    private double _nominalCost = double.NaN;

    /// <summary>A draft line over <paramref name="pipeline"/>'s draft, which it must have.</summary>
    public DraftLine(WorldPipeline pipeline) : base("draft") => _pipeline = pipeline;

    /// <summary>The key of the block at (<paramref name="row"/>, <paramref name="column"/>) among draft blocks.</summary>
    public static long KeyOf(int row, int column) => ((long)row << 32) ^ (uint)column;

    /// <summary>The block a key names.</summary>
    private static (int Row, int Column) BlockOf(long key) => ((int)(key >> 32), (int)key);

    /// <summary>Blocks published now. Any thread.</summary>
    public int KeptCount => _published.Count;

    /// <inheritdoc/>
    public override double NominalCost
    {
        get
        {
            if (double.IsNaN(Volatile.Read(ref _nominalCost)) && Scheduler?.IsDeviceThread == true) MeasureNominalCost();
            double cost = Volatile.Read(ref _nominalCost);
            return double.IsNaN(cost) ? 1.0 : cost;
        }
    }

    /// <inheritdoc/>
    public override bool TryGetPublished(long key, out float[] result) => _published.TryGet(key, out result);

    /// <summary>Forgets every made block (the caches they came from were cleared). Device thread only.</summary>
    public void Clear() => _published.Clear();

    /// <inheritdoc/>
    protected override double EstimateCost(PendingProduct product)
    {
        (int row, int column) = BlockOf(product.Key);
        return _pipeline.DraftBlockCost(row, column, _planned, plan: false);
    }

    /// <inheritdoc/>
    protected override void OnPlanned(PendingProduct<float[]> product)
    {
        (int row, int column) = BlockOf(product.Key);
        _pipeline.DraftBlockCost(row, column, _planned, plan: true);
    }

    /// <inheritdoc/>
    protected override void Execute(IReadOnlyList<PendingProduct<float[]>> round)
    {
        _planned.Clear();
        _blocks.Clear();
        foreach (PendingProduct<float[]> product in round) _blocks.Add(BlockOf(product.Key));
        _pipeline.EnsureDraftBlocks(_blocks);

        for (int i = 0; i < round.Count; i++)
        {
            float[] block = _pipeline.ComputeDraftBlock(_blocks[i].Row, _blocks[i].Column);
            _published.Set(round[i].Key, block);
            Complete(round[i], block, null);
        }

        _published.TrimTo(KeptBlocks);
        MeasureNominalCost();
    }

    /// <inheritdoc/>
    protected override void OnRoundFailed(System.Exception error) => _planned.Clear();

    /// <summary>Works out what a block costs from nothing, at the models' current measured speeds. Device thread only.</summary>
    private void MeasureNominalCost()
    {
        double cost = _pipeline.DraftBlockCost(FarBlock, FarBlock, new HashSet<string>(), plan: false);
        Volatile.Write(ref _nominalCost, cost > 0 ? cost : 1.0);
    }
}
