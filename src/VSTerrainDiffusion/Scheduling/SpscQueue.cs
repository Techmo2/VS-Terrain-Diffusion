using System.Threading;

namespace VSTerrainDiffusion.Scheduling;

/// <summary>
/// An unbounded first-in-first-out queue for exactly one producing thread and one consuming thread, with no
/// locks and no compare-and-swap: each side writes only its own fields, and hands items over by publishing a
/// count (the single-writer principle). Both <see cref="Enqueue"/> and <see cref="TryDequeue"/> finish in a
/// bounded number of steps whatever the other side is doing (wait-free), apart from allocating a new segment.
///
/// <para><b>Layout.</b> Items live in fixed-size segments linked in order. The producer fills its tail segment
/// and publishes how many slots of it are written (<see cref="Segment.Published"/>); when the segment is full it
/// links a new one. The consumer reads up to the published count, and moves to the next segment once it has
/// read all of a full one. A segment the consumer has left is garbage, so the queue's memory follows its
/// length, not its history.</para>
///
/// <para><b>Ordering.</b> The producer writes an item before publishing the count that covers it
/// (<c>Volatile.Write</c> is a release), and the consumer reads the count before the item
/// (<c>Volatile.Read</c> is an acquire), so an item is never seen half written.</para>
///
/// <para><b>Use.</b> One thread may call <see cref="Enqueue"/> and one thread <see cref="TryDequeue"/>, for the
/// queue's whole life. A submission ring per submitting thread (<c>ConsumerHandle</c>) keeps to that.</para>
/// </summary>
/// <typeparam name="T">The item type.</typeparam>
internal sealed class SpscQueue<T>
{
    /// <summary>Slots per segment: large enough that linking is rare, small enough to waste little.</summary>
    private const int SegmentSize = 256;

    /// <summary>A run of slots, filled in order by the producer.</summary>
    private sealed class Segment
    {
        /// <summary>The slots.</summary>
        public readonly T[] Items = new T[SegmentSize];

        /// <summary>How many slots the producer has written; only it writes this, with release.</summary>
        public int Published;

        /// <summary>The segment after this one, linked by the producer once this one is full.</summary>
        public Segment Next;
    }

    /// <summary>The producer's side, an object of its own so it does not share a cache line with the consumer's.</summary>
    private sealed class ProducerSide
    {
        /// <summary>The segment being filled.</summary>
        public Segment Tail;

        /// <summary>The next slot to write in <see cref="Tail"/>.</summary>
        public int Index;
    }

    /// <summary>The consumer's side, apart from the producer's for the same reason.</summary>
    private sealed class ConsumerSide
    {
        /// <summary>The segment being read.</summary>
        public Segment Head;

        /// <summary>The next slot to read in <see cref="Head"/>.</summary>
        public int Index;
    }

    /// <summary>Written only by the producer.</summary>
    private readonly ProducerSide _producer = new();

    /// <summary>Written only by the consumer.</summary>
    private readonly ConsumerSide _consumer = new();

    /// <summary>An empty queue.</summary>
    public SpscQueue()
    {
        var first = new Segment();
        _producer.Tail = first;
        _consumer.Head = first;
    }

    /// <summary>Adds an item at the back. Producer thread only.</summary>
    /// <param name="item">The item.</param>
    public void Enqueue(T item)
    {
        ProducerSide side = _producer;
        if (side.Index == SegmentSize)
        {
            // Linked only after the full count was published, so the consumer reads every slot of this
            // segment before it can see the next.
            var next = new Segment();
            Volatile.Write(ref side.Tail.Next, next);
            side.Tail = next;
            side.Index = 0;
        }

        side.Tail.Items[side.Index] = item;
        side.Index++;
        Volatile.Write(ref side.Tail.Published, side.Index);
    }

    /// <summary>Takes the item at the front, if any. Consumer thread only.</summary>
    /// <param name="item">The item, or the default when the queue was empty.</param>
    /// <returns>Whether an item was taken.</returns>
    public bool TryDequeue(out T item)
    {
        ConsumerSide side = _consumer;
        while (true)
        {
            Segment head = side.Head;
            if (side.Index < Volatile.Read(ref head.Published))
            {
                item = head.Items[side.Index];
                head.Items[side.Index] = default; // let the item go as soon as it is handed over
                side.Index++;
                return true;
            }

            if (side.Index < SegmentSize)
            {
                item = default;
                return false;
            }

            // Read all of a full segment: on to the next, if the producer has linked it.
            Segment next = Volatile.Read(ref head.Next);
            if (next == null)
            {
                item = default;
                return false;
            }
            side.Head = next;
            side.Index = 0;
        }
    }

    /// <summary>
    /// Whether the queue looks empty to the consumer. Consumer thread only; a producer may add an item the
    /// moment after, which the consumer finds on its next look (the producer wakes it).
    /// </summary>
    public bool IsEmpty
    {
        get
        {
            ConsumerSide side = _consumer;
            Segment head = side.Head;
            if (side.Index < Volatile.Read(ref head.Published)) return false;
            if (side.Index < SegmentSize) return true;

            // A full segment read: the next is linked just before its first item is written.
            Segment next = Volatile.Read(ref head.Next);
            return next == null || Volatile.Read(ref next.Published) == 0;
        }
    }
}
