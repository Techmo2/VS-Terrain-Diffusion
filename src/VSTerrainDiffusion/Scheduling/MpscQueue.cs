using System.Threading;

namespace VSTerrainDiffusion.Scheduling;

/// <summary>
/// An unbounded first-in-first-out queue for any number of producing threads and exactly one consuming thread:
/// Dmitry Vyukov's node-based MPSC queue. A producer swaps itself in as the newest node with one atomic exchange
/// and then links the node before it, so <see cref="Enqueue"/> is wait-free: a fixed number of steps, whatever
/// other threads do. The consumer owns the oldest end and needs no atomics at all.
///
/// <para><b>The one window.</b> Between a producer's exchange and its link, the nodes after the exchange are not
/// reachable yet, and <see cref="TryDequeue"/> reports the queue empty. Nothing is lost: the producer links within
/// two instructions, and a producer that also wakes the consumer (<see cref="Parker.Unpark"/>) does so after
/// linking, so the consumer looks again and finds it. Only the consumer is delayed, and only by the producer that
/// is about to finish - never by any third thread.</para>
///
/// <para><b>Use.</b> Completion queues (<c>ConsumerHandle</c>): Terrain Diffusion's finishing threads
/// produce slot indices, and the consumer thread that owns the queue takes them.</para>
/// </summary>
/// <typeparam name="T">The item type.</typeparam>
internal sealed class MpscQueue<T>
{
    /// <summary>One item, and the link to the next newer one.</summary>
    private sealed class Node
    {
        /// <summary>The item; cleared once taken.</summary>
        public T Value;

        /// <summary>The next newer node, set by its producer after the exchange.</summary>
        public Node Next;
    }

    /// <summary>The newest node; producers exchange themselves in here.</summary>
    private Node _newest;

    /// <summary>
    /// The node before the oldest item - a stub at first, then the last node taken. Consumer only, so plain
    /// reads and writes.
    /// </summary>
    private Node _beforeOldest;

    /// <summary>An empty queue.</summary>
    public MpscQueue()
    {
        var stub = new Node();
        _newest = stub;
        _beforeOldest = stub;
    }

    /// <summary>Adds an item at the back. Any thread.</summary>
    /// <param name="item">The item.</param>
    public void Enqueue(T item)
    {
        var node = new Node { Value = item };
        Node previous = Interlocked.Exchange(ref _newest, node);
        Volatile.Write(ref previous.Next, node);
    }

    /// <summary>Takes the item at the front, if one is reachable. Consumer thread only.</summary>
    /// <param name="item">The item, or the default when none was.</param>
    /// <returns>Whether an item was taken.</returns>
    public bool TryDequeue(out T item)
    {
        Node next = Volatile.Read(ref _beforeOldest.Next);
        if (next == null)
        {
            item = default;
            return false;
        }

        item = next.Value;
        next.Value = default; // it now stands before the oldest, and holds nothing
        _beforeOldest = next;
        return true;
    }

    /// <summary>
    /// Whether no item is reachable. Consumer thread only; like <see cref="TryDequeue"/>, it may miss an item whose
    /// producer has not linked it yet, which that producer's wake then reports.
    /// </summary>
    public bool IsEmpty => Volatile.Read(ref _beforeOldest.Next) == null;
}
