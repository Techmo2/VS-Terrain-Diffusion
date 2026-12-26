using System;
using System.Collections.Generic;

namespace VSTerrainDiffusion.Scheduling;

/// <summary>Where a product not yet delivered stands.</summary>
internal enum ProductState
{
    /// <summary>Waiting for inputs made elsewhere (a river drawing): in no consumer's queue yet.</summary>
    AwaitingInputs,

    /// <summary>Ready to make: in the queue of every consumer that asked for it.</summary>
    Ready,

    /// <summary>Picked for the current round.</summary>
    Planned,

    /// <summary>Off the device and with a finishing worker, which now owns <see cref="PendingProduct.Waiters"/>.</summary>
    HandedOff,

    /// <summary>Delivered (or failed) and forgotten by its line.</summary>
    Delivered,
}

/// <summary>Someone waiting for a product: a thread's handle and the slot the product goes in.</summary>
internal readonly struct Waiter
{
    /// <summary>A waiter.</summary>
    public Waiter(ConsumerHandle handle, ResultSlot slot)
    {
        Handle = handle;
        Slot = slot;
    }

    /// <summary>The waiting thread's handle.</summary>
    public ConsumerHandle Handle { get; }

    /// <summary>Its slot for the product.</summary>
    public ResultSlot Slot { get; }
}

/// <summary>
/// A product someone has asked for and nobody has been given yet, with everyone waiting for it: however many
/// threads of however many consumers ask, it is made once.
///
/// <para><b>Ownership.</b> The device thread owns every field until it hands the product off to a finishing worker
/// (<see cref="ProductState.HandedOff"/>). From then the worker owns <see cref="Waiters"/>, <c>Result</c> and
/// <see cref="Error"/>, and later requests collect in <see cref="LateWaiters"/>, which stay the device thread's. The
/// worker gives the product back through a queue once it has delivered, and the device thread serves the late
/// waiters from the same result. Each field has one writer at any time; the queues between them order the
/// handovers.</para>
/// </summary>
internal abstract class PendingProduct
{
    /// <summary>A product, waiting for inputs or ready.</summary>
    protected PendingProduct(long key) => Key = key;

    /// <summary>What it is, in its line's key space.</summary>
    public long Key { get; }

    /// <summary>Where it stands.</summary>
    public ProductState State { get; internal set; }

    /// <summary>Everyone to deliver to (see the class remarks for who owns it when).</summary>
    internal List<Waiter> Waiters { get; } = new();

    /// <summary>Requests that came after the hand-off. Device thread only.</summary>
    internal List<Waiter> LateWaiters { get; } = new();

    /// <summary>
    /// Every consumer that asked before the hand-off, and its urgency: queued with each again whenever the product
    /// becomes ready, the first time or after being deferred (<see cref="ProductLine{TResult}.Defer"/>). Device thread only.
    /// </summary>
    internal List<(TileConsumer Consumer, long Urgency)> Askers { get; } = new();

    /// <summary>Why it could not be made, once known.</summary>
    internal Exception Error { get; set; }

    /// <summary>The <see cref="ProductLine.PlanVersion"/> its cached cost was worked out under. Device thread only.</summary>
    internal long CostVersion { get; set; } = -1;

    /// <summary>Its marginal device cost under <see cref="CostVersion"/>. Device thread only.</summary>
    internal double Cost { get; set; }
}

/// <summary>A pending product of type <typeparamref name="TResult"/>.</summary>
/// <typeparam name="TResult">The product type.</typeparam>
internal class PendingProduct<TResult> : PendingProduct
{
    /// <summary>A product at <paramref name="key"/>.</summary>
    public PendingProduct(long key) : base(key) { }

    /// <summary>The product, once made.</summary>
    internal TResult Result { get; set; }
}
