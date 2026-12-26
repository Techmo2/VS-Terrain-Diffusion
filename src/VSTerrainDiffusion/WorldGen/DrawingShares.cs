using System;
using System.Collections.Generic;
using System.Linq;
using VSTerrainDiffusion.Scheduling;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The river windows waiting to be drawn, queued by the consumers whose tiles wait on them, and whose turn it is to have
/// one drawn: the drawing workers' fair shares, as <see cref="DeficitRoundRobin"/> rounds are the device's.
///
/// <para><b>Why.</b> A tile is made only once its windows are drawn, so the drawing workers are a stage every tile
/// passes through before the device. Drawn in one queue, most urgent first, a flood of requests from one consumer
/// (another mod's background requests over a large area) would hold every other consumer's tiles behind its drawings
/// whenever urgencies tie or favour it - with no player online, every urgency is 0. Here every consumer with windows
/// waiting gets drawing time in proportion to its weight (the same weights as on the device), so no consumer can hold up
/// another's tiles at this stage either.</para>
///
/// <para><b>How.</b> Each consumer has a queue of the windows its tiles wait on, in its own order
/// (<see cref="TileConsumer.Order"/>: nearest a player first, or as asked). A window several consumers' tiles wait on is
/// in each of their queues and drawn once, at whichever's turn comes first. When a worker is idle, the consumer to serve
/// is picked by stride scheduling (<see cref="StrideScheduling"/>), which picks one item at a time as workers come free.
/// A consumer is charged the time its windows take to draw: an estimate when one is posted (the recent mean), and the
/// difference when it comes back. A consumer with nothing waiting banks nothing.</para>
///
/// <para><b>Stale copies.</b> A queued copy is skipped when its turn comes if the window is no longer waiting (drawn,
/// being drawn, or forgotten), if the consumer queued it again more urgently since, or if no tile waiting on it is still
/// asked for by the consumer (its requests were withdrawn).</para>
///
/// <para>Owned by the device thread, like the rest of <see cref="RiverInputDrawing"/>: nothing here is locked.</para>
/// </summary>
internal sealed class DrawingShares
{
    /// <summary>A drawing's estimated time before any has been timed, in milliseconds. Any positive value works.</summary>
    private const double FirstEstimateMs = 500;

    /// <summary>How far each timed drawing moves the estimate towards itself (an exponential moving average).</summary>
    private const double EstimateSmoothing = 0.1;

    /// <summary>Each consumer's queue, made with its first window.</summary>
    private readonly Dictionary<TileConsumer, ConsumerWindows> _byConsumer = new();

    /// <summary>The same queues, in the order they were made: the picker's order, which breaks its ties.</summary>
    private readonly List<ConsumerWindows> _queues = new();

    /// <summary>Whether an entry is still its window's entry (not forgotten since it was queued).</summary>
    private readonly Func<RiverInputDrawing.Entry, bool> _isCurrent;

    /// <summary>The picker's virtual time (<see cref="StrideScheduling.Pick"/>).</summary>
    private double _virtualTime;

    /// <summary>What the next drawing is expected to take, in milliseconds.</summary>
    private double _estimateMs = FirstEstimateMs;

    /// <summary>Arrival counter, for each queue's order among equals.</summary>
    private long _arrivals;

    /// <summary>The status clause, replaced whole by the device thread (<see cref="Status"/>).</summary>
    private volatile string _status = "";

    /// <summary>The windows to draw for one consumer, and what it has been charged.</summary>
    internal sealed class ConsumerWindows : StrideScheduling.IQueue
    {
        /// <summary>Its copies of waiting windows, in its order; may hold stale copies, skipped at the head.</summary>
        private readonly PriorityQueue<(RiverInputDrawing.Entry Entry, long Urgency), (long Urgency, long Arrival)> _windows = new();

        /// <summary>Whether an entry is still its window's entry.</summary>
        private readonly Func<RiverInputDrawing.Entry, bool> _isCurrent;

        /// <summary>The queue of <paramref name="consumer"/>'s windows.</summary>
        public ConsumerWindows(TileConsumer consumer, Func<RiverInputDrawing.Entry, bool> isCurrent)
        {
            Consumer = consumer;
            _isCurrent = isCurrent;
        }

        /// <summary>Whose windows these are.</summary>
        public TileConsumer Consumer { get; }

        /// <inheritdoc/>
        public double Weight => Consumer.Weight;

        /// <inheritdoc/>
        public double Pass { get; set; }

        /// <inheritdoc/>
        public bool Active { get; set; }

        /// <summary>Windows drawn on its turns.</summary>
        public long Drawn { get; set; }

        /// <summary>Their drawing time, in milliseconds.</summary>
        public double DrawnMs { get; set; }

        /// <summary>Queues a copy of <paramref name="entry"/> at <paramref name="urgency"/>.</summary>
        public void Enqueue(RiverInputDrawing.Entry entry, long urgency, long arrival) =>
            _windows.Enqueue((entry, urgency), (Consumer.Order == ConsumerOrder.Urgency ? urgency : 0, arrival));

        /// <inheritdoc/>
        public bool HasWork()
        {
            while (_windows.TryPeek(out (RiverInputDrawing.Entry Entry, long Urgency) head, out _))
            {
                if (IsLive(head.Entry, head.Urgency)) return true;
                _windows.Dequeue();
            }
            return false;
        }

        /// <summary>The head copy; only after <see cref="HasWork"/> said there is one.</summary>
        public (RiverInputDrawing.Entry Entry, long Urgency) Head => _windows.Peek();

        /// <summary>Takes the head copy off.</summary>
        public void TakeHead() => _windows.Dequeue();

        /// <summary>Forgets every copy.</summary>
        public void Clear() => _windows.Clear();

        /// <summary>Whether a copy is still to be drawn for this consumer (see the class remarks on stale copies).</summary>
        private bool IsLive(RiverInputDrawing.Entry entry, long urgency)
        {
            if (entry.State != RiverInputDrawing.EntryState.Waiting || !_isCurrent(entry)) return false;

            int record = entry.QueuedFor.FindIndex(queued => queued.Consumer == Consumer);
            if (record < 0 || entry.QueuedFor[record].Urgency != urgency) return false; // queued again since

            if (StillAsked(entry)) return true;
            entry.QueuedFor.RemoveAt(record); // so asking again queues it again
            return false;
        }

        /// <summary>Whether a tile waiting on <paramref name="entry"/> is still asked for by this consumer.</summary>
        private bool StillAsked(RiverInputDrawing.Entry entry)
        {
            foreach (IAwaitsDrawings waiter in entry.Waiters)
            {
                foreach ((TileConsumer consumer, long _) in waiter.Askers)
                {
                    if (consumer == Consumer) return true;
                }
            }
            return false;
        }
    }

    /// <summary>The window whose turn it is: whose queue it came from, and at what urgency.</summary>
    internal readonly record struct Turn(ConsumerWindows Queue, RiverInputDrawing.Entry Entry, long Urgency);

    /// <summary>What a posted window was charged: whose turn it was, and the estimate charged then.</summary>
    internal readonly record struct Charge(ConsumerWindows Queue, double EstimateMs);

    /// <summary>Shares the drawing workers among the consumers queueing windows.</summary>
    /// <param name="isCurrent">Whether an entry is still its window's entry (not forgotten since it was queued).</param>
    public DrawingShares(Func<RiverInputDrawing.Entry, bool> isCurrent) => _isCurrent = isCurrent;

    /// <summary>
    /// Queues <paramref name="entry"/> for <paramref name="consumer"/> at <paramref name="urgency"/>, unless it is queued
    /// for it already - at least as urgently, for a consumer ordered by urgency.
    /// </summary>
    public void Queue(RiverInputDrawing.Entry entry, TileConsumer consumer, long urgency)
    {
        int record = entry.QueuedFor.FindIndex(queued => queued.Consumer == consumer);
        if (record >= 0)
        {
            if (consumer.Order != ConsumerOrder.Urgency || entry.QueuedFor[record].Urgency <= urgency) return;
            entry.QueuedFor[record] = (consumer, urgency); // the old copy goes stale
        }
        else
        {
            entry.QueuedFor.Add((consumer, urgency));
        }
        QueueOf(consumer).Enqueue(entry, urgency, _arrivals++);
    }

    /// <summary>
    /// The window to post to the next idle worker: the head of the queue whose turn it is. Nothing changes until it is
    /// <see cref="Take">taken</see>, so a window that finds no idle worker keeps its place.
    /// </summary>
    public bool TryNext(out Turn turn)
    {
        int index = StrideScheduling.Pick(_queues, ref _virtualTime);
        if (index < 0)
        {
            turn = default;
            return false;
        }

        ConsumerWindows queue = _queues[index];
        (RiverInputDrawing.Entry entry, long urgency) = queue.Head;
        turn = new Turn(queue, entry, urgency);
        return true;
    }

    /// <summary>What posting <paramref name="turn"/> now would be charged.</summary>
    public Charge ChargeFor(in Turn turn) => new(turn.Queue, _estimateMs);

    /// <summary>
    /// Takes <paramref name="turn"/>'s window off its queue, posted, and charges its queue the estimate. The window is
    /// no longer queued for anyone: other consumers' copies are skipped (it is no longer waiting).
    /// </summary>
    public void Take(in Turn turn, in Charge charge)
    {
        turn.Queue.TakeHead();
        turn.Entry.QueuedFor.Clear();
        StrideScheduling.Charge(turn.Queue, charge.EstimateMs);
    }

    /// <summary>
    /// A posted window is back, drawn or not, after <paramref name="elapsedMs"/>: its queue is charged the difference
    /// from the estimate, and the estimate moves towards it.
    /// </summary>
    public void Drawn(in Charge charge, double elapsedMs)
    {
        ConsumerWindows queue = charge.Queue;
        if (queue == null) return;

        StrideScheduling.Charge(queue, elapsedMs - charge.EstimateMs);
        queue.Drawn++;
        queue.DrawnMs += elapsedMs;
        _estimateMs += EstimateSmoothing * (Math.Max(1, elapsedMs) - _estimateMs);
        _status = Describe();
    }

    /// <summary>Forgets every queued window (the table was cleared); what each consumer was charged stays.</summary>
    public void Clear()
    {
        foreach (ConsumerWindows queue in _queues) queue.Clear();
    }

    /// <summary>
    /// Each consumer's part of the drawing time so far, for the status line; empty before any drawing. Any thread: kept
    /// as a string the device thread replaces after each drawing.
    /// </summary>
    public string Status => _status;

    /// <summary>Each consumer's part of the drawing time so far, worked out on the device thread.</summary>
    private string Describe()
    {
        double total = _queues.Sum(queue => queue.DrawnMs);
        if (total <= 0) return "";
        return "; drawing time: " + string.Join(", ", _queues
            .Where(queue => queue.DrawnMs > 0)
            .OrderByDescending(queue => queue.DrawnMs)
            .Select(queue => $"{queue.Consumer.Name} {100 * queue.DrawnMs / total:0}% ({queue.Drawn:N0} windows)"));
    }

    /// <summary>The consumer's queue, made on its first window.</summary>
    private ConsumerWindows QueueOf(TileConsumer consumer)
    {
        if (_byConsumer.TryGetValue(consumer, out ConsumerWindows queue)) return queue;
        queue = new ConsumerWindows(consumer, _isCurrent);
        _byConsumer.Add(consumer, queue);
        _queues.Add(queue);
        return queue;
    }
}
