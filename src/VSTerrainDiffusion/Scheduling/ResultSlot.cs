using System;
using System.Collections.Generic;

namespace VSTerrainDiffusion.Scheduling;

/// <summary>
/// One place in a consumer thread's result buffer. Between a request's submission and its completion notice the
/// slot belongs to Terrain Diffusion, which writes the result (or the error) into it exactly once and then posts the
/// slot's <see cref="Index"/> to the thread's completion queue; before and after, it belongs to the consumer thread.
/// The queue's atomic exchange publishes the write, so the consumer, having taken the index, always sees it.
/// </summary>
internal abstract class ResultSlot
{
    /// <summary>A slot at <paramref name="index"/> of its buffer.</summary>
    protected ResultSlot(int index) => Index = index;

    /// <summary>The slot's place in its buffer: what a completion notice carries.</summary>
    public int Index { get; }

    /// <summary>Why the product could not be made, when it could not; null otherwise.</summary>
    public Exception Error { get; internal set; }

    /// <summary>
    /// Whether its requester gave up on it before the request reached the device (a request handle's cancelled task),
    /// so the request is skipped. Any thread.
    /// </summary>
    internal virtual bool Abandoned => false;
}

/// <summary>A result slot for products of type <typeparamref name="TResult"/>.</summary>
/// <typeparam name="TResult">The product type.</typeparam>
internal class ResultSlot<TResult> : ResultSlot
{
    /// <summary>A slot at <paramref name="index"/>.</summary>
    public ResultSlot(int index) : base(index) { }

    /// <summary>The product, once delivered; default before, and when <see cref="ResultSlot.Error"/> is set.</summary>
    public TResult Result { get; internal set; }

    /// <summary>Empties the slot for its next request.</summary>
    internal void Clear()
    {
        Result = default;
        Error = null;
    }
}

/// <summary>
/// A consumer thread's result buffer: any number of slots, rented one per request and returned once the result is
/// taken. Owned by the one thread its handle belongs to; the slots themselves are separate objects that never move,
/// so the buffer may grow while Terrain Diffusion is writing into slots it already holds.
/// </summary>
/// <typeparam name="TResult">The product type.</typeparam>
internal sealed class ResultBuffer<TResult>
{
    /// <summary>Every slot ever made, by index.</summary>
    private readonly List<ResultSlot<TResult>> _slots = new();

    /// <summary>Indices of slots not lent out.</summary>
    private readonly Stack<int> _free = new();

    /// <summary>Slots in the buffer.</summary>
    public int Capacity => _slots.Count;

    /// <summary>Slots lent out to requests not yet returned.</summary>
    public int InUse => _slots.Count - _free.Count;

    /// <summary>The slot at <paramref name="index"/>.</summary>
    public ResultSlot<TResult> this[int index] => _slots[index];

    /// <summary>An empty slot for a new request, made if none is free.</summary>
    public ResultSlot<TResult> Rent()
    {
        if (_free.Count > 0) return _slots[_free.Pop()];

        var slot = new ResultSlot<TResult>(_slots.Count);
        _slots.Add(slot);
        return slot;
    }

    /// <summary>Takes back the slot at <paramref name="index"/>, emptied. Only once its completion has arrived.</summary>
    public void Return(int index)
    {
        _slots[index].Clear();
        _free.Push(index);
    }
}
