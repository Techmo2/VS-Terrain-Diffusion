using System;
using System.Threading;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Scheduling;

namespace VSTerrainDiffusion.WorldGen.Device;

/// <summary>
/// Raises <see cref="TerrainDiffusionProvider.TileGenerated"/> on a thread of its own, so the handlers - the debug map,
/// or any other mod's - never run on a thread that makes tiles: a handler that blocks, or takes a lock a tile's
/// requester holds, delays only later notices, never a tile.
///
/// <para>The notices are a queue from any thread to the relay thread. Only a few hundred wait at most: past that, new
/// ones are dropped and counted, so a handler that stops for good costs a bounded amount of memory.</para>
/// </summary>
internal sealed class TileEventRelay
{
    /// <summary>Notices waiting at most before new ones are dropped.</summary>
    private const int MaxWaiting = 256;

    /// <summary>The handlers to call, read for every notice (subscribers come and go).</summary>
    private readonly Func<Action<TerrainTile>> _handlers;

    /// <summary>The server log, for handlers that throw.</summary>
    private readonly ILogger _logger;

    /// <summary>The tiles to announce.</summary>
    private readonly MpscQueue<TerrainTile> _queue = new();

    /// <summary>What the relay thread sleeps on.</summary>
    private readonly Parker _parker = new();

    /// <summary>Notices queued and not yet announced.</summary>
    private int _waiting;

    /// <summary>Notices dropped because too many were waiting.</summary>
    private long _dropped;

    /// <summary>1 once the relay thread has been started.</summary>
    private int _started;

    /// <summary>Set once the relay is stopping.</summary>
    private volatile bool _stopping;

    /// <summary>A relay calling whatever <paramref name="handlers"/> returns at the time.</summary>
    public TileEventRelay(Func<Action<TerrainTile>> handlers, ILogger logger)
    {
        _handlers = handlers;
        _logger = logger;
    }

    /// <summary>Notices dropped so far.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Announces <paramref name="tile"/>, later, on the relay thread. Any thread; never blocks.</summary>
    public void Raise(TerrainTile tile)
    {
        if (_stopping || _handlers() == null) return;
        if (Interlocked.Increment(ref _waiting) > MaxWaiting)
        {
            Interlocked.Decrement(ref _waiting);
            Interlocked.Increment(ref _dropped);
            return;
        }

        if (Interlocked.CompareExchange(ref _started, 1, 0) == 0)
        {
            new Thread(Loop) { IsBackground = true, Name = "TerrainDiffusion tile events" }.Start();
        }
        _queue.Enqueue(tile);
        _parker.Unpark();
    }

    /// <summary>Stops announcing. The relay thread is not waited for: a handler may never return.</summary>
    public void Stop()
    {
        _stopping = true;
        _parker.Unpark();
    }

    /// <summary>The relay thread: announces each tile in turn, sleeping when there are none.</summary>
    private void Loop()
    {
        while (!_stopping)
        {
            if (!_queue.TryDequeue(out TerrainTile tile))
            {
                _parker.Park();
                continue;
            }

            Interlocked.Decrement(ref _waiting);
            try
            {
                _handlers()?.Invoke(tile);
            }
            catch (Exception e)
            {
                _logger.Warning("[{0}] A TileGenerated handler threw: {1}", DiffusionPaths.ModId, e.Message);
            }
        }
    }
}
