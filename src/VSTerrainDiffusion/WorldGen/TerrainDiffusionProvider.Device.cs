using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Scheduling;
using VSTerrainDiffusion.WorldGen.Device;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The device: the thread that owns the pipeline's latent and decoder stages and makes every tile and draft block
/// in rounds, the consumers that ask it for them, and what the tile line asks of the provider (the tile database and
/// what happens around a finished tile).
///
/// <para><b>Consumers</b> are the units of fairness (<see cref="TileConsumer"/>): each with work gets a fair share of
/// the device every round, and one with none gives its share to the others. Tiles have one consumer per kind of work
/// asking for them (<see cref="TerrainCallerKind"/>), made the first time that kind asks; the calling thread's is chosen
/// by what it is doing (<see cref="TerrainCaller"/>).</para>
/// </summary>
public sealed partial class TerrainDiffusionProvider : ITileLineHost
{
    /// <summary>The device thread and its rounds.</summary>
    private DeviceScheduler _device;

    /// <summary>Terrain tiles: made once each, published for any thread.</summary>
    private TileLine _tileLine;

    /// <summary>The model's draft, block by block; null in a world whose model reads no rivers.</summary>
    private DraftLine _draftLine;

    /// <summary>Each kind of work's tile consumer, made the first time it asks. Read without locks.</summary>
    private readonly ConcurrentDictionary<TerrainCallerKind, TileConsumer<TerrainTile>> _tileConsumers = new();

    /// <summary>
    /// The kind of work behind each tile consumer, for the tile line's questions about who asked (speculatively, for
    /// pregeneration). Entered before the consumer can be seen, so it is always there for one that can.
    /// </summary>
    private readonly ConcurrentDictionary<TileConsumer, TerrainCallerKind> _callerKinds = new();

    /// <summary>Draft blocks for river routing, asked by the drawing workers and code inside a drawing.</summary>
    private TileConsumer<float[]> _routingDraft;

    /// <summary>Draft blocks for everyone else (<see cref="Api.DraftMap"/>).</summary>
    private TileConsumer<float[]> _mapDraft;

    /// <summary>Raises <see cref="TileGenerated"/> off the threads that make tiles.</summary>
    private TileEventRelay _events;

    /// <summary>
    /// Builds the device - its lines, consumers and threads - and starts it. Called once, from the constructor.
    /// </summary>
    /// <param name="tileCapacity">Published tiles kept at most.</param>
    private void StartDevice(int tileCapacity)
    {
        _events = new TileEventRelay(() => TileGenerated, _logger);

        var builder = new TileBuilder(_pipeline, _settings, DetailAmplification.For(_settings), _tileSize);
        _tileLine = new TileLine(builder, _riverInputs, this, tileCapacity);
        _draftLine = _pipeline.HasDraft ? new DraftLine(_pipeline) : null;

        var lines = new List<ProductLine> { _tileLine };
        if (_draftLine != null) lines.Add(_draftLine);
        // A tile's worth of device time per consumer per round, at the models' measured speeds.
        _device = new DeviceScheduler("TerrainDiffusion", lines, () => _tileLine.NominalCost, DeviceFaulted);
        _riverInputs?.AttachTo(_device);

        // World generation's consumer first, so it leads the round-robin order (a tie-break only).
        TileConsumerFor(TerrainCallerKind.WorldGeneration);
        if (_draftLine != null)
        {
            _routingDraft = _device.AddConsumer("River routing", _draftLine, ConsumerOrder.Urgency);
            _mapDraft = _device.AddConsumer("Draft map", _draftLine, ConsumerOrder.Urgency);
        }
        _device.Start();
    }

    /// <summary>The tile consumer the calling thread asks through: its kind of work's (<see cref="TerrainCaller"/>).</summary>
    private TileConsumer<TerrainTile> ConsumerForCaller() => TileConsumerFor(TerrainCaller.Current);

    /// <summary>
    /// <paramref name="kind"/>'s tile consumer, made and added to the device's rounds the first time it is asked for.
    /// Any thread. Two threads making the same kind's at once both get the one that was entered first; the other is
    /// never added.
    /// </summary>
    internal TileConsumer<TerrainTile> TileConsumerFor(TerrainCallerKind kind)
    {
        if (_tileConsumers.TryGetValue(kind, out TileConsumer<TerrainTile> consumer)) return consumer;

        TileConsumer<TerrainTile> made = _device.NewConsumer(kind.Name, _tileLine, kind.Order, kind.Weight);
        _callerKinds[made] = kind;
        if (!_tileConsumers.TryAdd(kind, made))
        {
            _callerKinds.TryRemove(made, out _);
            return _tileConsumers[kind];
        }
        _device.Add(made);
        return made;
    }

    /// <summary>
    /// Asks for tiles without waiting for them, on behalf of <paramref name="kind"/>: through its consumer's request
    /// handle (<see cref="RequestHandle{TResult}"/>), so no thread waits on the device. Each tile is ordered by its
    /// distance from the nearest player, among the kind's own requests. Any thread; never blocks.
    /// </summary>
    /// <param name="tiles">Tile coordinates.</param>
    /// <param name="kind">Whose request it is.</param>
    /// <param name="cancellation">Withdraws every tile not yet delivered; one nobody else waits for is not made.</param>
    /// <returns>
    /// The tiles, in the order asked; or fails with a <see cref="ProductFailedException"/> for a tile that could not
    /// be made, or <see cref="ObjectDisposedException"/> once the terrain is disposed; or is cancelled.
    /// </returns>
    internal Task<TerrainTile[]> RequestTiles(IReadOnlyList<(int X, int Z)> tiles, TerrainCallerKind kind,
                                              CancellationToken cancellation)
    {
        if (tiles.Count == 0) return Task.FromResult(Array.Empty<TerrainTile>());

        RequestHandle<TerrainTile> requests = TileConsumerFor(kind).Requests;
        var made = new Task<TerrainTile>[tiles.Count];
        using (TerrainCaller.ActingFor(kind)) // so a tile already kept is read as the kind reads
        {
            for (int i = 0; i < made.Length; i++)
            {
                (int tileX, int tileZ) = tiles[i];
                made[i] = requests.Request(TileLine.KeyOf(tileX, tileZ), UrgencyOf(tileX, tileZ), cancellation);
            }
        }
        return Task.WhenAll(made);
    }

    /// <summary>The device thread died of an exception: a bug, after which no terrain can be made. Stops the game.</summary>
    private void DeviceFaulted(Exception error) =>
        throw DiffusionFailure.Fatal(_logger, "Terrain Diffusion's device thread failed, so no terrain can be made.", error);

    /// <summary>
    /// Each consumer's share of the device so far and its queue, for <c>/tdiff status</c>: one line per consumer that
    /// has asked for anything. "In flight" is asked and not answered yet - queued for the device, waiting for river
    /// drawings or the tile database, or being made; "queued" is the part ready and waiting for its turn.
    /// </summary>
    public IReadOnlyList<string> DeviceShares
    {
        get
        {
            IReadOnlyList<TileConsumer> consumers = _device.Consumers;
            double total = consumers.Sum(consumer => consumer.Statistics.ServedCost);
            var lines = new List<string>(consumers.Count);
            foreach (TileConsumer consumer in consumers)
            {
                ConsumerStatistics stats = consumer.Statistics;
                if (stats.Requests == 0) continue;
                double share = total <= 0 ? 0 : stats.ServedCost * 100 / total;
                long withdrawn = stats.Withdrawn;
                lines.Add($"{consumer.Name}: {share:0}% of the device, {stats.Served:N0} made for it; " +
                          $"{stats.Requests:N0} asked, {stats.InFlight:N0} in flight ({stats.Waiting:N0} queued)" +
                          (withdrawn == 0 ? "" : $", {withdrawn:N0} withdrawn"));
            }
            return lines;
        }
    }

    /// <summary>The device's rounds and the tile line's state, for <c>/tdiff status</c>.</summary>
    public string DeviceStatus =>
        $"{_device.Rounds} rounds; {_tileLine.PublishedCount} tiles kept, {_tileLine.Finishing} finishing" +
        (_tileLine.Deferred == 0 ? "" : $", {_tileLine.Deferred} put back for a dropped drawing") +
        (_draftLine == null ? "" : $"; {_draftLine.KeptCount} draft blocks kept") +
        (_events.Dropped == 0 ? "" : $"; {_events.Dropped} tile notices dropped");

    // ---------------------------------------------------------------- ITileLineHost

    /// <inheritdoc/>
    TerrainTileStore ITileLineHost.Store => _store;

    /// <inheritdoc/>
    long ITileLineHost.GeneratedForStore => System.Threading.Interlocked.Read(ref _generatedForStore);

    /// <inheritdoc/>
    bool ITileLineHost.IsKnownAbsent(long key) => _absent.ContainsKey(key);

    /// <inheritdoc/>
    void ITileLineHost.MissingFromStore(long key, long generatedBefore, bool pregenerationOnly)
    {
        MarkAbsent(key, generatedBefore);
        if (!pregenerationOnly && StoredTerrainGate.CountsGeneration) CountOutsideStore((int)(key >> 32), (int)key);
    }

    /// <inheritdoc/>
    void ITileLineHost.LoadedFromStore(TerrainTile tile) => _events.Raise(tile);

    /// <inheritdoc/>
    void ITileLineHost.Making(long key, bool speculative)
    {
        if (!speculative) WarnIfThrashing(key);
    }

    /// <inheritdoc/>
    void ITileLineHost.Generated(TerrainTile tile, bool current, double deviceMillis, double finishMillis)
    {
        int tileX = IntMath.FloorDiv(tile.BlockX, _tileSize), tileZ = IntMath.FloorDiv(tile.BlockZ, _tileSize);
        // A tile made before the height mapping changed is still delivered, but describes another landscape.
        if (current)
        {
            _store?.Save(tileX, tileZ, tile);
            System.Threading.Interlocked.Increment(ref _generatedForStore);
            _absent.TryRemove(TileLine.KeyOf(tileX, tileZ), out _);
        }
        CountGenerated(tileX, tileZ, deviceMillis, finishMillis);
        _events.Raise(tile);
    }

    /// <inheritdoc/>
    bool ITileLineHost.IsSpeculative(TileConsumer consumer) =>
        _callerKinds.TryGetValue(consumer, out TerrainCallerKind kind) && kind.Speculative;

    /// <inheritdoc/>
    bool ITileLineHost.IsPregeneration(TileConsumer consumer) =>
        _callerKinds.TryGetValue(consumer, out TerrainCallerKind kind) && kind == TerrainCallerKind.Pregeneration;

    /// <inheritdoc/>
    bool ITileLineHost.ReadsSpeculatively => TerrainCaller.Current.Speculative;
}
