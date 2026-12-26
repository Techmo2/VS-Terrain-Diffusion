using System;
using System.Collections.Generic;
using System.Linq;

namespace VSTerrainDiffusion.Scheduling;

/// <summary>
/// One kind of product the device makes (terrain tiles, draft blocks...), as the device thread sees it: what a
/// product costs, how a round of them is made, and where finished ones are published. The scheduler deals in
/// consumers and fairness; a line deals in its products.
///
/// <para><b>Threads.</b> The device thread calls everything here except <see cref="ProductLine{TResult}.TryGetPublished"/>,
/// which any thread may call and which must never block. A line that finishes products on workers of its own hands
/// them off (<see cref="ProductLine{TResult}.HandOff"/>) and delivers from the worker
/// (<see cref="ProductLine{TResult}.DeliverFromWorker"/>); the device thread never waits for a worker.</para>
///
/// <para><b>Inputs made elsewhere.</b> A product that needs something not made on the device (a river drawing) says so
/// in <see cref="ProductLine{TResult}.InputsReady"/>, arranges for it, and reports its arrival through
/// <see cref="ProductLine{TResult}.InputsArrived"/>; until then it is in no consumer's queue, so the device never
/// waits for it either.</para>
/// </summary>
internal abstract class ProductLine
{
    /// <summary>A line called <paramref name="name"/>.</summary>
    protected ProductLine(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
    }

    /// <summary>The line's name, for status and logs.</summary>
    public string Name { get; }

    /// <summary>The scheduler that runs it; set when it is added to one.</summary>
    public DeviceScheduler Scheduler { get; internal set; }

    /// <summary>
    /// The layer of the work a request to this line waits on (<see cref="SchedulerThreads"/>): only threads above it
    /// may wait for its products. 1 for a line whose products wait on nothing but the device; a line whose products
    /// wait on workers that themselves wait for layer-1 work (tiles, waiting on river drawings that read the draft)
    /// is 2.
    /// </summary>
    public virtual int Layer => SchedulerThreads.Producer;

    /// <summary>
    /// Throws unless the calling thread may wait for this line's products: every wait for one checks it first. A
    /// line may refuse more (a tile asked for from inside the drawing it waits on).
    /// </summary>
    /// <exception cref="InvalidOperationException">It may not.</exception>
    internal virtual void CheckMayWait() => SchedulerThreads.ThrowIfMayNotWaitFor(Layer, $"a product of the {Name} line");

    /// <summary>
    /// The device cost of one product made from nothing, in the line's cost units: the scheduler's quantum is a
    /// number of these. Any thread; may change as the line measures itself.
    /// </summary>
    public abstract double NominalCost { get; }

    /// <summary>
    /// The least a product is charged, however little device work it needs, as a fraction of
    /// <see cref="NominalCost"/>: keeps a round bounded when many requested products are nearly made already.
    /// </summary>
    protected virtual double MinimumCostFraction => 0.01;

    /// <summary>
    /// Changes whenever marginal costs may have: when a product is planned (it may share work with others) and
    /// after a round (work done). Device thread only.
    /// </summary>
    internal long PlanVersion { get; private protected set; }

    /// <summary>Whether a round has been planned and not yet run. Device thread only.</summary>
    internal abstract bool HasPlan { get; }

    /// <summary>
    /// What making <paramref name="product"/> would add to the round planned so far, at least the minimum cost;
    /// cached until <see cref="PlanVersion"/> changes. Device thread only.
    /// </summary>
    internal double MarginalCost(PendingProduct product)
    {
        if (product.CostVersion != PlanVersion)
        {
            product.Cost = Math.Max(NominalCost * MinimumCostFraction, EstimateCost(product));
            product.CostVersion = PlanVersion;
        }
        return product.Cost;
    }

    /// <summary>Takes in one request from <paramref name="handle"/>. Device thread only.</summary>
    internal abstract void Accept(in TileRequest request, ConsumerHandle handle, TileConsumer consumer);

    /// <summary>Adds <paramref name="product"/> to the round. Device thread only.</summary>
    internal abstract void Plan(PendingProduct product);

    /// <summary>Makes the planned round: every product in it is delivered, handed off or failed. Device thread only.</summary>
    internal abstract void RunRound();

    /// <summary>Takes in what workers and input makers have sent back. Device thread only.</summary>
    internal abstract void DrainNotices();

    /// <summary>
    /// Fails every product not yet delivered with <paramref name="error"/>, as the scheduler stops. Device thread
    /// only, after the line's workers have stopped (<see cref="Stop"/>).
    /// </summary>
    internal abstract void FailAll(Exception error);

    /// <summary>Stops the line's own workers, if it has any, once they have delivered what they hold. Device thread only.</summary>
    internal virtual void Stop() { }

    /// <summary>
    /// What making <paramref name="product"/> would add to the round planned so far, in the line's cost units.
    /// Device thread only.
    /// </summary>
    protected abstract double EstimateCost(PendingProduct product);
}

/// <summary>
/// A product line making products of type <typeparamref name="TResult"/>: the request bookkeeping every line shares
/// (one product per key however many ask, delivery, hand-off), around the making itself, which subclasses provide.
/// </summary>
/// <typeparam name="TResult">The product type.</typeparam>
internal abstract class ProductLine<TResult> : ProductLine
{
    /// <summary>Every product asked for and not yet delivered, by key. Device thread only.</summary>
    private readonly Dictionary<long, PendingProduct<TResult>> _pending = new();

    /// <summary>The round being planned. Device thread only.</summary>
    private readonly List<PendingProduct<TResult>> _planned = new();

    /// <summary>Handed-off products their workers have delivered, back to the device thread for their late waiters.</summary>
    private readonly MpscQueue<PendingProduct<TResult>> _delivered = new();

    /// <summary>Detached products still with their workers, failed if the line stops first. Device thread only.</summary>
    private readonly HashSet<PendingProduct<TResult>> _detached = new();

    /// <summary>A line called <paramref name="name"/>.</summary>
    protected ProductLine(string name) : base(name) { }

    /// <summary>Products asked for and not yet delivered. Device thread only.</summary>
    protected int PendingCount => _pending.Count;

    /// <inheritdoc/>
    internal override bool HasPlan => _planned.Count > 0;

    /// <summary>
    /// The product at <paramref name="key"/>, if it has been made and is still held. Any thread; must never block
    /// and never make anything.
    /// </summary>
    public abstract bool TryGetPublished(long key, out TResult result);

    /// <inheritdoc/>
    internal sealed override void Accept(in TileRequest request, ConsumerHandle handle, TileConsumer consumer)
    {
        if (request.IsWithdrawal)
        {
            Withdraw(request, consumer);
            return;
        }
        if (request.Slot.Abandoned) return; // withdrawn before it got here

        consumer.Statistics.CountRequest();
        var waiter = new Waiter(handle, request.Slot);

        if (_pending.TryGetValue(request.Key, out PendingProduct<TResult> product))
        {
            switch (product.State)
            {
                case ProductState.AwaitingInputs:
                    product.Waiters.Add(waiter);
                    product.Askers.Add((consumer, request.Urgency));
                    OnAskedWhileAwaitingInputs(product, consumer, request.Urgency);
                    return;
                case ProductState.Ready:
                    product.Waiters.Add(waiter);
                    product.Askers.Add((consumer, request.Urgency));
                    consumer.Enqueue(product, request.Urgency);
                    return;
                case ProductState.Planned:
                    product.Waiters.Add(waiter);
                    product.Askers.Add((consumer, request.Urgency));
                    return;
                case ProductState.HandedOff:
                    if (TryGetPublished(request.Key, out TResult finished)) Deliver(waiter, finished, null);
                    else product.LateWaiters.Add(waiter);
                    return;
            }
        }

        if (TryGetPublished(request.Key, out TResult made))
        {
            Deliver(waiter, made, null);
            return;
        }

        product = CreateProduct(request.Key);
        product.Waiters.Add(waiter);
        product.Askers.Add((consumer, request.Urgency));
        _pending.Add(request.Key, product);
        if (InputsReady(product))
        {
            product.State = ProductState.Ready;
            consumer.Enqueue(product, request.Urgency);
        }
        else
        {
            product.State = ProductState.AwaitingInputs;
        }
    }

    /// <summary>
    /// Takes back the request into <paramref name="request"/>'s slot: the slot gets an
    /// <see cref="OperationCanceledException"/>, and a product nobody waits for any more, and not being made, is dropped,
    /// letting go of the inputs it claimed. A request already delivered, or with a finishing worker, is left as it is:
    /// its delivery is simply not wanted. Device thread only.
    /// </summary>
    private void Withdraw(in TileRequest request, TileConsumer consumer)
    {
        if (!_pending.TryGetValue(request.Key, out PendingProduct<TResult> product)) return;

        // A handed-off product's waiters are its worker's; only those who asked since are the device thread's.
        List<Waiter> waiters = product.State == ProductState.HandedOff ? product.LateWaiters : product.Waiters;
        ResultSlot slot = request.Slot;
        int index = waiters.FindIndex(waiter => waiter.Slot == slot);
        if (index < 0) return;

        Waiter withdrawn = waiters[index];
        waiters.RemoveAt(index);
        consumer.Statistics.CountWithdrawn();
        if (product.State != ProductState.HandedOff)
        {
            int asker = product.Askers.FindIndex(entry => entry.Consumer == consumer);
            if (asker >= 0) product.Askers.RemoveAt(asker);
        }
        Deliver(withdrawn, default, new OperationCanceledException("The request was withdrawn."));

        // Wanted by nobody now, and not in a round: forgotten, so its queue entries are skipped as stale.
        if (product.State is ProductState.AwaitingInputs or ProductState.Ready &&
            product.Waiters.Count == 0 && product.LateWaiters.Count == 0)
        {
            product.State = ProductState.Delivered;
            Forget(product);
        }
    }

    /// <inheritdoc/>
    internal sealed override void Plan(PendingProduct product)
    {
        var typed = (PendingProduct<TResult>)product;
        typed.State = ProductState.Planned;
        _planned.Add(typed);
        PlanVersion++;
        OnPlanned(typed);
    }

    /// <inheritdoc/>
    internal sealed override void RunRound()
    {
        PendingProduct<TResult>[] round = _planned.ToArray();
        _planned.Clear();
        try
        {
            Execute(round);
        }
        catch (Exception e)
        {
            // Whatever the round did not deliver or hand off fails with it; the next request for it tries again.
            foreach (PendingProduct<TResult> product in round)
            {
                if (product.State == ProductState.Planned) Complete(product, default, e);
            }
            OnRoundFailed(e);
        }
        finally
        {
            PlanVersion++;
        }

        foreach (PendingProduct<TResult> product in round)
        {
            if (product.State == ProductState.Planned)
            {
                Complete(product, default, new InvalidOperationException(
                    $"The {Name} line's round neither delivered nor handed off product {product.Key}."));
            }
        }
    }

    /// <inheritdoc/>
    internal sealed override void DrainNotices()
    {
        while (_delivered.TryDequeue(out PendingProduct<TResult> product))
        {
            _detached.Remove(product);
            OnDelivered(product);
            DeliverAll(product.LateWaiters, product.Result, product.Error);
            product.LateWaiters.Clear();
            product.State = ProductState.Delivered;
            Forget(product);
        }
        DrainInputs();
    }

    /// <inheritdoc/>
    internal sealed override void FailAll(Exception error)
    {
        // The workers have stopped (Stop), so every product is the device thread's again. Those they delivered
        // serve their late waiters with the real result first; a worker clears the waiters it delivered to.
        while (_delivered.TryDequeue(out PendingProduct<TResult> delivered))
        {
            _detached.Remove(delivered);
            DeliverAll(delivered.LateWaiters, delivered.Result, delivered.Error);
            delivered.LateWaiters.Clear();
            delivered.State = ProductState.Delivered;
            Forget(delivered);
        }

        foreach (PendingProduct<TResult> product in _pending.Values.Concat(_detached))
        {
            DeliverAll(product.Waiters, default, error);
            DeliverAll(product.LateWaiters, default, error);
            product.Waiters.Clear();
            product.LateWaiters.Clear();
            product.State = ProductState.Delivered;
            OnForgotten(product);
        }
        _pending.Clear();
        _detached.Clear();
        _planned.Clear();
    }

    // ---------------------------------------------------------------- for subclasses

    /// <summary>A record for a newly asked-for product; subclasses may keep more in it. Device thread only.</summary>
    protected virtual PendingProduct<TResult> CreateProduct(long key) => new(key);

    /// <summary>
    /// Whether <paramref name="product"/> can be made now. If not, the line arranges for its inputs and reports
    /// them with <see cref="InputsArrived"/>. Device thread only.
    /// </summary>
    protected virtual bool InputsReady(PendingProduct<TResult> product) => true;

    /// <summary>
    /// Called when another consumer asks for a product still waiting for its inputs, after it joined
    /// <see cref="PendingProduct.Askers"/>: a line whose inputs are made in shares per consumer (river drawings) queues
    /// them for this consumer too. Device thread only.
    /// </summary>
    protected virtual void OnAskedWhileAwaitingInputs(PendingProduct<TResult> product, TileConsumer consumer, long urgency) { }

    /// <summary>Called as a product joins the round, for lines that plan their work as they go. Device thread only.</summary>
    protected virtual void OnPlanned(PendingProduct<TResult> product) { }

    /// <summary>
    /// Makes <paramref name="round"/>: each product must be delivered (<see cref="Complete"/>) or handed off
    /// (<see cref="HandOff"/>) before it returns. Throwing fails whatever is neither. Device thread only.
    /// </summary>
    protected abstract void Execute(IReadOnlyList<PendingProduct<TResult>> round);

    /// <summary>Called after a round failed, its products failed with it. Device thread only.</summary>
    protected virtual void OnRoundFailed(Exception error) { }

    /// <summary>Takes in inputs made elsewhere, calling <see cref="InputsArrived"/> for each product now ready. Device thread only.</summary>
    protected virtual void DrainInputs() { }

    /// <summary>
    /// Called for a handed-off product once its worker has delivered it, before anyone who asked since is served:
    /// where a line whose device thread owns its published products publishes it. Device thread only.
    /// </summary>
    protected virtual void OnDelivered(PendingProduct<TResult> product) { }

    /// <summary>
    /// Called once for every product as its line forgets it - delivered or failed; a detached one when its worker has
    /// delivered it - so a line can let go of what it held for it (claimed inputs). Device thread only.
    /// </summary>
    protected virtual void OnForgotten(PendingProduct<TResult> product) { }

    /// <summary>The product being waited for at <paramref name="key"/>, if any. Device thread only.</summary>
    protected bool TryGetPending(long key, out PendingProduct<TResult> product) => _pending.TryGetValue(key, out product);

    /// <summary>Queues a product whose inputs have arrived with every consumer that asked for it. Device thread only.</summary>
    protected void InputsArrived(PendingProduct<TResult> product)
    {
        if (product.State != ProductState.AwaitingInputs) return;

        product.State = ProductState.Ready;
        foreach ((TileConsumer consumer, long urgency) in product.Askers) consumer.Enqueue(product, urgency);
    }

    /// <summary>
    /// Takes a planned product back out of the round it is in, because an input it needs turned out to be missing
    /// when the round came to make it (one dropped from a cache since it was found ready). It waits for inputs
    /// again, and the line reports them with <see cref="InputsArrived"/>, which queues it with every consumer that
    /// asked. Device thread only, from <see cref="Execute"/>.
    /// </summary>
    protected static void Defer(PendingProduct<TResult> product)
    {
        if (product.State != ProductState.Planned)
        {
            throw new InvalidOperationException($"Only a planned product can be deferred, not one {product.State}.");
        }
        product.State = ProductState.AwaitingInputs;
    }

    /// <summary>
    /// Forgets a handed-off product without delivering it, so the next request for its key starts a new one: for
    /// products made from state that has since changed (the world's height mapping). Its worker still delivers it to
    /// those already waiting, and those who asked since its hand-off. Device thread only.
    /// </summary>
    protected void Detach(PendingProduct<TResult> product)
    {
        if (product.State != ProductState.HandedOff)
        {
            throw new InvalidOperationException($"Only a handed-off product can be detached, not one {product.State}.");
        }
        if (_pending.TryGetValue(product.Key, out PendingProduct<TResult> current) && current == product)
        {
            _pending.Remove(product.Key);
            _detached.Add(product);
        }
    }

    /// <summary>Every product asked for and not yet delivered. Device thread only; do not change the collection.</summary>
    protected IEnumerable<PendingProduct<TResult>> Pending => _pending.Values;

    /// <summary>Delivers <paramref name="product"/> to everyone waiting and forgets it. Device thread only.</summary>
    /// <param name="product">The product.</param>
    /// <param name="result">What was made; default with an error.</param>
    /// <param name="error">Why it could not be made; null on success.</param>
    protected void Complete(PendingProduct<TResult> product, TResult result, Exception error)
    {
        product.Result = result;
        product.Error = error;
        DeliverAll(product.Waiters, result, error);
        DeliverAll(product.LateWaiters, result, error);
        product.Waiters.Clear();
        product.LateWaiters.Clear();
        product.State = ProductState.Delivered;
        Forget(product);
    }

    /// <summary>
    /// Gives <paramref name="product"/>'s waiters to a finishing worker, which must then call
    /// <see cref="DeliverFromWorker"/> exactly once. Device thread only.
    /// </summary>
    protected static void HandOff(PendingProduct<TResult> product) => product.State = ProductState.HandedOff;

    /// <summary>
    /// Delivers a handed-off product to its waiters and returns it to the device thread for anyone who asked since.
    /// The finishing worker that holds it, once, after publishing it (so <see cref="TryGetPublished"/> finds it);
    /// never blocks.
    /// </summary>
    protected void DeliverFromWorker(PendingProduct<TResult> product, TResult result, Exception error)
    {
        product.Result = result;
        product.Error = error;
        DeliverAll(product.Waiters, result, error);
        product.Waiters.Clear();
        _delivered.Enqueue(product);
        Scheduler.Wake();
    }

    /// <summary>
    /// Removes a product from the pending set - unless a newer product has the key since (it was detached) - and
    /// tells the subclass.
    /// </summary>
    private void Forget(PendingProduct<TResult> product)
    {
        if (_pending.TryGetValue(product.Key, out PendingProduct<TResult> current) && current == product)
        {
            _pending.Remove(product.Key);
        }
        OnForgotten(product);
    }

    /// <summary>Puts a product in a waiter's slot and notifies its thread. Never blocks.</summary>
    private static void Deliver(in Waiter waiter, TResult result, Exception error)
    {
        var slot = (ResultSlot<TResult>)waiter.Slot;
        slot.Result = result;
        slot.Error = error;
        waiter.Handle.Consumer.Statistics.CountDelivered();
        waiter.Handle.Notify(slot);
    }

    /// <summary>Delivers to each of <paramref name="waiters"/>.</summary>
    private static void DeliverAll(List<Waiter> waiters, TResult result, Exception error)
    {
        foreach (Waiter waiter in waiters) Deliver(waiter, result, error);
    }

}
