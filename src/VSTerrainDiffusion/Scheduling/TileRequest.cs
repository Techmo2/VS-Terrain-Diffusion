namespace VSTerrainDiffusion.Scheduling;

/// <summary>
/// One request on a submission ring: a product by key, and the slot of the submitting thread's result buffer it is
/// to be delivered into - or the withdrawal of such a request. Built and enqueued by the submitting thread, read once
/// by the device thread, never shared further.
/// </summary>
internal readonly struct TileRequest
{
    /// <summary>A request.</summary>
    /// <param name="key">What is asked for, in the product line's own key space.</param>
    /// <param name="urgency">Smaller is sooner, among one consumer's requests (see <see cref="ConsumerOrder"/>).</param>
    /// <param name="slot">Where the result goes; rented from the submitting thread's buffer.</param>
    /// <param name="withdrawal">
    /// Whether this takes back the earlier request for <paramref name="key"/> into <paramref name="slot"/> instead
    /// (<see cref="ProductLine{TResult}"/>'s withdrawal).
    /// </param>
    public TileRequest(long key, long urgency, ResultSlot slot, bool withdrawal = false)
    {
        Key = key;
        Urgency = urgency;
        Slot = slot;
        IsWithdrawal = withdrawal;
    }

    /// <summary>What is asked for, in the product line's own key space.</summary>
    public long Key { get; }

    /// <summary>Smaller is sooner, among one consumer's requests, when the consumer orders by urgency.</summary>
    public long Urgency { get; }

    /// <summary>Where the result goes.</summary>
    public ResultSlot Slot { get; }

    /// <summary>Whether this withdraws the request into <see cref="Slot"/> rather than making one.</summary>
    public bool IsWithdrawal { get; }
}
