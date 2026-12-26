using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using VSTerrainDiffusion.Api;
using VSTerrainDiffusion.Scheduling;

namespace VSTerrainDiffusion.WorldGen.Device;

/// <summary>
/// Terrain tiles as a product line: every tile asked for, by any consumer, made once, in rounds on the device thread,
/// finished on workers, and published for any thread to read without asking.
///
/// <para><b>A tile's way.</b></para>
/// <list type="number">
/// <item><b>Asked for.</b> Already published, it is delivered at once. Otherwise it is looked for in the tile database,
/// by the database reader (<see cref="ITileLineHost.Store"/>); found, it is published and delivered.</item>
/// <item><b>Its inputs.</b> Not stored, it claims the river windows its read is steered by
/// (<see cref="RiverInputDrawing.Claim"/>) and waits, in no consumer's queue on the device, until they are drawn. The
/// windows are queued for every consumer that asks for the tile, and drawn in fair shares among consumers
/// (<see cref="DrawingShares"/>). Without river control it is ready at once.</item>
/// <item><b>A round.</b> Ready, it waits in the queue of every consumer that asked, and the scheduler picks rounds by
/// deficit round robin over the consumers. A round checks each tile's windows again - one cached when the tile was found
/// ready may have been dropped since, so its drawing is needed after all, and the tile is put back to wait for it
/// (<see cref="ProductLine{TResult}.Defer"/>) - pins what the rest read, computes every window they need in one pass, so
/// the latent stage batches across tiles and consumers, and copies each tile's inputs out of the pipeline
/// (<see cref="TileBuilder.ReadInputs"/>).</item>
/// <item><b>Finished.</b> A finishing worker turns the inputs into the tile (<see cref="TileBuilder.Finish"/>), writes it
/// to the tile database and delivers it; the device thread then publishes it.</item>
/// </list>
///
/// <para><b>Layer 2</b> (<see cref="SchedulerThreads"/>): a tile waits on river drawings, whose workers wait for the
/// draft (layer 1). So neither the device thread, nor a finishing worker, nor a drawing worker - nor code running inside a
/// drawing on any thread (<see cref="DrawingGuard"/>) - may wait for a tile.</para>
///
/// <para><b>Kept</b>: as many published tiles as the tile cache holds, the least recently read dropped first. Tiles
/// brought in only for speculative requesters (peeks, pregeneration, far lookups in the tile database) go before the
/// rest, down to a reserve of <see cref="SpeculativeReserve"/> (<see cref="PublishedMap{TValue}"/>): a far-reaching
/// walk cannot push a player's ground out, nor lose its own tiles between one map layer's read and the next.</para>
/// </summary>
internal sealed class TileLine : ProductLine<TerrainTile>
{
    /// <summary>Threads finishing tiles: enough to keep up with the device, few enough to leave the game its cores.</summary>
    private const int FinishingWorkers = 2;

    /// <summary>
    /// Speculative tiles kept regardless of age. One peek needs about three at the default tile size, since its map
    /// layers are held to the ground it reads; every one more is a slot a player's terrain cannot use.
    /// </summary>
    private const int SpeculativeReserve = 4;

    /// <summary>A tile far from anything made, for <see cref="NominalCost"/>: its windows are never cached.</summary>
    private const int FarTile = 1_000_000;

    /// <summary>What a tile is made from, and how.</summary>
    private readonly TileBuilder _builder;

    /// <summary>The river drawing tiles are steered by; null when the model reads no rivers.</summary>
    private readonly RiverInputDrawing _drawings;

    /// <summary>The provider: the tile database and what happens around a finished tile.</summary>
    private readonly ITileLineHost _host;

    /// <summary>Published tiles kept at most.</summary>
    private readonly int _capacity;

    /// <summary>The published tiles, by <see cref="KeyOf"/>: written by the device thread, read by anyone.</summary>
    private readonly PublishedMap<TerrainTile> _published = new();

    /// <summary>The workers finishing handed-off tiles.</summary>
    private readonly WorkerPool<FinishJob> _finishers;

    /// <summary>The tile database reader.</summary>
    private readonly WorkerPool<TileProduct> _reader;

    /// <summary>The reader's answers, back to the device thread.</summary>
    private readonly MpscQueue<StoredAnswer> _stored = new();

    /// <summary>Tiles read from the tile database by other threads, for the device thread to publish.</summary>
    private readonly MpscQueue<(long Key, TerrainTile Tile)> _adopted = new();

    // ---------------------------------------------------------------- the device thread's

    /// <summary>The windows the round planned so far computes. Device thread only.</summary>
    private readonly HashSet<string> _planned = new();

    /// <summary>A round's tiles that are made, and the windows they read; reused between rounds. Device thread only.</summary>
    private readonly List<TileProduct> _making = new();
    private readonly List<(int I1, int J1, int I2, int J2)> _windows = new();

    /// <summary>
    /// Raised whenever what a tile is made from changes underneath it (<see cref="Invalidate"/>). Written by the device
    /// thread; read by the finishing workers.
    /// </summary>
    private int _epoch;

    /// <summary>Whether the workers have been started.</summary>
    private bool _started;

    /// <summary><see cref="NominalCost"/>, as last measured on the device thread; NaN before.</summary>
    private double _nominalCost = double.NaN;

    /// <summary>Tiles made, and tiles put back in a round to wait for a drawing, for the status line.</summary>
    private long _made, _deferred;

    /// <summary>A handed-off tile and its inputs, for a finishing worker.</summary>
    private sealed class FinishJob
    {
        public required TileProduct Tile { get; init; }
        public required TileBuilder.TileInputs Inputs { get; init; }
        public required int Epoch { get; init; }
        public required double DeviceMillis { get; init; }
        public bool Delivered;
    }

    /// <summary>The database reader's answer for one tile.</summary>
    private readonly record struct StoredAnswer(TileProduct Tile, TerrainTile Stored, long GeneratedBefore);

    /// <summary>A tile line.</summary>
    /// <param name="builder">How tiles are made.</param>
    /// <param name="drawings">The river drawing tiles are steered by, or null.</param>
    /// <param name="host">The provider.</param>
    /// <param name="capacity">Published tiles kept at most.</param>
    public TileLine(TileBuilder builder, RiverInputDrawing drawings, ITileLineHost host, int capacity) : base("tiles")
    {
        _builder = builder;
        _drawings = drawings;
        _host = host;
        _capacity = Math.Max(16, capacity);
        _finishers = new WorkerPool<FinishJob>("tdiff finishing", FinishingWorkers, "finishing worker",
            SchedulerThreads.Producer, Finish, FinishFailed);
        _reader = new WorkerPool<TileProduct>("tdiff tile reader", 1, "tile database reader",
            SchedulerThreads.Producer, Load, (tile, _) => Answer(tile, null));
    }

    /// <summary>The key of the tile at (<paramref name="tileX"/>, <paramref name="tileZ"/>) among tiles.</summary>
    public static long KeyOf(int tileX, int tileZ) => ((long)tileX << 32) ^ (uint)tileZ;

    /// <inheritdoc/>
    public override int Layer => SchedulerThreads.Drawer;

    /// <summary>Published tiles kept at most.</summary>
    public int Capacity => _capacity;

    /// <summary>Tiles published now. Any thread.</summary>
    public int PublishedCount => _published.Count;

    /// <summary>Tiles handed to the finishing workers and not finished yet. Any thread.</summary>
    public int Finishing => _finishers.Outstanding;

    /// <summary>Tiles made so far. Any thread.</summary>
    public long Made => Interlocked.Read(ref _made);

    /// <summary>Tiles a round put back to wait for a drawing dropped since they were found ready. Any thread.</summary>
    public long Deferred => Interlocked.Read(ref _deferred);

    /// <summary>The current epoch (see <see cref="TileProduct.Epoch"/>). Any thread.</summary>
    public int Epoch => Volatile.Read(ref _epoch);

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
    internal override void CheckMayWait()
    {
        base.CheckMayWait();
        DrawingGuard.ThrowIfDrawing("A terrain tile");
    }

    // ---------------------------------------------------------------- any thread

    /// <inheritdoc/>
    public override bool TryGetPublished(long key, out TerrainTile result) =>
        _published.TryGet(key, out result,
            _host.ReadsSpeculatively ? PublishedMap<TerrainTile>.Read.Speculative : PublishedMap<TerrainTile>.Read.Earnest);

    /// <summary>Whether the tile at <paramref name="key"/> is published, without counting it as read. Any thread.</summary>
    public bool IsPublished(long key) => _published.TryGet(key, out _, PublishedMap<TerrainTile>.Read.Look);

    /// <summary>The published tiles, as of the call. Any thread.</summary>
    public List<TerrainTile> PublishedTiles() => _published.Snapshot();

    /// <summary>
    /// Hands a tile read from the tile database on another thread to the device thread, to publish (as speculative:
    /// a far lookup's) and to deliver to anyone waiting for it. Any thread; never blocks.
    /// </summary>
    public void Adopt(long key, TerrainTile tile)
    {
        _adopted.Enqueue((key, tile));
        Scheduler.Wake();
    }

    // ---------------------------------------------------------------- the device thread

    /// <summary>
    /// Forgets every published tile, and every tile being finished, because what they were made from has changed (the
    /// world's height mapping). Tiles being finished still go to those who asked for them, but are not published; the
    /// next request makes them again. Device thread only.
    /// </summary>
    /// <returns>How many published tiles were dropped.</returns>
    public int Invalidate()
    {
        Volatile.Write(ref _epoch, _epoch + 1);
        int dropped = _published.Count;
        _published.Clear();
        foreach (PendingProduct<TerrainTile> product in Pending.Where(p => p.State == ProductState.HandedOff).ToList())
        {
            Detach(product);
        }
        return dropped;
    }

    /// <inheritdoc/>
    protected override PendingProduct<TerrainTile> CreateProduct(long key) => new TileProduct(key);

    /// <inheritdoc/>
    protected override bool InputsReady(PendingProduct<TerrainTile> product)
    {
        StartWorkers();
        var tile = (TileProduct)product;
        tile.Epoch = _epoch;
        if (_host.Store != null && !_host.IsKnownAbsent(tile.Key))
        {
            tile.Stage = TileStage.Loading;
            _reader.Post(tile);
            return false;
        }
        return ClaimDrawings(tile);
    }

    /// <inheritdoc/>
    protected override void DrainInputs()
    {
        while (_stored.TryDequeue(out StoredAnswer answer)) TakeStored(answer);
        while (_adopted.TryDequeue(out (long Key, TerrainTile Tile) adopted)) TakeAdopted(adopted.Key, adopted.Tile);
        if (_drawings == null) return;

        foreach (IAwaitsDrawings orphan in _drawings.TakeOrphans())
        {
            var tile = (TileProduct)orphan;
            if (tile.State == ProductState.AwaitingInputs && tile.Stage == TileStage.Drawing && ClaimDrawings(tile))
            {
                InputsArrived(tile);
            }
        }
        _drawings.Drain(Drawn, DrawingFailed);
    }

    /// <inheritdoc/>
    protected override void OnAskedWhileAwaitingInputs(PendingProduct<TerrainTile> product, TileConsumer consumer, long urgency)
    {
        // Waiting in the tile database's queue, it claims for every asker once it is found missing.
        var tile = (TileProduct)product;
        if (tile.Stage == TileStage.Drawing) _drawings?.AddAsker(tile, consumer, urgency);
    }

    /// <inheritdoc/>
    protected override double EstimateCost(PendingProduct product)
    {
        var tile = (TileProduct)product;
        return _builder.CostOf(tile.TileX, tile.TileZ, _planned, plan: false);
    }

    /// <inheritdoc/>
    protected override void OnPlanned(PendingProduct<TerrainTile> product)
    {
        var tile = (TileProduct)product;
        _builder.CostOf(tile.TileX, tile.TileZ, _planned, plan: true);
    }

    /// <inheritdoc/>
    protected override void Execute(IReadOnlyList<PendingProduct<TerrainTile>> round)
    {
        _planned.Clear();
        _making.Clear();
        _windows.Clear();

        // What the cache holds may have changed since each tile was found ready: claim the windows it needs now.
        foreach (PendingProduct<TerrainTile> product in round)
        {
            var tile = (TileProduct)product;
            tile.Epoch = _epoch;
            if (!ClaimDrawings(tile))
            {
                Defer(tile);
                Interlocked.Increment(ref _deferred);
                continue;
            }
            _making.Add(tile);
            _windows.Add(_builder.ElevationWindow(tile.TileX, tile.TileZ));
        }
        if (_making.Count == 0) return;

        long start = Stopwatch.GetTimestamp();
        var inputs = new TileBuilder.TileInputs[_making.Count];
        try
        {
            // Pinned, nothing cached when the windows were claimed is dropped before it is read, so no read needs a
            // drawing that was not claimed.
            using (_builder.Pin(_windows))
            {
                _builder.EnsureComputed(_windows);
                for (int i = 0; i < _making.Count; i++) inputs[i] = _builder.ReadInputs(_making[i].TileX, _making[i].TileZ);
            }
        }
        catch
        {
            foreach (TileBuilder.TileInputs made in inputs) made?.Dispose();
            throw;
        }

        double deviceMillis = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency / _making.Count;
        for (int i = 0; i < _making.Count; i++)
        {
            TileProduct tile = _making[i];
            _drawings?.Release(tile);
            _host.Making(tile.Key, IsSpeculative(tile));
            HandOff(tile);
            _finishers.Post(new FinishJob { Tile = tile, Inputs = inputs[i], Epoch = tile.Epoch, DeviceMillis = deviceMillis });
        }
        Interlocked.Add(ref _made, _making.Count);
        MeasureNominalCost();
    }

    /// <inheritdoc/>
    protected override void OnRoundFailed(Exception error) => _planned.Clear();

    /// <inheritdoc/>
    protected override void OnDelivered(PendingProduct<TerrainTile> product)
    {
        var tile = (TileProduct)product;
        if (product.Error == null && product.Result != null && tile.Epoch == _epoch)
        {
            Publish(product.Key, product.Result, IsSpeculative(tile));
        }
    }

    /// <inheritdoc/>
    protected override void OnForgotten(PendingProduct<TerrainTile> product) => _drawings?.Release((TileProduct)product);

    /// <inheritdoc/>
    internal override void Stop()
    {
        // The finishers and the reader run only Terrain Diffusion's own bounded work, so they are waited for; the
        // drawing workers run other mods' code and are not.
        _finishers.Stop(wait: true);
        _reader.Stop(wait: true);
        _drawings?.Stop();
    }

    /// <summary>
    /// Claims the river windows the tile's read needs now, and sets its stage: ready if they are all drawn (or the model
    /// reads no rivers), else waiting for them. Device thread only.
    /// </summary>
    /// <returns>Whether it is ready.</returns>
    private bool ClaimDrawings(TileProduct tile)
    {
        if (_drawings == null || !_drawings.IsOpen)
        {
            tile.Stage = TileStage.Ready;
            return true;
        }

        IReadOnlyList<(int Row, int Column, int Size)> windows = _builder.RiverWindowsFor(tile.TileX, tile.TileZ);
        bool ready = _drawings.Claim(tile, windows) == 0;
        tile.Stage = ready ? TileStage.Ready : TileStage.Drawing;
        return ready;
    }

    /// <summary>A tile's last missing drawing has arrived.</summary>
    private void Drawn(IAwaitsDrawings waiter)
    {
        var tile = (TileProduct)waiter;
        if (tile.State != ProductState.AwaitingInputs || tile.Stage != TileStage.Drawing) return;
        tile.Stage = TileStage.Ready;
        InputsArrived(tile);
    }

    /// <summary>A drawing a tile waits for failed (only a cancellation, as the server stops: a source's failure stops the game).</summary>
    private void DrawingFailed(IAwaitsDrawings waiter, Exception error)
    {
        var tile = (TileProduct)waiter;
        if (tile.State == ProductState.AwaitingInputs) Complete(tile, null, error);
    }

    /// <summary>Takes in the database reader's answer for a tile.</summary>
    private void TakeStored(StoredAnswer answer)
    {
        TileProduct tile = answer.Tile;
        if (tile.State != ProductState.AwaitingInputs || tile.Stage != TileStage.Loading) return; // adopted meanwhile

        // A tile read before the height mapping changed is not this world's any more: made instead.
        if (answer.Stored != null && tile.Epoch == _epoch)
        {
            Publish(tile.Key, answer.Stored, IsSpeculative(tile));
            _host.LoadedFromStore(answer.Stored);
            Complete(tile, answer.Stored, null);
            return;
        }

        if (answer.Stored == null) _host.MissingFromStore(tile.Key, answer.GeneratedBefore, IsPregenerationOnly(tile));
        tile.Epoch = _epoch;
        if (ClaimDrawings(tile)) InputsArrived(tile);
    }

    /// <summary>Publishes a tile another thread read from the database, and delivers it to anyone waiting for it.</summary>
    private void TakeAdopted(long key, TerrainTile stored)
    {
        if (IsPublished(key)) return;
        Publish(key, stored, speculative: true);
        _host.LoadedFromStore(stored);
        if (TryGetPending(key, out PendingProduct<TerrainTile> product) &&
            product.State is ProductState.AwaitingInputs or ProductState.Ready)
        {
            Complete(product, stored, null);
        }
    }

    /// <summary>
    /// Publishes a tile, trimming the published tiles back below the capacity once over it: a sixteenth below, so the
    /// sort is paid once per that many tiles. Device thread only.
    /// </summary>
    private void Publish(long key, TerrainTile tile, bool speculative)
    {
        _published.Set(key, tile, speculative);
        if (_published.Count > _capacity) _published.TrimTo(_capacity - _capacity / 16, SpeculativeReserve);
    }

    /// <summary>Whether only speculative consumers asked for the tile.</summary>
    private bool IsSpeculative(TileProduct tile)
    {
        foreach ((TileConsumer consumer, long _) in tile.Askers)
        {
            if (!_host.IsSpeculative(consumer)) return false;
        }
        return true;
    }

    /// <summary>Whether only pregeneration asked for the tile.</summary>
    private bool IsPregenerationOnly(TileProduct tile)
    {
        foreach ((TileConsumer consumer, long _) in tile.Askers)
        {
            if (!_host.IsPregeneration(consumer)) return false;
        }
        return true;
    }

    /// <summary>Starts the workers, with the first tile asked for.</summary>
    private void StartWorkers()
    {
        if (_started) return;
        _started = true;
        _finishers.Start();
        _reader.Start();
    }

    /// <summary>Works out what a tile costs from nothing, at the models' current measured speeds. Device thread only.</summary>
    private void MeasureNominalCost()
    {
        double cost = _builder.CostOf(FarTile, FarTile, new HashSet<string>(), plan: false);
        Volatile.Write(ref _nominalCost, cost > 0 ? cost : 1.0);
    }

    // ---------------------------------------------------------------- the workers

    /// <summary>A finishing worker's job: the tile made from its inputs, written and announced, then delivered.</summary>
    private void Finish(FinishJob job)
    {
        TerrainTile made = null;
        Exception error = null;
        long start = Stopwatch.GetTimestamp();
        try
        {
            made = _builder.Finish(job.Inputs);
        }
        catch (Exception e)
        {
            error = e;
        }
        finally
        {
            job.Inputs.Dispose();
        }

        if (made != null)
        {
            double finishMillis = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            _host.Generated(made, job.Epoch == Epoch, job.DeviceMillis, finishMillis);
        }
        job.Delivered = true;
        DeliverFromWorker(job.Tile, made, error);
    }

    /// <summary>A finishing job threw past its own handling (a bug): its tile fails rather than leave anyone waiting.</summary>
    private void FinishFailed(FinishJob job, Exception error)
    {
        if (!job.Delivered) DeliverFromWorker(job.Tile, null, error);
    }

    /// <summary>The database reader's job: one tile looked for.</summary>
    private void Load(TileProduct tile)
    {
        long generatedBefore = _host.GeneratedForStore;
        TerrainTile stored = null;
        try
        {
            stored = _host.Store?.TryLoad(tile.TileX, tile.TileZ);
        }
        catch (Exception)
        {
            // A read error is the database's to report (it stops reading for the session); the tile is made instead.
        }
        Answer(tile, stored, generatedBefore);
    }

    /// <summary>Sends the reader's answer back to the device thread.</summary>
    private void Answer(TileProduct tile, TerrainTile stored, long generatedBefore = 0)
    {
        _stored.Enqueue(new StoredAnswer(tile, stored, generatedBefore));
        Scheduler.Wake();
    }
}
