using System;
using System.Collections.Generic;
using System.Threading;

namespace VSTerrainDiffusion.Scheduling;

/// <summary>
/// A connection to the scheduler on behalf of a <see cref="TileConsumer"/>: where requests come from, and how their
/// submitter is told a product is in its slot. Two kinds: a thread's own (<see cref="ConsumerHandle{TResult}"/>), for
/// callers that wait, and a consumer's request handle (<see cref="RequestHandle{TResult}"/>), for callers on any thread
/// that must not.
///
/// <para><b>Nothing to hold on to.</b> A notice only says a slot is filled: no code of the consumer runs on Terrain
/// Diffusion's threads, and the notice itself never waits for anyone.</para>
/// </summary>
internal abstract class ConsumerHandle
{
    /// <summary>A handle for <paramref name="consumer"/>.</summary>
    protected ConsumerHandle(TileConsumer consumer) => Consumer = consumer;

    /// <summary>Whom the requests are counted against.</summary>
    public TileConsumer Consumer { get; }

    /// <summary>Takes the next request submitted, if any. The device thread only.</summary>
    internal abstract bool TryTakeSubmission(out TileRequest request);

    /// <summary>Whether requests are waiting to be taken. The device thread only.</summary>
    internal abstract bool HasSubmissions { get; }

    /// <summary>Whether nothing will be submitted any more, so the handle can be forgotten once drained. Any thread.</summary>
    internal abstract bool IsEnded { get; }

    /// <summary>
    /// Tells the submitter that <paramref name="slot"/> now holds its product or error. Any Terrain Diffusion thread,
    /// after writing the slot; never blocks.
    /// </summary>
    internal abstract void Notify(ResultSlot slot);
}

/// <summary>
/// One thread's connection to the scheduler, on behalf of a <see cref="TileConsumer"/>: io_uring's submission and
/// completion queues, per thread.
///
/// <list type="bullet">
/// <item><b>Submission ring</b> (<see cref="SpscQueue{T}"/>): written only by the owning thread, read only by the
/// device thread.</item>
/// <item><b>Result buffer</b> (<see cref="ResultBuffer{TResult}"/>): the owning thread rents a slot per request;
/// Terrain Diffusion writes the product into it.</item>
/// <item><b>Completion queue</b> (<see cref="MpscQueue{T}"/>): Terrain Diffusion posts the slot's index once the
/// product is in it, then wakes the owner (<see cref="Parker"/>).</item>
/// </list>
///
/// <para><b>Nothing to hold on to.</b> A notice is an index and a wake: no code of the consumer runs on Terrain
/// Diffusion's threads, and no code of Terrain Diffusion runs on the consumer's except these queue operations, which
/// never wait for anyone. A consumer thread that stops reading its notices, or blocks forever holding any lock it
/// likes, delays only itself.</para>
///
/// <para><b>One thread.</b> A handle belongs to the thread that made it (<see cref="TileConsumer{TResult}.ForCurrentThread"/>);
/// using it from another thread throws, so the single-producer and single-consumer guarantees cannot be broken
/// quietly.</para>
/// </summary>
/// <summary>A handle for a consumer of products of type <typeparamref name="TResult"/>.</summary>
/// <typeparam name="TResult">The product type.</typeparam>
internal sealed class ConsumerHandle<TResult> : ConsumerHandle
{
    /// <summary>The owning thread's managed id.</summary>
    private readonly int _ownerId;

    /// <summary>Where the products come from; read directly for products already made.</summary>
    private readonly ProductLine<TResult> _line;

    /// <summary>Requests, from the owner to the device thread.</summary>
    private readonly SpscQueue<TileRequest> _submissions = new();

    /// <summary>Indices of filled slots, from Terrain Diffusion to the owner.</summary>
    private readonly MpscQueue<int> _completions = new();

    /// <summary>What the owner sleeps on while it waits for a notice.</summary>
    private readonly Parker _parker = new();

    /// <summary>The owner's result slots.</summary>
    private readonly ResultBuffer<TResult> _buffer = new();

    /// <summary>
    /// Notices taken off the queue by <see cref="Get"/> while it waited for its own, kept in order for
    /// <see cref="TryTakeCompleted"/>.
    /// </summary>
    private readonly Queue<int> _stashed = new();

    /// <summary>A handle for the current thread. Made by its consumer, which registers it.</summary>
    internal ConsumerHandle(TileConsumer consumer, ProductLine<TResult> line) : base(consumer)
    {
        _line = line;
        Owner = Thread.CurrentThread;
        _ownerId = Environment.CurrentManagedThreadId;
    }

    /// <summary>The thread that owns the handle; the device thread forgets the handle once it has ended.</summary>
    internal Thread Owner { get; }

    /// <inheritdoc/>
    internal override bool TryTakeSubmission(out TileRequest request) => _submissions.TryDequeue(out request);

    /// <inheritdoc/>
    internal override bool HasSubmissions => !_submissions.IsEmpty;

    /// <inheritdoc/>
    internal override bool IsEnded => !Owner.IsAlive;

    /// <summary>Posts the filled slot's index and wakes the owner.</summary>
    internal override void Notify(ResultSlot slot)
    {
        _completions.Enqueue(slot.Index);
        _parker.Unpark();
    }

    /// <summary>Throws unless called on the owning thread.</summary>
    /// <exception cref="InvalidOperationException">Called from another thread.</exception>
    private void CheckOwner()
    {
        if (Environment.CurrentManagedThreadId != _ownerId)
        {
            throw new InvalidOperationException(
                $"A {Consumer.Name} handle was used from a thread other than its own; " +
                "each thread gets its own handle from TileConsumer.ForCurrentThread().");
        }
    }

    /// <summary>Requests submitted and not yet released.</summary>
    public int Outstanding => _buffer.InUse;

    /// <summary>
    /// Asks for the product at <paramref name="key"/> without waiting. Its slot's index comes back from
    /// <see cref="TryTakeCompleted"/> once the product is in it. Owner only.
    /// </summary>
    /// <param name="key">What to make.</param>
    /// <param name="urgency">Smaller is sooner, among this consumer's requests (see <see cref="ConsumerOrder"/>).</param>
    /// <returns>The index of the slot the product will be in.</returns>
    /// <exception cref="ObjectDisposedException">The scheduler has stopped.</exception>
    public int Submit(long key, long urgency = 0)
    {
        CheckOwner();
        DeviceScheduler scheduler = Consumer.Scheduler;
        ResultSlot<TResult> slot = _buffer.Rent();

        if (!scheduler.TryBeginSubmit())
        {
            _buffer.Return(slot.Index);
            throw new ObjectDisposedException(scheduler.Name, "The terrain scheduler has stopped.");
        }
        try
        {
            _submissions.Enqueue(new TileRequest(key, urgency, slot));
        }
        finally
        {
            scheduler.EndSubmit();
        }
        scheduler.Wake();
        return slot.Index;
    }

    /// <summary>
    /// Takes the index of a slot whose product has arrived, if any has: the slot's result (or error) is then in
    /// <see cref="Slot"/>, and the slot is the caller's until <see cref="Release"/>. Owner only; never blocks.
    /// </summary>
    /// <param name="index">The slot's index.</param>
    /// <returns>Whether one had arrived.</returns>
    public bool TryTakeCompleted(out int index)
    {
        CheckOwner();
        if (_stashed.Count > 0)
        {
            index = _stashed.Dequeue();
            return true;
        }
        return _completions.TryDequeue(out index);
    }

    /// <summary>Sleeps until a notice arrives, or returns at once if one has. May return early. Owner only.</summary>
    public void WaitForCompletion()
    {
        CheckOwner();
        _line.CheckMayWait();
        if (_stashed.Count == 0 && _completions.IsEmpty) _parker.Park();
    }

    /// <summary>The slot at <paramref name="index"/>. Owner only.</summary>
    public ResultSlot<TResult> Slot(int index)
    {
        CheckOwner();
        return _buffer[index];
    }

    /// <summary>Gives the slot at <paramref name="index"/> back, once its notice has been taken. Owner only.</summary>
    public void Release(int index)
    {
        CheckOwner();
        _buffer.Return(index);
    }

    /// <summary>
    /// The product at <paramref name="key"/>, waiting for it if it has not been made: the synchronous form for game
    /// calls that must return a value. Returns at once for a product already published. While it waits, the thread
    /// sleeps on its own signal and holds nothing of Terrain Diffusion's. Owner only.
    /// </summary>
    /// <param name="key">What to make.</param>
    /// <param name="urgency">Smaller is sooner, among this consumer's requests.</param>
    /// <returns>The product.</returns>
    /// <exception cref="ProductFailedException">It could not be made.</exception>
    /// <exception cref="ObjectDisposedException">The scheduler has stopped.</exception>
    /// <exception cref="InvalidOperationException">
    /// Called on a thread that may not wait for the line's products (<see cref="ProductLine.CheckMayWait"/>).
    /// </exception>
    public TResult Get(long key, long urgency = 0)
    {
        CheckOwner();
        if (_line.TryGetPublished(key, out TResult published)) return published;
        _line.CheckMayWait();

        int mine = Submit(key, urgency);
        while (true)
        {
            while (_completions.TryDequeue(out int done))
            {
                if (done == mine) return Take(mine, key);
                _stashed.Enqueue(done);
            }
            _parker.Park();
        }
    }

    /// <summary>
    /// The products at <paramref name="keys"/>, waiting for those not made yet: every one is asked for before any is
    /// waited for, so they are made in the same rounds. Returns at once when all are published. Owner only.
    /// </summary>
    /// <param name="keys">What to make.</param>
    /// <param name="urgency">Smaller is sooner, among this consumer's requests.</param>
    /// <returns>The products, in the order of <paramref name="keys"/>.</returns>
    /// <exception cref="ProductFailedException">One could not be made (the first failure found).</exception>
    /// <exception cref="ObjectDisposedException">The scheduler has stopped.</exception>
    /// <exception cref="InvalidOperationException">
    /// Called on a thread that may not wait for the line's products (<see cref="ProductLine.CheckMayWait"/>).
    /// </exception>
    public TResult[] GetAll(IReadOnlyList<long> keys, long urgency = 0) => GetAll(keys, urgency, null);

    /// <summary>
    /// <see cref="GetAll(IReadOnlyList{long}, long)"/> with an urgency for each key: for a consumer ordered by urgency,
    /// each product takes its own place among the consumer's requests.
    /// </summary>
    /// <param name="keys">What to make.</param>
    /// <param name="urgencies">Each key's urgency, in the same order: smaller is sooner.</param>
    /// <returns>The products, in the order of <paramref name="keys"/>.</returns>
    /// <exception cref="ArgumentException">The two lists differ in length.</exception>
    /// <exception cref="ProductFailedException">One could not be made (the first failure found).</exception>
    /// <exception cref="ObjectDisposedException">The scheduler has stopped.</exception>
    /// <exception cref="InvalidOperationException">
    /// Called on a thread that may not wait for the line's products (<see cref="ProductLine.CheckMayWait"/>).
    /// </exception>
    public TResult[] GetAll(IReadOnlyList<long> keys, IReadOnlyList<long> urgencies)
    {
        if (urgencies.Count != keys.Count) throw new ArgumentException("One urgency per key.", nameof(urgencies));
        return GetAll(keys, 0, urgencies);
    }

    /// <summary>The work of both <c>GetAll</c> forms: each key at its own urgency when given, else at one.</summary>
    private TResult[] GetAll(IReadOnlyList<long> keys, long urgency, IReadOnlyList<long> urgencies)
    {
        CheckOwner();
        var results = new TResult[keys.Count];

        // Slot index -> position in keys, for those not published.
        Dictionary<int, int> waiting = null;
        for (int i = 0; i < keys.Count; i++)
        {
            if (_line.TryGetPublished(keys[i], out results[i])) continue;
            if (waiting == null)
            {
                _line.CheckMayWait();
                waiting = new Dictionary<int, int>();
            }
            waiting[Submit(keys[i], urgencies?[i] ?? urgency)] = i;
        }
        if (waiting == null) return results;

        Exception failure = null;
        while (waiting.Count > 0)
        {
            while (waiting.Count > 0 && _completions.TryDequeue(out int done))
            {
                if (!waiting.Remove(done, out int position))
                {
                    _stashed.Enqueue(done);
                    continue;
                }
                try
                {
                    results[position] = Take(done, keys[position]);
                }
                catch (Exception e)
                {
                    // Taken on: every slot is emptied before the failure is passed on.
                    failure ??= e;
                }
            }
            if (waiting.Count > 0) _parker.Park();
        }
        if (failure != null) throw failure;
        return results;
    }

    /// <summary>Empties the slot at <paramref name="index"/> back into the buffer and returns its product.</summary>
    private TResult Take(int index, long key)
    {
        ResultSlot<TResult> slot = _buffer[index];
        TResult result = slot.Result;
        Exception error = slot.Error;
        _buffer.Return(index);

        if (error is ObjectDisposedException) throw new ObjectDisposedException(Consumer.Scheduler.Name, error.Message);
        if (error != null) throw new ProductFailedException(Consumer.Name, key, error);
        return result;
    }
}
