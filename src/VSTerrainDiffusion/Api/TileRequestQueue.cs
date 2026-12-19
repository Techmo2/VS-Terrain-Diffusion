using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VSTerrainDiffusion.WorldGen;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// The terrain tiles other mods' requests are waiting on that only the model can make, made one at a time in
/// the order that serves them best, with no thread waiting on any of them but the one making it.
///
/// <para><b>Why a queue.</b> A request used to be a task on the thread pool that blocked until its tiles were
/// made. A map of places nobody has been asks for hundreds of tiles, each of them minutes from its turn
/// behind the chunks players are waiting for, and the pool ran dry of threads waiting on the device. Here a
/// tile is a job, and a request is only the jobs it waits on: any number of requests cost no threads, a
/// tile two requests (or two mods) want is made once, and a tile nobody waits on any more is never made.</para>
///
/// <para><b>Order.</b> Each <see cref="RequestPriority"/> has a worker of its own, so terrain wanted now is
/// never stuck behind terrain wanted some day. The normal worker takes the tile nearest a player first,
/// reckoned again each time it takes one, as the world's own chunk generation is; the background worker
/// takes tiles in the order they were asked for, each behind every player's terrain on the device
/// (<see cref="TerrainDiffusionProvider.GetTileInBackground"/>). A normal request for a tile still queued in
/// the background moves it to the normal queue. One the background worker has already started is finished
/// at its pace.</para>
///
/// <para>Only what the model has to make is queued here: the caller has already looked in memory and the
/// tile database (<see cref="TerrainMap"/>). The workers start on the first request, so a world nobody asks
/// anything of has none.</para>
/// </summary>
internal sealed class TileRequestQueue : IDisposable
{
    /// <summary>One tile to make, shared by every request waiting on it.</summary>
    private sealed class TileJob
    {
        /// <summary>The tile's X, in tiles.</summary>
        public readonly int TileX;

        /// <summary>The tile's Z, in tiles.</summary>
        public readonly int TileZ;

        /// <summary>The queue it is in: the most urgent of the requests waiting on it.</summary>
        public RequestPriority Priority;

        /// <summary>Requests waiting on it; when the last one is cancelled before it starts, it is dropped.</summary>
        public int Waiters;

        /// <summary>Whether a worker has taken it, after which it is finished whoever still waits.</summary>
        public bool Started;

        /// <summary>The tile, or why it could not be made. Continuations run off the worker's thread.</summary>
        public readonly TaskCompletionSource<TerrainTile> Result =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>A job for a tile.</summary>
        /// <param name="tileX">The tile's X.</param>
        /// <param name="tileZ">The tile's Z.</param>
        /// <param name="priority">The first request's priority.</param>
        public TileJob(int tileX, int tileZ, RequestPriority priority)
        {
            TileX = tileX;
            TileZ = tileZ;
            Priority = priority;
        }
    }

    /// <summary>Makes a tile in turn with chunk generation (<see cref="TerrainDiffusionProvider.GetTile"/>).</summary>
    private readonly Func<int, int, TerrainTile> _make;

    /// <summary>Makes a tile behind everything else (<see cref="TerrainDiffusionProvider.GetTileInBackground"/>).</summary>
    private readonly Func<int, int, TerrainTile> _makeInBackground;

    /// <summary>How urgent a tile is now; lower first (<see cref="TerrainDiffusionProvider.UrgencyOf"/>).</summary>
    private readonly Func<int, int, long> _urgency;

    /// <summary>Guards everything below; workers wait on it for work.</summary>
    private readonly object _lock = new();

    /// <summary>Every job queued or being made, by <see cref="Key"/>.</summary>
    private readonly Dictionary<long, TileJob> _jobs = new();

    /// <summary>Jobs not yet started, one list per <see cref="RequestPriority"/>, in the order they were asked for.</summary>
    private readonly List<TileJob>[] _queued = { new(), new() };

    /// <summary>The workers, one per priority, once the first request has come.</summary>
    private Thread[] _workers;

    /// <summary>Set when the world ends: nothing more is taken, and everything queued fails.</summary>
    private bool _disposed;

    /// <summary>The exception a request gets once the world has ended.</summary>
    private readonly Func<Exception> _ended;

    /// <summary>A queue for one world's terrain.</summary>
    /// <param name="provider">The world's terrain, which makes the tiles.</param>
    /// <param name="ended">Makes the exception for a request the world ended under.</param>
    public TileRequestQueue(TerrainDiffusionProvider provider, Func<Exception> ended)
        : this(provider.GetTile, provider.GetTileInBackground, provider.UrgencyOf, ended)
    {
    }

    /// <summary>A queue over any tile maker: the world's terrain, or a stand-in under test.</summary>
    /// <param name="make">Makes a tile in turn with chunk generation, blocking until it is made.</param>
    /// <param name="makeInBackground">Makes a tile behind everything else, blocking until it is made.</param>
    /// <param name="urgency">How urgent a tile is now; lower is made first.</param>
    /// <param name="ended">Makes the exception for a request the world ended under.</param>
    internal TileRequestQueue(Func<int, int, TerrainTile> make, Func<int, int, TerrainTile> makeInBackground,
                              Func<int, int, long> urgency, Func<Exception> ended)
    {
        _make = make;
        _makeInBackground = makeInBackground;
        _urgency = urgency;
        _ended = ended;
    }

    /// <summary>
    /// The given tiles, made by the model in turn. Completes when all are made; fails if any could not be,
    /// or if the world ends first; is cancelled by <paramref name="cancellation"/>, which also drops any of
    /// them that no other request waits on and that have not been started.
    /// </summary>
    /// <param name="tiles">Tile coordinates, none of them in memory or the tile database when last looked.</param>
    /// <param name="priority">How soon they are wanted.</param>
    /// <param name="cancellation">Cancels the request.</param>
    /// <returns>The tiles, in the order asked for.</returns>
    public Task<TerrainTile[]> Make(IReadOnlyList<(int X, int Z)> tiles, RequestPriority priority,
                                    CancellationToken cancellation)
    {
        if (tiles.Count == 0) return Task.FromResult(Array.Empty<TerrainTile>());

        var jobs = new TileJob[tiles.Count];
        lock (_lock)
        {
            if (_disposed) return Task.FromException<TerrainTile[]>(_ended());

            for (int i = 0; i < jobs.Length; i++)
            {
                (int tileX, int tileZ) = tiles[i];
                long key = Key(tileX, tileZ);
                if (!_jobs.TryGetValue(key, out TileJob job))
                {
                    job = new TileJob(tileX, tileZ, priority);
                    _jobs[key] = job;
                    _queued[(int)priority].Add(job);
                }
                else if (priority < job.Priority && !job.Started)
                {
                    // Wanted sooner than whoever asked first: into the sooner queue.
                    _queued[(int)job.Priority].Remove(job);
                    job.Priority = priority;
                    _queued[(int)priority].Add(job);
                }
                job.Waiters++;
                jobs[i] = job;
            }

            StartWorkers();
            Monitor.PulseAll(_lock);
        }

        var results = new Task<TerrainTile>[jobs.Length];
        for (int i = 0; i < jobs.Length; i++) results[i] = jobs[i].Result.Task;
        Task<TerrainTile[]> all = Task.WhenAll(results);
        return cancellation.CanBeCanceled ? Cancellable(all, jobs, cancellation) : all;
    }

    /// <summary>
    /// <paramref name="all"/>, or cancelled by <paramref name="cancellation"/>, in which case this request stops
    /// waiting on its jobs.
    /// </summary>
    private async Task<TerrainTile[]> Cancellable(Task<TerrainTile[]> all, TileJob[] jobs, CancellationToken cancellation)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (cancellation.Register(() => cancelled.TrySetResult()))
        {
            if (await Task.WhenAny(all, cancelled.Task).ConfigureAwait(false) == all)
                return await all.ConfigureAwait(false);
        }

        Leave(jobs);
        throw new OperationCanceledException(cancellation);
    }

    /// <summary>
    /// Stops a cancelled request waiting on its jobs, and drops those nobody else waits on and no worker has
    /// started.
    /// </summary>
    private void Leave(TileJob[] jobs)
    {
        lock (_lock)
        {
            foreach (TileJob job in jobs)
            {
                if (--job.Waiters > 0 || job.Started || job.Result.Task.IsCompleted) continue;
                _queued[(int)job.Priority].Remove(job);
                _jobs.Remove(Key(job.TileX, job.TileZ));
                job.Result.TrySetCanceled();
            }
        }
    }

    /// <summary>Starts the workers on the first request. The caller holds <see cref="_lock"/>.</summary>
    private void StartWorkers()
    {
        if (_workers != null) return;

        _workers = new Thread[_queued.Length];
        for (int p = 0; p < _workers.Length; p++)
        {
            var priority = (RequestPriority)p;
            _workers[p] = new Thread(() => Work(priority))
            {
                IsBackground = true,
                Name = "Terrain Diffusion requests (" + priority.ToString().ToLowerInvariant() + ")"
            };
            _workers[p].Start();
        }
    }

    /// <summary>A worker: takes its queue's next job, makes the tile, and hands it to everyone waiting.</summary>
    /// <param name="priority">The queue it serves.</param>
    private void Work(RequestPriority priority)
    {
        List<TileJob> queue = _queued[(int)priority];
        while (true)
        {
            TileJob job;
            lock (_lock)
            {
                while (queue.Count == 0 && !_disposed) Monitor.Wait(_lock);
                if (_disposed) return;
                job = Take(queue, priority);
                job.Started = true;
            }

            try
            {
                TerrainTile tile = priority == RequestPriority.Background
                    ? _makeInBackground(job.TileX, job.TileZ)
                    : _make(job.TileX, job.TileZ);
                job.Result.TrySetResult(tile);
            }
            catch (Exception e)
            {
                job.Result.TrySetException(e);
            }
            finally
            {
                lock (_lock) _jobs.Remove(Key(job.TileX, job.TileZ));
            }
        }
    }

    /// <summary>
    /// Removes and returns a queue's next job: the tile nearest a player for the normal queue, the oldest for the
    /// background one. The caller holds <see cref="_lock"/>, and the queue is not empty.
    /// </summary>
    private TileJob Take(List<TileJob> queue, RequestPriority priority)
    {
        int best = 0;
        if (priority == RequestPriority.Normal)
        {
            long bestUrgency = long.MaxValue;
            for (int i = 0; i < queue.Count; i++)
            {
                long urgency = _urgency(queue[i].TileX, queue[i].TileZ);
                if (urgency >= bestUrgency) continue;
                bestUrgency = urgency;
                best = i;
            }
        }

        TileJob job = queue[best];
        queue.RemoveAt(best);
        return job;
    }

    /// <summary>A tile's key in <see cref="_jobs"/>.</summary>
    private static long Key(int tileX, int tileZ) => ((long)tileX << 32) | (uint)tileZ;

    /// <summary>
    /// Ends the queue with its world: every job not started fails, the workers stop once they finish the tile
    /// in hand (which fails too, the world's terrain having gone), and later requests fail at once.
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (List<TileJob> queue in _queued)
            {
                foreach (TileJob job in queue)
                {
                    _jobs.Remove(Key(job.TileX, job.TileZ));
                    job.Result.TrySetException(_ended());
                }
                queue.Clear();
            }
            Monitor.PulseAll(_lock);
        }
    }
}
