using System;
using System.Collections.Generic;
using System.Linq;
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
/// the device every round, and one with none gives its share to the others. The calling thread's consumer is chosen
/// by what it is doing (<see cref="ConsumerForCaller"/>).</para>
/// </summary>
public sealed partial class TerrainDiffusionProvider : ITileLineHost
{
    /// <summary>The device thread and its rounds.</summary>
    private DeviceScheduler _device;

    /// <summary>Terrain tiles: made once each, published for any thread.</summary>
    private TileLine _tileLine;

    /// <summary>The model's draft, block by block; null in a world whose model reads no rivers.</summary>
    private DraftLine _draftLine;

    /// <summary>Tiles for chunk generation and every other caller in earnest.</summary>
    private TileConsumer<TerrainTile> _worldGeneration;

    /// <summary>Tiles for chunk peeks (<see cref="ChunkPeekScope"/>): speculative, thrown away.</summary>
    private TileConsumer<TerrainTile> _peeks;

    /// <summary>Tiles for pregeneration and background requests: speculative, for later, in the order asked.</summary>
    private TileConsumer<TerrainTile> _pregeneration;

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

        _worldGeneration = _device.AddConsumer("World generation", _tileLine, ConsumerOrder.Urgency);
        _peeks = _device.AddConsumer("Chunk peeks", _tileLine, ConsumerOrder.Urgency);
        _pregeneration = _device.AddConsumer("Pregeneration", _tileLine, ConsumerOrder.Arrival);
        if (_draftLine != null)
        {
            _routingDraft = _device.AddConsumer("River routing", _draftLine, ConsumerOrder.Urgency);
            _mapDraft = _device.AddConsumer("Draft map", _draftLine, ConsumerOrder.Urgency);
        }
        _device.Start();
    }

    /// <summary>
    /// The tile consumer the calling thread asks through: pregeneration's when it pregenerates, the peeks' inside a
    /// chunk peek, world generation's otherwise.
    /// </summary>
    private TileConsumer<TerrainTile> ConsumerForCaller() =>
        _pregenerating ? _pregeneration : ChunkPeekScope.Active ? _peeks : _worldGeneration;

    /// <summary>The device thread died of an exception: a bug, after which no terrain can be made. Stops the game.</summary>
    private void DeviceFaulted(Exception error) =>
        throw DiffusionFailure.Fatal(_logger, "Terrain Diffusion's device thread failed, so no terrain can be made.", error);

    /// <summary>
    /// Each consumer's share of the device so far, and what it waits for, for <c>/tdiff status</c>: one line per
    /// consumer that has asked for anything.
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
                lines.Add($"{consumer.Name}: {stats.Served} of {stats.Requests} served, {share:0}% of the device, " +
                          $"{stats.Waiting} waiting");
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
    bool ITileLineHost.IsSpeculative(TileConsumer consumer) => consumer == _peeks || consumer == _pregeneration;

    /// <inheritdoc/>
    bool ITileLineHost.IsPregeneration(TileConsumer consumer) => consumer == _pregeneration;

    /// <inheritdoc/>
    bool ITileLineHost.ReadsSpeculatively => _pregenerating || ChunkPeekScope.Active;
}
