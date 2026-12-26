using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace VSTerrainDiffusion.Pipeline;

/// <summary>
/// Decides which terrain tile gets the device next, in place of a plain lock.
///
/// The pipeline is not thread safe, so exactly one tile is generated at a time. With a plain
/// semaphore the order was whatever order the worldgen threads happened to arrive in, which after a
/// translocator hop means the player waits for every tile queued for where they used to be before
/// anything near where they now are is even started.
///
/// Work is ordered by how far it is from the nearest player, and work already running is abandoned
/// when something much closer turns up. Abandoning is safe - a window is only cached once it is
/// complete - but it is never free, so it takes a wide margin to trigger and a tile that has been
/// pushed aside a few times is left alone to finish.
///
/// <para>A tile can also step aside of its own accord, when it needs work done away from the device before
/// it can start - the rivers it is steered by, which other mods draw on the CPU, sometimes for seconds
/// (<see cref="InferenceStepAsideException"/>). The device goes to the next tile meanwhile, and the tile is
/// queued again, at the same standing, once that work is done. After <see cref="MaxStepAsides"/> it does the
/// work itself, on the device, so it always finishes.</para>
///
/// <para><b>Served work.</b> Short device work asked for away from the device (<see cref="RunServed"/>: the
/// draft, read by a river source routing over it) waits its turn like a tile, but a thread holding the device
/// that waits for work done away from it (<see cref="WaitServing"/>: a tile waiting for a drawing) runs it
/// meanwhile, on its own thread. So work away from the device may need the device without deadlock: whoever
/// holds the device and waits on it does that part for it.</para>
/// </summary>
public sealed class InferenceScheduler : IDisposable
{
    /// <summary>
    /// How much closer, in blocks, a waiting tile has to be before the running one is dropped.
    /// Wide enough that ordinary jitter in a player's position never triggers it.
    /// </summary>
    private const long PreemptionMarginBlocks = 2048;

    /// <summary>
    /// After this many interruptions a tile runs to the end whatever else arrives, so a player
    /// moving steadily through the world cannot starve one for ever.
    /// </summary>
    private const int MaxPreemptions = 3;

    /// <summary>
    /// Least time between one tile being dropped and the next. Every preemption throws away
    /// whatever that tile had computed, so without a floor a player moving steadily can have each
    /// arrival interrupt the last and the device spends its time redoing work rather than
    /// finishing any of it.
    /// </summary>
    private const long PreemptionCooldownMs = 2000;

    /// <summary>
    /// How many times a tile may step aside before it does what it waits for itself. Each time, the work
    /// it waits for is under way and other tiles' work can make it need more (their windows can push its
    /// own out of the caches), so a few allow for that without letting it wait for ever.
    /// </summary>
    private const int MaxStepAsides = 4;

    /// <summary>One caller waiting for, or holding, the device.</summary>
    private sealed class Waiter
    {
        /// <summary>Distance in blocks to the nearest player; smaller runs sooner.</summary>
        public long Priority;

        /// <summary>Times this work has been dropped part way through.</summary>
        public int Preemptions;

        /// <summary>Times this work has stepped aside to wait for work done away from the device.</summary>
        public int StepAsides;

        /// <summary>Set when it is this waiter's turn.</summary>
        public readonly ManualResetEventSlim Ready = new(false);

        /// <summary>The current attempt's token; replaced after each preemption.</summary>
        public PreemptionToken Token = new();

        /// <summary>For served work (<see cref="RunServed"/>), the work; null for a tile.</summary>
        public ServedWork Served;
    }

    /// <summary>
    /// Served work (<see cref="RunServed"/>), and how it ended: run on the device in its own turn, or by a holder
    /// waiting on the asker (<see cref="WaitServing"/>), whichever comes first.
    /// </summary>
    private sealed class ServedWork
    {
        /// <summary>Work that will run on the device.</summary>
        /// <param name="work">The work.</param>
        /// <param name="waiter">Its place in the queue.</param>
        public ServedWork(Func<object> work, Waiter waiter)
        {
            Work = work;
            Waiter = waiter;
        }

        /// <summary>The work.</summary>
        public readonly Func<object> Work;

        /// <summary>Its place in the queue, whose <see cref="Waiter.Ready"/> wakes the asker.</summary>
        public readonly Waiter Waiter;

        /// <summary>Whether a holder or the work's own turn has it. Under <see cref="_lock"/>.</summary>
        public bool Taken;

        /// <summary>Whether a holder ran it (set before <see cref="Waiter.Ready"/>).</summary>
        public bool Done;

        /// <summary>What it returned, when a holder ran it.</summary>
        public object Result;

        /// <summary>What it threw, when a holder ran it; null if it returned.</summary>
        public ExceptionDispatchInfo Failure;
    }

    /// <summary>Guards the queue, <see cref="_running"/> and <see cref="_lastPreemptionMs"/>.</summary>
    private readonly object _lock = new();

    /// <summary>
    /// <see cref="Environment.TickCount64"/> at the last preemption. Starts at zero, not
    /// <see cref="long.MinValue"/>: the tick count minus that overflows and the cooldown never expires.
    /// </summary>
    private long _lastPreemptionMs;

    /// <summary>Waiters not yet running, unordered; <see cref="Finish"/> picks the best.</summary>
    private readonly List<Waiter> _queue = new();

    /// <summary>The waiter holding the device, or null.</summary>
    private Waiter _running;

    /// <summary>
    /// Served work not yet taken, unordered; each is also queued (<see cref="_queue"/>), and leaves both when
    /// a holder takes it or its turn comes.
    /// </summary>
    private readonly List<ServedWork> _served = new();

    /// <summary>Whether the world is going away: work asked for now fails.</summary>
    private bool _disposed;

    /// <summary>Backing field of <see cref="PreemptionCount"/>.</summary>
    private long _preemptionCount;

    /// <summary>Backing field of <see cref="StepAsideCount"/>.</summary>
    private long _stepAsideCount;

    /// <summary>This thread's <see cref="Enter"/> waiter, released by <see cref="Exit"/>.</summary>
    [ThreadStatic] private static Waiter _entered;

    /// <summary>
    /// How deep this thread is inside the scheduler. Guards against a nested acquire, which would
    /// wait for a turn this same thread is already holding.
    /// </summary>
    [ThreadStatic] private static int _held;

    /// <summary>How many times a tile has been dropped part way through, for diagnostics.</summary>
    public long PreemptionCount => Interlocked.Read(ref _preemptionCount);

    /// <summary>How many times a tile has given the device back to wait for work done away from it, for diagnostics.</summary>
    public long StepAsideCount => Interlocked.Read(ref _stepAsideCount);

    /// <summary>
    /// Runs one tile's generation, waiting its turn and starting again if it is pushed aside or steps aside.
    /// <paramref name="priority"/> is a distance in blocks; smaller runs sooner.
    /// </summary>
    public T Run<T>(long priority, Func<T> work)
    {
        // Already holding the device on this thread. Nothing in the provider nests today, but a
        // second acquire here would deadlock the chunk thread, so it runs inline instead.
        if (_held > 0) return work();

        var waiter = new Waiter { Priority = priority, Token = new PreemptionToken(mayStepAside: true) };
        Task steppedAsideUntil = null;

        while (true)
        {
            if (steppedAsideUntil != null)
            {
                // Away from the device: other tiles run meanwhile.
                WaitQuietly(steppedAsideUntil);
                steppedAsideUntil = null;
            }

            Enqueue(waiter);
            waiter.Ready.Wait();

            try
            {
                _held++;
                using (InferencePreemption.Begin(waiter.Token))
                {
                    return work();
                }
            }
            catch (InferencePreemptedException)
            {
                Interlocked.Increment(ref _preemptionCount);

                // Come back with a fresh token, and higher standing than last time so this cannot
                // go round for ever.
                waiter.Preemptions++;
                waiter.Token = new PreemptionToken(waiter.StepAsides < MaxStepAsides);
                waiter.Ready.Reset();
            }
            catch (InferenceStepAsideException stepAside)
            {
                Interlocked.Increment(ref _stepAsideCount);

                // Same standing when it comes back; after a few times it does the work itself.
                waiter.StepAsides++;
                waiter.Token = new PreemptionToken(waiter.StepAsides < MaxStepAsides);
                waiter.Ready.Reset();
                steppedAsideUntil = stepAside.Until;
            }
            finally
            {
                _held--;
                Finish(waiter);
            }
        }
    }

    /// <summary>
    /// Waits for the work a tile stepped aside for, whatever its outcome: the next attempt meets a failure
    /// itself (and does the work on the device if it must).
    /// </summary>
    private static void WaitQuietly(Task work)
    {
        try
        {
            work.Wait();
        }
        catch (Exception)
        {
            // Seen again by the next attempt, which is where it belongs.
        }
    }

    /// <summary>
    /// Runs short device work that may be asked for away from the device - the draft, read while a river source
    /// routes over it. On a thread holding the device it runs at once. Otherwise it waits its turn at
    /// <paramref name="priority"/> (a distance in blocks; smaller runs sooner), unless a thread holding the device
    /// takes it first while waiting for work done away from the device (<see cref="WaitServing"/>). Either way it
    /// runs to the end: it is never dropped part way, so keep it short.
    /// </summary>
    /// <param name="priority">Its standing in the queue.</param>
    /// <param name="work">The work; it runs on whichever thread holds the device.</param>
    /// <exception cref="ObjectDisposedException">The world went away before it ran.</exception>
    public T RunServed<T>(long priority, Func<T> work)
    {
        // Ours already, on this thread: inside a tile, or serving.
        if (_held > 0)
        {
            using (InferencePreemption.Suspend()) return work();
        }

        var waiter = new Waiter { Priority = priority };
        var served = new ServedWork(() => work(), waiter);
        waiter.Served = served;
        lock (_lock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(InferenceScheduler));
            if (_running == null)
            {
                _running = waiter;
                served.Taken = true;
                waiter.Ready.Set();
            }
            else
            {
                // Queued without preempting the holder: dropping a tile for a moment's work would cost more than
                // waiting for it, and a holder waiting on this work takes it anyway.
                _queue.Add(waiter);
                _served.Add(served);
                Monitor.PulseAll(_lock);
            }
        }

        waiter.Ready.Wait();
        if (served.Done)
        {
            served.Failure?.Throw();
            return (T)served.Result;
        }
        if (!served.Taken) throw new ObjectDisposedException(nameof(InferenceScheduler));

        // Its own turn on the device. No attempt is bound, so nothing inside asks it to give way.
        try
        {
            _held++;
            return work();
        }
        finally
        {
            _held--;
            Finish(waiter);
        }
    }

    /// <summary>
    /// Waits for <paramref name="task"/>, work done away from the device, on a thread that may hold the device: if it
    /// does, it runs the served work asked for meanwhile (<see cref="RunServed"/>), most urgent first, since the
    /// task may need it and nothing else can run it while this thread holds the device. Returns once the task has
    /// completed, however it ended; the caller looks at the outcome.
    /// </summary>
    /// <param name="task">What this thread waits for.</param>
    public void WaitServing(Task task)
    {
        if (_held == 0)
        {
            WaitQuietly(task);
            return;
        }

        // Wakes the loop below when the task completes; served work wakes it as it is asked for.
        task.ContinueWith(_ =>
        {
            lock (_lock) Monitor.PulseAll(_lock);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        while (true)
        {
            ServedWork next;
            lock (_lock)
            {
                while (true)
                {
                    if (task.IsCompleted) return;
                    next = TakeServed();
                    if (next != null) break;
                    Monitor.Wait(_lock);
                }
            }
            Serve(next);
        }
    }

    /// <summary>The most urgent served work not taken yet, now taken; null if there is none. Under <see cref="_lock"/>.</summary>
    private ServedWork TakeServed()
    {
        ServedWork best = null;
        foreach (ServedWork served in _served)
        {
            if (best == null || Ranking(served.Waiter) < Ranking(best.Waiter)) best = served;
        }
        if (best == null) return null;

        _served.Remove(best);
        _queue.Remove(best.Waiter);
        best.Taken = true;
        return best;
    }

    /// <summary>
    /// Runs served work on this thread, which holds the device, and wakes its asker with the outcome. The holder's
    /// own attempt is set aside meanwhile, so the work is never dropped part way.
    /// </summary>
    private static void Serve(ServedWork served)
    {
        try
        {
            using (InferencePreemption.Suspend()) served.Result = served.Work();
        }
        catch (Exception e)
        {
            served.Failure = ExceptionDispatchInfo.Capture(e);
        }
        served.Done = true;
        served.Waiter.Ready.Set();
    }

    /// <summary>
    /// Takes the device for work that cannot simply be run again - a typed command, or the survey
    /// done while a world is being made. It goes ahead of queued tiles and is never interrupted.
    /// </summary>
    public void Enter()
    {
        if (_held++ > 0) return;          // already ours on this thread

        var waiter = new Waiter { Priority = 0, Preemptions = MaxPreemptions };
        _entered = waiter;
        Enqueue(waiter);
        waiter.Ready.Wait();
    }

    /// <summary>Gives back the device taken by <see cref="Enter"/>, once the outermost call exits.</summary>
    public void Exit()
    {
        if (--_held > 0) return;

        Waiter waiter = _entered;
        _entered = null;
        if (waiter != null) Finish(waiter);
    }

    /// <summary>
    /// Starts the waiter at once if the device is free; otherwise queues it, preempting the running work if
    /// this is far enough closer and the cooldown allows.
    /// </summary>
    private void Enqueue(Waiter waiter)
    {
        lock (_lock)
        {
            if (_running == null)
            {
                _running = waiter;
                waiter.Ready.Set();
                return;
            }

            _queue.Add(waiter);

            // Is the tile holding the device now far enough behind this one to be worth dropping?
            long now = Environment.TickCount64;
            if (_running.Preemptions < MaxPreemptions &&
                _running.Priority - waiter.Priority > PreemptionMarginBlocks &&
                now - _lastPreemptionMs >= PreemptionCooldownMs)
            {
                _lastPreemptionMs = now;
                _running.Token.Preempt();
            }
        }
    }

    /// <summary>
    /// Releases the device if <paramref name="waiter"/> holds it, and hands it to the best-ranked queued
    /// waiter.
    /// </summary>
    private void Finish(Waiter waiter)
    {
        lock (_lock)
        {
            if (_running != waiter) return;
            _running = null;

            Waiter next = null;
            int index = -1;
            for (int i = 0; i < _queue.Count; i++)
            {
                // A tile that has already been interrupted goes first among equals, so the queue
                // drains rather than churning.
                if (next != null && Ranking(_queue[i]) >= Ranking(next)) continue;
                next = _queue[i];
                index = i;
            }

            if (next == null) return;
            _queue.RemoveAt(index);
            if (next.Served != null)
            {
                _served.Remove(next.Served);
                next.Served.Taken = true;
            }
            _running = next;
            next.Ready.Set();
        }
    }

    /// <summary>
    /// Queue order: distance, less a margin for each time the work was already dropped. Lower runs first.
    /// </summary>
    private static long Ranking(Waiter waiter) =>
        waiter.Priority - (long)waiter.Preemptions * PreemptionMarginBlocks;

    /// <summary>
    /// Releases every queued waiter, so no thread waits on a world that is going away; served work not yet run fails
    /// (<see cref="ObjectDisposedException"/>).
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            foreach (Waiter waiter in _queue) waiter.Ready.Set();
            _queue.Clear();
            _served.Clear();
            Monitor.PulseAll(_lock);
        }
    }
}
