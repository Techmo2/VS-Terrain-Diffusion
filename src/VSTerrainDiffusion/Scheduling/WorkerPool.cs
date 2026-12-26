using System;
using System.Threading;

namespace VSTerrainDiffusion.Scheduling;

/// <summary>
/// A fixed set of worker threads fed by one owner thread - the device thread - each through a single-producer inbox
/// of its own: the owner posts a job and moves on, never waiting for a worker. How a job's result goes back is the
/// handler's business (typically a multiple-producer queue to the owner and a wake).
///
/// <para><b>Load.</b> Each worker counts the jobs posted to it and not yet finished; the owner reads the counts to post
/// to the least loaded worker (<see cref="Post"/>), or only to an idle one (<see cref="TryPostToIdle"/>), which keeps
/// the choice of what to do next with the owner until the last moment (most urgent first).</para>
///
/// <para><b>Stopping.</b> <see cref="Stop"/> asks every worker to end after the job in hand, leaving what is still
/// queued undone (the owner fails it); it waits for them only when told to, since a worker that runs other mods' code
/// may never come back.</para>
/// </summary>
/// <typeparam name="TJob">What a worker is given.</typeparam>
internal sealed class WorkerPool<TJob>
{
    /// <summary>One worker: its thread, its inbox and its signal.</summary>
    private sealed class Worker
    {
        /// <summary>Jobs from the owner.</summary>
        public readonly SpscQueue<TJob> Inbox = new();

        /// <summary>What the worker sleeps on when its inbox is empty.</summary>
        public readonly Parker Parker = new();

        /// <summary>The thread.</summary>
        public Thread Thread;

        /// <summary>Jobs posted and not yet finished: raised by the owner, lowered by the worker.</summary>
        public int Outstanding;
    }

    /// <summary>The workers.</summary>
    private readonly Worker[] _workers;

    /// <summary>Runs one job, on its worker's thread.</summary>
    private readonly Action<TJob> _handle;

    /// <summary>Told of a job's exception the handler let escape; the worker carries on.</summary>
    private readonly Action<TJob, Exception> _failed;

    /// <summary>Called after each job, once the worker counts it finished: wakes an owner waiting for an idle worker.</summary>
    private readonly Action _finished;

    /// <summary>The workers' role and layer (<see cref="SchedulerThreads"/>).</summary>
    private readonly string _role;
    private readonly int _layer;

    /// <summary>Set once the pool is stopping.</summary>
    private volatile bool _stopping;

    /// <summary>Whether the threads have been started.</summary>
    private bool _started;

    /// <summary>A pool of <paramref name="count"/> workers; call <see cref="Start"/> before posting.</summary>
    /// <param name="name">The threads' name, numbered.</param>
    /// <param name="count">How many workers.</param>
    /// <param name="role">What they do, for <see cref="SchedulerThreads"/>' messages.</param>
    /// <param name="layer">Their layer (<see cref="SchedulerThreads"/>): what they may wait for.</param>
    /// <param name="handle">Runs one job; should catch its own failures and report them with the result.</param>
    /// <param name="failed">Told of an exception <paramref name="handle"/> let escape, for the job's sake.</param>
    /// <param name="finished">
    /// Called after each job once it no longer counts as outstanding, or null: an owner that posts only to idle workers
    /// (<see cref="TryPostToIdle"/>) wakes on it, since the job's result may reach it before the worker is idle.
    /// </param>
    public WorkerPool(string name, int count, string role, int layer, Action<TJob> handle, Action<TJob, Exception> failed,
                      Action finished = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        _handle = handle ?? throw new ArgumentNullException(nameof(handle));
        _failed = failed ?? throw new ArgumentNullException(nameof(failed));
        _finished = finished;
        _role = role;
        _layer = layer;

        _workers = new Worker[count];
        for (int i = 0; i < count; i++)
        {
            Worker worker = _workers[i] = new Worker();
            worker.Thread = new Thread(() => Loop(worker)) { IsBackground = true, Name = $"{name} {i + 1}" };
        }
    }

    /// <summary>How many workers there are.</summary>
    public int Count => _workers.Length;

    /// <summary>Jobs posted and not yet finished, over all workers. Any thread; a snapshot.</summary>
    public int Outstanding
    {
        get
        {
            int total = 0;
            foreach (Worker worker in _workers) total += Volatile.Read(ref worker.Outstanding);
            return total;
        }
    }

    /// <summary>Starts the threads. Once.</summary>
    public void Start()
    {
        if (_started) throw new InvalidOperationException("The worker pool has already been started.");
        _started = true;
        foreach (Worker worker in _workers) worker.Thread.Start();
    }

    /// <summary>Posts <paramref name="job"/> to the least loaded worker. Owner only; never blocks.</summary>
    public void Post(TJob job)
    {
        Worker least = _workers[0];
        int fewest = Volatile.Read(ref least.Outstanding);
        for (int i = 1; i < _workers.Length && fewest > 0; i++)
        {
            int outstanding = Volatile.Read(ref _workers[i].Outstanding);
            if (outstanding < fewest)
            {
                least = _workers[i];
                fewest = outstanding;
            }
        }
        PostTo(least, job);
    }

    /// <summary>Posts <paramref name="job"/> to a worker with nothing to do, if there is one. Owner only; never blocks.</summary>
    /// <returns>Whether it was posted.</returns>
    public bool TryPostToIdle(TJob job)
    {
        foreach (Worker worker in _workers)
        {
            if (Volatile.Read(ref worker.Outstanding) != 0) continue;
            PostTo(worker, job);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Asks every worker to stop after the job in hand; what is still queued is left undone. Owner only.
    /// </summary>
    /// <param name="wait">
    /// Whether to wait for them to end: only for workers that run nothing but Terrain Diffusion's own bounded work.
    /// </param>
    public void Stop(bool wait)
    {
        _stopping = true;
        foreach (Worker worker in _workers) worker.Parker.Unpark();
        if (!wait || !_started) return;
        foreach (Worker worker in _workers)
        {
            if (worker.Thread != Thread.CurrentThread) worker.Thread.Join();
        }
    }

    /// <summary>Queues a job with one worker and wakes it.</summary>
    private static void PostTo(Worker worker, TJob job)
    {
        Interlocked.Increment(ref worker.Outstanding);
        worker.Inbox.Enqueue(job);
        worker.Parker.Unpark();
    }

    /// <summary>A worker's life: its jobs in order, sleeping when there are none, until the pool stops.</summary>
    private void Loop(Worker worker)
    {
        SchedulerThreads.Mark(_role, _layer);
        while (!_stopping)
        {
            if (!worker.Inbox.TryDequeue(out TJob job))
            {
                worker.Parker.Park();
                continue;
            }

            try
            {
                _handle(job);
            }
            catch (Exception e)
            {
                _failed(job, e);
            }
            finally
            {
                Interlocked.Decrement(ref worker.Outstanding);
                _finished?.Invoke();
            }
        }
    }
}
