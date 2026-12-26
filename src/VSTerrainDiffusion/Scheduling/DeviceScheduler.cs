using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace VSTerrainDiffusion.Scheduling;

/// <summary>
/// Owns the device: one thread that alone runs the models, keeps the product lines' stores, and decides whose work
/// is done next. Every other thread talks to it through queues that each have one writer, so nothing it owns is ever
/// locked, and nothing any other thread does - holding any lock, sleeping, never reading its notices - can stop it.
///
/// <para><b>A step</b> of the device thread:</para>
/// <list type="number">
/// <item>Takes in new consumers and handles, then every handle's submissions, which the lines sort into products
/// already made (delivered at once), being made (the requester joins), and new.</item>
/// <item>Takes in what finishing workers and input makers have sent back, and runs control jobs.</item>
/// <item>Plans a round: <see cref="DeficitRoundRobin"/> over the consumers, charged by device cost, a quantum each.</item>
/// <item>Has each line make its part of the round, in batches across all consumers.</item>
/// </list>
/// <para>It sleeps on its own <see cref="Parker"/> when a step serves nothing, and every submission, notice and job
/// wakes it; so does the passing of <see cref="IdleLookMilliseconds"/>.</para>
///
/// <para><b>What it never does:</b> wait for another thread, take a lock another thread may hold, or run code that is
/// not Terrain Diffusion's. A product that needs inputs made elsewhere stays out of the round until they have arrived
/// (<see cref="ProductLine{TResult}.InputsReady"/>), so a slow input delays only its own product.</para>
///
/// <para><b>Stopping</b> (<see cref="Dispose"/>): new submissions are refused, everything already submitted is taken
/// in, the lines' workers deliver what they hold, and every product still pending fails with
/// <see cref="ObjectDisposedException"/>, so no thread is left waiting.</para>
/// </summary>
internal sealed class DeviceScheduler : IDisposable
{
    /// <summary>Most submissions taken from one handle per step, so one flooding thread cannot hold up a step.</summary>
    private const int SubmissionsPerHandlePerStep = 4096;

    /// <summary>
    /// The longest the device thread sleeps with nothing to do before taking a step anyway, so the lines can look
    /// at what has been waiting a long time on work made elsewhere (a river drawing stuck in another mod's code) even
    /// when nothing else happens. A step with nothing to do costs microseconds.
    /// </summary>
    private const int IdleLookMilliseconds = 5000;

    /// <summary>Steps between looks for handles whose threads have ended.</summary>
    private const int StepsBetweenHandlePrunes = 1024;

    private const int Running = 0, Closing = 1, Stopped = 2;

    /// <summary>The product lines, fixed at construction.</summary>
    private readonly ProductLine[] _lines;

    /// <summary>The device time each consumer may use per round per unit of weight, read every round.</summary>
    private readonly Func<double> _quantum;

    /// <summary>Called on the device thread if its loop dies of an exception, before everything pending is failed.</summary>
    private readonly Action<Exception> _faulted;

    /// <summary>New consumers, from any thread.</summary>
    private readonly MpscQueue<TileConsumer> _newConsumers = new();

    /// <summary>New handles, from their own threads.</summary>
    private readonly MpscQueue<ConsumerHandle> _newHandles = new();

    /// <summary>Control jobs, from any Terrain Diffusion thread.</summary>
    private readonly MpscQueue<ControlJob> _controlJobs = new();

    /// <summary>What the device thread sleeps on.</summary>
    private readonly Parker _parker = new();

    /// <summary>The device thread.</summary>
    private readonly Thread _thread;

    /// <summary>The consumers, in round-robin order. Device thread only.</summary>
    private readonly List<TileConsumer> _consumers = new();

    /// <summary>The consumers as last published, for anyone to read.</summary>
    private TileConsumer[] _consumerSnapshot = Array.Empty<TileConsumer>();

    /// <summary><see cref="Running"/>, <see cref="Closing"/> or <see cref="Stopped"/>.</summary>
    private int _state;

    /// <summary>Submissions between their check of <see cref="_state"/> and their enqueue.</summary>
    private int _submitting;

    /// <summary>Rounds run.</summary>
    private long _rounds;

    /// <summary>Which consumer goes first next round. Device thread only.</summary>
    private int _roundStart;

    /// <summary>Steps taken. Device thread only.</summary>
    private long _steps;

    /// <summary>A scheduler over <paramref name="lines"/>; call <see cref="Start"/> to run it.</summary>
    /// <param name="name">For the device thread's name and messages.</param>
    /// <param name="lines">What the device makes; each line belongs to this scheduler alone.</param>
    /// <param name="quantum">
    /// The device time each consumer may use per round per unit of weight, in the lines' cost units: typically a few
    /// tiles' worth. Read every round, so it may follow the lines' measurements.
    /// </param>
    /// <param name="faulted">Told if the device thread dies of an exception (a bug); may be null.</param>
    public DeviceScheduler(string name, IEnumerable<ProductLine> lines, Func<double> quantum, Action<Exception> faulted = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        _lines = lines.ToArray();
        _quantum = quantum ?? throw new ArgumentNullException(nameof(quantum));
        _faulted = faulted;

        foreach (ProductLine line in _lines)
        {
            if (line.Scheduler != null) throw new ArgumentException($"The {line.Name} line already has a scheduler.");
            line.Scheduler = this;
        }

        _thread = new Thread(Loop) { IsBackground = true, Name = name + " device" };
    }

    /// <summary>The scheduler's name.</summary>
    public string Name { get; }

    /// <summary>Whether the calling thread is the device thread.</summary>
    public bool IsDeviceThread => Thread.CurrentThread == _thread;

    /// <summary>Rounds run so far.</summary>
    public long Rounds => Interlocked.Read(ref _rounds);

    /// <summary>The registered consumers, as of the device thread's last step; any thread.</summary>
    public IReadOnlyList<TileConsumer> Consumers => Volatile.Read(ref _consumerSnapshot);

    /// <summary>Whether the scheduler has stopped taking requests.</summary>
    public bool IsStopping => Volatile.Read(ref _state) != Running;

    /// <summary>Starts the device thread.</summary>
    public void Start() => _thread.Start();

    /// <summary>
    /// Registers a consumer of <paramref name="line"/>'s products. Any thread; it takes part from the device thread's
    /// next step, and its handles may be used at once (their requests wait for it).
    /// </summary>
    /// <param name="name">For status and logs.</param>
    /// <param name="line">What it asks for; one of this scheduler's lines.</param>
    /// <param name="order">How its requests are ordered among themselves.</param>
    /// <param name="weight">Its share relative to other consumers'.</param>
    public TileConsumer<TResult> AddConsumer<TResult>(string name, ProductLine<TResult> line,
                                                      ConsumerOrder order = ConsumerOrder.Arrival, double weight = 1)
    {
        TileConsumer<TResult> consumer = NewConsumer(name, line, order, weight);
        Add(consumer);
        return consumer;
    }

    /// <summary>
    /// Makes a consumer of <paramref name="line"/>'s products without registering it, for a caller that settles
    /// which of several candidates to keep first: register only the one kept (<see cref="Add"/>), before or after its
    /// handles are first used. Any thread.
    /// </summary>
    /// <inheritdoc cref="AddConsumer{TResult}"/>
    public TileConsumer<TResult> NewConsumer<TResult>(string name, ProductLine<TResult> line,
                                                      ConsumerOrder order = ConsumerOrder.Arrival, double weight = 1)
    {
        if (line.Scheduler != this) throw new ArgumentException($"The {line.Name} line is not this scheduler's.", nameof(line));
        return new TileConsumer<TResult>(name, line, order, weight);
    }

    /// <summary>
    /// Registers a consumer made by <see cref="NewConsumer{TResult}"/>. Once only. Any thread; it takes part from the
    /// device thread's next step.
    /// </summary>
    public void Add(TileConsumer consumer)
    {
        _newConsumers.Enqueue(consumer);
        Wake();
    }

    /// <summary>Wakes the device thread. Any thread; never blocks.</summary>
    public void Wake() => _parker.Unpark();

    /// <summary>
    /// Runs <paramref name="work"/> on the device thread between rounds, without waiting. Terrain Diffusion's own
    /// code only.
    /// </summary>
    /// <returns>The job, to check on.</returns>
    public ControlJob Post(Action work) => Enqueue(new ControlJob(work, waited: false));

    /// <summary>
    /// Runs <paramref name="work"/> on the device thread between rounds and waits for it; runs it at once on the
    /// device thread itself. Terrain Diffusion's own code only.
    /// </summary>
    /// <exception cref="InvalidOperationException">It threw (wrapped).</exception>
    /// <exception cref="ObjectDisposedException">The scheduler stopped before it ran.</exception>
    public void Run(Action work)
    {
        if (IsDeviceThread)
        {
            work();
            return;
        }
        Enqueue(new ControlJob(work, waited: true)).Wait();
    }

    /// <summary>Stops the scheduler (see the class remarks) and waits for the device thread to end.</summary>
    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _state, Closing, Running) != Running) return;
        Wake();
        if (_thread.IsAlive && !IsDeviceThread) _thread.Join();
    }

    // ---------------------------------------------------------------- for handles

    /// <summary>Hands a new handle to the device thread. Its own thread, once; never blocks.</summary>
    internal void Register(ConsumerHandle handle)
    {
        _newHandles.Enqueue(handle);
        Wake();
    }

    /// <summary>
    /// Begins a submission: false once the scheduler is stopping. Paired with <see cref="EndSubmit"/>, so that while
    /// stopping the device thread can wait out submissions already past the check and take them in; a submission
    /// never waits for anything between the two.
    /// </summary>
    internal bool TryBeginSubmit()
    {
        Interlocked.Increment(ref _submitting);
        if (Volatile.Read(ref _state) == Running) return true;

        Interlocked.Decrement(ref _submitting);
        return false;
    }

    /// <summary>Ends a submission begun with <see cref="TryBeginSubmit"/>.</summary>
    internal void EndSubmit() => Interlocked.Decrement(ref _submitting);

    // ---------------------------------------------------------------- the device thread

    /// <summary>The device thread's life.</summary>
    private void Loop()
    {
        SchedulerThreads.MarkProducer("device thread");
        Exception fault = null;
        try
        {
            while (Volatile.Read(ref _state) == Running)
            {
                if (!Step()) _parker.Park(IdleLookMilliseconds);
            }
        }
        catch (Exception e)
        {
            fault = e;
            Volatile.Write(ref _state, Closing);
            _faulted?.Invoke(e);
        }
        finally
        {
            Shutdown(fault);
        }
    }

    /// <summary>One step (see the class remarks).</summary>
    /// <returns>Whether it served anything, so another step should follow before sleeping.</returns>
    private bool Step()
    {
        _steps++;
        TakeInConsumers();
        TakeInHandles();
        TakeInSubmissions();
        foreach (ProductLine line in _lines) line.DrainNotices();
        bool ranJobs = RunControlJobs();
        if (_steps % StepsBetweenHandlePrunes == 0) PruneEndedHandles();

        double quantum = _quantum();
        if (!(quantum > 0) || double.IsInfinity(quantum))
        {
            throw new InvalidOperationException($"The {Name} scheduler's quantum must be positive and finite, not {quantum}.");
        }

        int served = DeficitRoundRobin.RunRound(_consumers, quantum, _roundStart++);
        if (served == 0) return ranJobs;

        foreach (ProductLine line in _lines)
        {
            if (line.HasPlan) line.RunRound();
        }
        Interlocked.Increment(ref _rounds);
        return true;
    }

    /// <summary>Adds newly registered consumers to the round-robin order and republishes the list.</summary>
    private void TakeInConsumers()
    {
        bool added = false;
        while (_newConsumers.TryDequeue(out TileConsumer consumer))
        {
            _consumers.Add(consumer);
            added = true;
        }
        if (added) Volatile.Write(ref _consumerSnapshot, _consumers.ToArray());
    }

    /// <summary>Gives each new handle to its consumer.</summary>
    private void TakeInHandles()
    {
        while (_newHandles.TryDequeue(out ConsumerHandle handle))
        {
            // A handle's consumer was enqueued before it, but may not be reachable yet (its producer has not linked
            // it): the handle joins the consumer's list regardless and is served once the consumer joins the order.
            handle.Consumer.Handles.Add(handle);
        }
    }

    /// <summary>Takes requests off every handle's submission ring and gives them to the consumer's line.</summary>
    private void TakeInSubmissions()
    {
        foreach (TileConsumer consumer in _consumers)
        {
            foreach (ConsumerHandle handle in consumer.Handles)
            {
                for (int n = 0; n < SubmissionsPerHandlePerStep && handle.TryTakeSubmission(out TileRequest request); n++)
                {
                    consumer.Line.Accept(request, handle, consumer);
                }

                // More left: make sure the next step comes, even if nothing else wakes it.
                if (handle.HasSubmissions) Wake();
            }
        }
    }

    /// <summary>Runs every control job posted so far.</summary>
    /// <returns>Whether any ran.</returns>
    private bool RunControlJobs()
    {
        bool ran = false;
        while (_controlJobs.TryDequeue(out ControlJob job))
        {
            job.Run();
            ran = true;
        }
        return ran;
    }

    /// <summary>Forgets handles whose threads have ended and left nothing on their rings.</summary>
    private void PruneEndedHandles()
    {
        foreach (TileConsumer consumer in _consumers)
        {
            consumer.Handles.RemoveAll(handle => handle.IsEnded && !handle.HasSubmissions);
        }
    }

    /// <summary>
    /// Queues a control job, or fails it at once if the scheduler is stopping. Uses the submission handshake, so a
    /// job is either refused here or queued before the device thread's last drain: none is left unrun and unfailed.
    /// </summary>
    private ControlJob Enqueue(ControlJob job)
    {
        if (!TryBeginSubmit())
        {
            job.Fail(new ObjectDisposedException(Name, "The terrain scheduler has stopped."));
            return job;
        }
        try
        {
            _controlJobs.Enqueue(job);
        }
        finally
        {
            EndSubmit();
        }
        Wake();
        return job;
    }

    /// <summary>
    /// Ends the device thread's life: takes in what was already submitted, stops the lines' workers, and fails
    /// everything still pending, so no thread is left waiting.
    /// </summary>
    private void Shutdown(Exception fault)
    {
        // Submissions past their check finish without waiting for anything, so this ends at once.
        var spin = new SpinWait();
        while (Volatile.Read(ref _submitting) != 0) spin.SpinOnce();

        Exception reason = fault == null
            ? new ObjectDisposedException(Name, "The terrain scheduler has stopped.")
            : new InvalidOperationException($"The {Name} device thread failed: {fault.Message}", fault);

        try
        {
            TakeInConsumers();
            TakeInHandles();
            TakeInSubmissions();
            foreach (ProductLine line in _lines) line.Stop();
            foreach (ProductLine line in _lines) line.FailAll(reason);
        }
        finally
        {
            Volatile.Write(ref _state, Stopped);

            while (_controlJobs.TryDequeue(out ControlJob job)) job.Fail(reason);
            foreach (TileConsumer consumer in _consumers)
            {
                consumer.ClearWaiting();
                consumer.Release();
            }
        }
    }
}
