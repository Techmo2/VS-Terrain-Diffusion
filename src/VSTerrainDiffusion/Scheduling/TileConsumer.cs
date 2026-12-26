using System;
using System.Collections.Generic;
using System.Threading;

namespace VSTerrainDiffusion.Scheduling;

/// <summary>How a consumer's waiting requests are ordered among themselves.</summary>
internal enum ConsumerOrder
{
    /// <summary>First come, first served.</summary>
    Arrival,

    /// <summary>Smallest <see cref="TileRequest.Urgency"/> first, arrival order among equals.</summary>
    Urgency,
}

/// <summary>
/// The unit of fairness: one kind of work that wants products (world generation, a mod's terrain sampler, the
/// terrain API...), with any number of threads submitting on its behalf, each through a <see cref="ConsumerHandle"/>
/// of its own.
///
/// <para><b>Fair shares.</b> Each round the device thread gives every consumer with work a quantum of device time
/// (times its <see cref="Weight"/>) and serves its requests in its own <see cref="Order"/> while they fit
/// (<see cref="DeficitRoundRobin"/>). A consumer with nothing waiting is skipped and banks nothing, so its share goes
/// to the others; however many requests one consumer makes, the others still get their quantum every round.</para>
///
/// <para><b>Ownership.</b> The name, order and weight are fixed. Everything else here - the queue of waiting
/// requests, the deficit, the list of handles - is the device thread's alone; the statistics are written by the
/// device thread and may be read by anyone.</para>
/// </summary>
internal abstract class TileConsumer : DeficitRoundRobin.IQueue
{
    /// <summary>Waiting products, most pressing first; may hold stale entries, skipped when they reach the top.</summary>
    private readonly PriorityQueue<PendingProduct, (long Urgency, long Arrival)> _waiting = new();

    /// <summary>Arrival counter for <see cref="_waiting"/>'s tie-break.</summary>
    private long _arrivals;

    /// <summary>A consumer of products from <paramref name="line"/>.</summary>
    protected TileConsumer(string name, ProductLine line, ConsumerOrder order, double weight)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(weight);
        Name = name;
        Line = line;
        Order = order;
        Weight = weight;
    }

    /// <summary>The consumer's name, for status and logs.</summary>
    public string Name { get; }

    /// <summary>How its waiting requests are ordered.</summary>
    public ConsumerOrder Order { get; }

    /// <summary>Its share relative to other consumers': 2 gets twice the device time of 1 when both have work.</summary>
    public double Weight { get; }

    /// <summary>The scheduler it is registered with.</summary>
    public DeviceScheduler Scheduler => Line.Scheduler;

    /// <summary>What it asks for.</summary>
    internal ProductLine Line { get; }

    /// <summary>What it has been served, and what it is waiting for.</summary>
    public ConsumerStatistics Statistics { get; } = new();

    // ---------------------------------------------------------------- device thread only

    /// <summary>The handles of threads submitting for it. Device thread only.</summary>
    internal List<ConsumerHandle> Handles { get; } = new();

    /// <summary>Device time it may still spend this round (see <see cref="DeficitRoundRobin"/>). Device thread only.</summary>
    public double Deficit { get; set; }

    /// <summary>Queues a product that is ready to make. Device thread only.</summary>
    /// <param name="product">The product.</param>
    /// <param name="urgency">This consumer's urgency for it.</param>
    internal void Enqueue(PendingProduct product, long urgency)
    {
        _waiting.Enqueue(product, (Order == ConsumerOrder.Urgency ? urgency : 0, _arrivals++));
        Statistics.Waiting = _waiting.Count;
    }

    /// <summary>The device cost of the next product, if one is waiting. Device thread only.</summary>
    public bool TryPeekCost(out double cost)
    {
        while (_waiting.TryPeek(out PendingProduct product, out _))
        {
            // Planned for another consumer, or queued twice by this one: already on its way. Withdrawn by this one
            // since: someone else's to pay for.
            if (product.State == ProductState.Ready && AskedFor(product))
            {
                cost = Line.MarginalCost(product);
                return true;
            }
            _waiting.Dequeue();
        }

        Statistics.Waiting = 0;
        cost = 0;
        return false;
    }

    /// <summary>Whether this consumer still asks for <paramref name="product"/>. Device thread only.</summary>
    private bool AskedFor(PendingProduct product)
    {
        foreach ((TileConsumer consumer, long _) in product.Askers)
        {
            if (consumer == this) return true;
        }
        return false;
    }

    /// <summary>Plans the next product into this round, charged to this consumer. Device thread only.</summary>
    public void TakeHead()
    {
        PendingProduct product = _waiting.Dequeue();
        double cost = Line.MarginalCost(product);
        Line.Plan(product);
        Statistics.Charge(cost);
        Statistics.Waiting = _waiting.Count;
    }

    /// <summary>Forgets every waiting product (at shutdown, once they have been failed). Device thread only.</summary>
    internal void ClearWaiting()
    {
        _waiting.Clear();
        Statistics.Waiting = 0;
    }

    /// <summary>Releases what the consumer holds per thread. Called once, by the scheduler, as it stops.</summary>
    internal abstract void Release();
}

/// <summary>A consumer of products of type <typeparamref name="TResult"/>.</summary>
/// <typeparam name="TResult">The product type.</typeparam>
internal sealed class TileConsumer<TResult> : TileConsumer
{
    /// <summary>What it asks for.</summary>
    private readonly ProductLine<TResult> _line;

    /// <summary>Each thread's handle, made and registered on its first use.</summary>
    private readonly ThreadLocal<ConsumerHandle<TResult>> _handles;

    /// <summary>A consumer of <paramref name="line"/>'s products. Made by <see cref="DeviceScheduler.AddConsumer{TResult}"/>.</summary>
    internal TileConsumer(string name, ProductLine<TResult> line, ConsumerOrder order, double weight)
        : base(name, line, order, weight)
    {
        _line = line;
        _handles = new ThreadLocal<ConsumerHandle<TResult>>(() =>
        {
            var handle = new ConsumerHandle<TResult>(this, line);
            Scheduler.Register(handle);
            return handle;
        });
    }

    /// <summary>The consumer's request handle, for callers that must not wait; made on first use.</summary>
    private RequestHandle<TResult> _requests;

    /// <summary>The calling thread's handle, made on first use.</summary>
    public ConsumerHandle<TResult> ForCurrentThread() => _handles.Value;

    /// <summary>
    /// The consumer's request handle (<see cref="RequestHandle{TResult}"/>): requests from any thread, answered as
    /// tasks. Made and registered on first use. Any thread.
    /// </summary>
    public RequestHandle<TResult> Requests
    {
        get
        {
            RequestHandle<TResult> handle = Volatile.Read(ref _requests);
            if (handle != null) return handle;

            var made = new RequestHandle<TResult>(this, _line);
            handle = Interlocked.CompareExchange(ref _requests, made, null) ?? made;
            if (handle == made) Scheduler.Register(made);
            return handle;
        }
    }

    /// <summary>The product at <paramref name="key"/>, waiting for it if need be (see <see cref="ConsumerHandle{TResult}.Get"/>).</summary>
    /// <param name="key">What to make.</param>
    /// <param name="urgency">Smaller is sooner, among this consumer's requests.</param>
    public TResult Get(long key, long urgency = 0) => ForCurrentThread().Get(key, urgency);

    /// <inheritdoc/>
    internal override void Release() => _handles.Dispose();
}

/// <summary>
/// What a consumer has been served and is waiting for: written by the device thread (deliveries also by the finishing
/// workers), read by anyone (status), each figure on its own, so a reader may see one figure a round newer than
/// another.
/// </summary>
internal sealed class ConsumerStatistics
{
    private long _requests;
    private long _delivered;
    private long _withdrawn;
    private long _served;
    private long _costMicro;
    private int _waiting;

    /// <summary>Requests received.</summary>
    public long Requests => Volatile.Read(ref _requests);

    /// <summary>Requests answered: with the product, its failure, or the withdrawal's cancellation.</summary>
    public long Delivered => Interlocked.Read(ref _delivered);

    /// <summary>Requests received and not answered yet: queued, waiting for inputs, being made or being finished.</summary>
    public long InFlight => Math.Max(0, Requests - Delivered);

    /// <summary>Requests withdrawn before they were delivered (<see cref="RequestHandle{TResult}"/> cancellations).</summary>
    public long Withdrawn => Volatile.Read(ref _withdrawn);

    /// <summary>Products planned on its behalf (not counting those it shared with another consumer's request).</summary>
    public long Served => Volatile.Read(ref _served);

    /// <summary>Device cost charged to it, in the product lines' cost units.</summary>
    public double ServedCost => Volatile.Read(ref _costMicro) / 1e6;

    /// <summary>Entries in its queue (stale ones included until they reach the top).</summary>
    public int Waiting
    {
        get => Volatile.Read(ref _waiting);
        internal set => Volatile.Write(ref _waiting, value);
    }

    /// <summary>Counts a request. Device thread only.</summary>
    internal void CountRequest() => Volatile.Write(ref _requests, _requests + 1);

    /// <summary>Counts a request answered. Any Terrain Diffusion thread.</summary>
    internal void CountDelivered() => Interlocked.Increment(ref _delivered);

    /// <summary>Counts a request withdrawn. Device thread only.</summary>
    internal void CountWithdrawn() => Volatile.Write(ref _withdrawn, _withdrawn + 1);

    /// <summary>Counts a product planned for it, costing <paramref name="cost"/>. Device thread only.</summary>
    internal void Charge(double cost)
    {
        Volatile.Write(ref _served, _served + 1);
        Volatile.Write(ref _costMicro, _costMicro + (long)Math.Round(cost * 1e6));
    }
}
