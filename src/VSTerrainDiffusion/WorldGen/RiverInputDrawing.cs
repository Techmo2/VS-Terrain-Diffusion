using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Api;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Pipeline.Rivers;
using VSTerrainDiffusion.Scheduling;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Something waiting for river drawings - a tile - as <see cref="RiverInputDrawing"/> counts what it still waits for.
/// Device thread only.
/// </summary>
internal interface IAwaitsDrawings
{
    /// <summary>The windows it holds, so they are not forgotten while it waits or is made.</summary>
    HashSet<RiverInputDrawing.Entry> HeldWindows { get; }

    /// <summary>How many of the windows it waits for are not drawn yet.</summary>
    int MissingDrawings { get; set; }

    /// <summary>The consumers that asked for it, for the stall report (<see cref="DrawingStallWatch"/>).</summary>
    IReadOnlyList<(TileConsumer Consumer, long Urgency)> Askers { get; }
}

/// <summary>
/// The world's river input sources (<see cref="RiverInputs"/>) drawn for the model, one latent window at a time: what
/// the pipeline's river-reading base model is steered along (<see cref="IRiverControlSource"/>).
///
/// <para><b>Owned by the device thread.</b> The table of windows - waiting, being drawn, drawn and kept - the claims on
/// them and the queue of windows to draw are the device thread's alone, so nothing here is locked. Drawing runs other
/// mods' code, which the device thread never does: it posts a window to an idle drawing worker
/// (<see cref="DrawingWorkers"/> of them), and the worker posts the drawing back (<see cref="RiverWindowDrawer"/>). A
/// tile claims the windows it is steered by before it is made (<see cref="Claim"/>) and is made only once they are all
/// drawn, so the model's reads here (<see cref="Window"/>) never wait: a slow or stuck drawing holds up the tiles that
/// need it, and nothing else.</para>
///
/// <para><b>Shared fairly.</b> The windows waiting are queued by the consumers whose tiles wait on them, and the workers'
/// time is shared among those consumers by weight, as the device's is (<see cref="DrawingShares"/>): one consumer's flood
/// of tiles cannot hold another's behind its drawings.</para>
///
/// <para><b>Kept.</b> Both latent steps read the same windows, and neighbouring tiles share windows. A window a tile
/// has claimed is kept until the tile lets it go; besides those, the last <see cref="CachedWindows"/> drawings are
/// kept.</para>
///
/// <para><b>Routed on the draft.</b> For a source routing on the model's draft (<see cref="IRoutedRiverSource"/>), the
/// worker prepares the window's regions before drawing it (<see cref="DraftRouting.Prepare"/>), reading the draft
/// blocks they need from the device's draft line - layer-1 work, which a drawing worker may wait for
/// (<see cref="SchedulerThreads"/>): the draft never waits on a drawing.</para>
///
/// <para><b>Closed until the heights are settled.</b> A source may work in block heights
/// (<see cref="RiverCanvas.ElevationOfBlockY"/>), and Watersheds keeps the network it routes, so nothing is drawn while a
/// new world's height calibration may still change what a block is worth: until <see cref="Open"/>, every window says
/// nothing and nothing is claimed. Whatever the model made in that time (the spawn search's tiles, the calibration's
/// probes) is then dropped by the provider.</para>
/// </summary>
internal sealed class RiverInputDrawing : IRiverControlSource
{
    /// <summary>Unclaimed drawings kept: a little over the 4 x 4 windows two neighbouring tiles read.</summary>
    private const int CachedWindows = 24;

    /// <summary>
    /// Threads drawing. Each drawing may use threads of its own (Watersheds' draws a chunk per core on half the cores),
    /// so two keep the CPU busy without crowding out the game.
    /// </summary>
    private const int DrawingWorkers = 2;

    /// <summary>Draws one window, on a worker.</summary>
    private readonly RiverWindowDrawer _drawer;

    /// <summary>The route step for sources routing on the draft; null when none does.</summary>
    private readonly DraftRouting _routing;

    /// <summary>The drawing workers, started with the first window posted.</summary>
    private readonly WorkerPool<DrawJob> _workers;

    /// <summary>Drawings (or failures) from the workers, back to the device thread.</summary>
    private readonly MpscQueue<DrawResult> _drawn = new();

    /// <summary>Wakes the device thread when a drawing comes back or a worker goes idle; set by <see cref="AttachTo"/>.</summary>
    private Action _wake = () => { };

    /// <summary>Reports windows that have been drawing a long time.</summary>
    private readonly DrawingStallWatch _stalls;

    // ---------------------------------------------------------------- the device thread's

    /// <summary>Every window known: waiting, being drawn, or drawn and kept.</summary>
    private readonly Dictionary<(int Row, int Column, int Size), Entry> _entries = new();

    /// <summary>The drawn windows nothing has claimed, least recently used first: the ones to forget.</summary>
    private readonly LinkedList<Entry> _unclaimed = new();

    /// <summary>The windows waiting to be drawn, by consumer, and whose turn it is.</summary>
    private readonly DrawingShares _shares;

    /// <summary>Waiters whose windows were forgotten (<see cref="Reset"/>), for their line to claim again.</summary>
    private readonly List<IAwaitsDrawings> _orphans = new();

    /// <summary>Whether drawing has begun: the world's height mapping is settled (see the class remarks).</summary>
    private bool _open;

    /// <summary>Whether a window was read, and given nothing, before <see cref="Open"/>.</summary>
    private bool _askedWhileClosed;

    /// <summary>Whether the workers have been started, and whether they have been stopped for good.</summary>
    private bool _started, _stopped;

    /// <summary>Windows waiting and being drawn, as last counted on the device thread, for the status line.</summary>
    private int _waitingCount, _drawingCount;

    /// <summary>Where a window's drawing is.</summary>
    internal enum EntryState
    {
        /// <summary>Waiting for a worker.</summary>
        Waiting,

        /// <summary>With a worker.</summary>
        Drawing,

        /// <summary>Drawn: <see cref="Entry.Drawing"/> is set.</summary>
        Done,
    }

    /// <summary>A window this table knows of, and where its drawing is. Device thread only.</summary>
    internal sealed class Entry
    {
        /// <summary>A window not drawn yet.</summary>
        public Entry((int Row, int Column, int Size) key) => Key = key;

        /// <summary>The window: first row, first column, side, in native pixels.</summary>
        public readonly (int Row, int Column, int Size) Key;

        /// <summary>Where its drawing is.</summary>
        public EntryState State = EntryState.Waiting;

        /// <summary>
        /// The consumers it is queued for, while waiting, each at its most urgent queued copy (<see cref="DrawingShares"/>).
        /// </summary>
        public readonly List<(TileConsumer Consumer, long Urgency)> QueuedFor = new(2);

        /// <summary>How many waiters hold it. A held window is not forgotten.</summary>
        public int Claims;

        /// <summary>The drawing, once done.</summary>
        public RiverDrawing Drawing;

        /// <summary>The waiters counting it among their missing drawings.</summary>
        public readonly HashSet<IAwaitsDrawings> Waiters = new();

        /// <summary>Its place among the unclaimed drawings, while it is there.</summary>
        public LinkedListNode<Entry> UnclaimedNode;

        /// <summary>When it was posted to a worker, in <see cref="Environment.TickCount64"/> milliseconds.</summary>
        public long DrawingSince;

        /// <summary>When its drawing is next reported as stalled, if still drawing (<see cref="DrawingStallWatch"/>).</summary>
        public long NextStallReport;

        /// <summary>Where its worker says its drawing is, while drawing.</summary>
        public DrawingProgress Progress;
    }

    /// <summary>
    /// A window posted to a worker, at the urgency it was posted at, with the progress its worker keeps and what its
    /// consumer was charged for it.
    /// </summary>
    private readonly record struct DrawJob(Entry Entry, long Urgency, DrawingProgress Progress, DrawingShares.Charge Charge);

    /// <summary>A worker's answer: the drawing, or what stopped it, and how long it took.</summary>
    private readonly record struct DrawResult(Entry Entry, RiverDrawing Drawing, Exception Error, DrawingShares.Charge Charge,
                                              double ElapsedMs);

    /// <summary>Draws a world's sources in its grid.</summary>
    /// <param name="sources">The world's sources.</param>
    /// <param name="settings">The world's settings: its origin, scale and height mapping.</param>
    /// <param name="logger">The server log.</param>
    /// <param name="coarseSea">
    /// The coarse model's elevation, for lowering rivers drawn over its sea to the seabed (<see cref="SeabedLevels"/>);
    /// null to leave every drawing as its sources made it.
    /// </param>
    /// <param name="routing">The route step for the sources routing on the draft; null when none does.</param>
    public RiverInputDrawing(RiverInputSet sources, DiffusionWorldSettings settings, ILogger logger,
                             CoarseSea coarseSea = null, DraftRouting routing = null)
    {
        _drawer = new RiverWindowDrawer(sources, settings, logger, coarseSea);
        _routing = routing;
        _stalls = new DrawingStallWatch(logger);
        _shares = new DrawingShares(IsCurrent);
        _workers = new WorkerPool<DrawJob>("tdiff rivers", DrawingWorkers, "river drawing worker", SchedulerThreads.Drawer,
            DrawOne, (job, error) => _drawn.Enqueue(new DrawResult(job.Entry, null, error, job.Charge, job.Charge.EstimateMs)),
            () => _wake());
        // A world with no calibration to come has its heights from the start.
        _open = !settings.WantsCalibration;
    }

    /// <summary>Joins the drawing to the scheduler whose device thread owns it, for its wakes. Before the first claim.</summary>
    public void AttachTo(DeviceScheduler scheduler) => _wake = scheduler.Wake;

    /// <summary>Whether drawing has begun. Device thread only.</summary>
    public bool IsOpen => _open;

    /// <summary>
    /// Begins drawing, once the world's height mapping is settled for this session. Device thread only.
    /// </summary>
    /// <returns>Whether any window was read and given nothing before, so the terrain made from it must go.</returns>
    public bool Open()
    {
        _open = true;
        bool asked = _askedWhileClosed;
        _askedWhileClosed = false;
        return asked;
    }

    // ---------------------------------------------------------------- claims

    /// <summary>
    /// Claims <paramref name="windows"/> for <paramref name="waiter"/>, queueing those not drawn yet for every consumer
    /// that asked for it, at that consumer's urgency (<see cref="IAwaitsDrawings.Askers"/>), and counts how many it still
    /// waits for. Windows it already holds are not claimed twice. Closed, nothing is drawn, so nothing is claimed: every
    /// window says nothing. Device thread only; the windows are posted to the workers by <see cref="Dispatch"/>.
    /// </summary>
    /// <param name="waiter">The tile.</param>
    /// <param name="windows">The windows its read would ask for (first row, first column, side).</param>
    /// <returns>How many are not drawn yet; it is told as they are, through <see cref="Drain"/>.</returns>
    public int Claim(IAwaitsDrawings waiter, IReadOnlyCollection<(int Row, int Column, int Size)> windows)
    {
        if (!_open || _stopped)
        {
            waiter.MissingDrawings = 0;
            return 0;
        }

        int missing = 0;
        foreach ((int Row, int Column, int Size) key in windows)
        {
            Entry entry = EntryFor(key);
            if (waiter.HeldWindows.Add(entry)) Hold(entry);
            if (entry.State == EntryState.Done) continue;

            missing++;
            entry.Waiters.Add(waiter);
            if (entry.State != EntryState.Waiting) continue;
            foreach ((TileConsumer consumer, long urgency) in waiter.Askers) _shares.Queue(entry, consumer, urgency);
        }
        waiter.MissingDrawings = missing;
        return missing;
    }

    /// <summary>
    /// Another consumer has asked for <paramref name="waiter"/> while it waits for its drawings: the windows it still
    /// waits on are queued for that consumer too, at its urgency, so they are drawn on its turns as well. Device thread
    /// only.
    /// </summary>
    /// <param name="waiter">The tile, which has claimed its windows (<see cref="Claim"/>).</param>
    /// <param name="consumer">The consumer that asked.</param>
    /// <param name="urgency">Its urgency for the tile.</param>
    public void AddAsker(IAwaitsDrawings waiter, TileConsumer consumer, long urgency)
    {
        if (!_open || _stopped) return;
        foreach (Entry entry in waiter.HeldWindows)
        {
            if (entry.State == EntryState.Waiting && IsCurrent(entry)) _shares.Queue(entry, consumer, urgency);
        }
    }

    /// <summary>Whether every one of <paramref name="windows"/> is drawn and kept now. Device thread only.</summary>
    public bool AllDrawn(IEnumerable<(int Row, int Column, int Size)> windows)
    {
        foreach ((int Row, int Column, int Size) key in windows)
        {
            if (!_entries.TryGetValue(key, out Entry entry) || entry.State != EntryState.Done) return false;
        }
        return true;
    }

    /// <summary>Lets go of every window <paramref name="waiter"/> holds: they are kept or forgotten as any other. Device thread only.</summary>
    public void Release(IAwaitsDrawings waiter)
    {
        foreach (Entry entry in waiter.HeldWindows)
        {
            entry.Waiters.Remove(waiter);
            LetGo(entry);
        }
        waiter.HeldWindows.Clear();
        waiter.MissingDrawings = 0;
    }

    /// <summary>
    /// Takes in the drawings the workers have finished: each waiter whose last missing window this was is
    /// <paramref name="ready"/>; each waiting on a window whose drawing failed is <paramref name="failed"/>. Then posts
    /// waiting windows to idle workers, each consumer in its turn, and reports drawings that have taken very long
    /// (<see cref="DrawingStallWatch"/>). Device thread only.
    /// </summary>
    public void Drain(Action<IAwaitsDrawings> ready, Action<IAwaitsDrawings, Exception> failed)
    {
        while (_drawn.TryDequeue(out DrawResult result))
        {
            _shares.Drawn(result.Charge, result.ElapsedMs);
            Entry entry = result.Entry;
            bool current = IsCurrent(entry);
            IAwaitsDrawings[] waiters = new IAwaitsDrawings[entry.Waiters.Count];
            entry.Waiters.CopyTo(waiters);
            entry.Waiters.Clear();

            if (result.Error != null)
            {
                // Forgotten, so a later claim draws it again; those waiting fail with it.
                if (current) _entries.Remove(entry.Key);
                entry.State = EntryState.Waiting;
                foreach (IAwaitsDrawings waiter in waiters) failed(waiter, result.Error);
                continue;
            }

            entry.Drawing = result.Drawing;
            entry.State = EntryState.Done;
            if (current && entry.Claims == 0) Remember(entry);
            foreach (IAwaitsDrawings waiter in waiters)
            {
                if (--waiter.MissingDrawings == 0) ready(waiter);
            }
        }
        Dispatch();
        _stalls.Look(_entries.Values);
    }

    /// <summary>
    /// Waiters whose windows were forgotten since the last call (<see cref="Reset"/>), which must claim again: what
    /// they need may have changed with the caches. Device thread only.
    /// </summary>
    public IReadOnlyList<IAwaitsDrawings> TakeOrphans()
    {
        if (_orphans.Count == 0) return Array.Empty<IAwaitsDrawings>();
        IAwaitsDrawings[] orphans = _orphans.ToArray();
        _orphans.Clear();
        return orphans;
    }

    /// <summary>
    /// Stops drawing for good, as the world closes: no more windows are posted, and those being drawn are dropped when
    /// they finish. The workers are not waited for - they run other mods' code, which may never return. Device thread
    /// only.
    /// </summary>
    public void Stop()
    {
        _stopped = true;
        _workers.Stop(wait: false);
    }

    // ---------------------------------------------------------------- the model's reads

    /// <inheritdoc/>
    /// <remarks>
    /// Device thread only, from the latent stage: every window read here was claimed and drawn before its tile was
    /// made, so this never waits. One that was not is a bug in the tile line, and fails the round rather than hang it.
    /// </remarks>
    public void Window(int i0, int j0, int size, byte[] orders, float[] levels, byte[] cover)
    {
        if (!_open)
        {
            // Says nothing anywhere: the model draws what it would with no rivers at all.
            _askedWhileClosed = true;
            Array.Clear(orders);
            Array.Clear(cover);
            if (levels != null) Array.Fill(levels, float.NaN);
            return;
        }

        if (!_entries.TryGetValue((i0, j0, size), out Entry entry) || entry.State != EntryState.Done)
        {
            throw new InvalidOperationException(
                $"The model read river window ({i0}, {j0}) before it was drawn: a tile was made before its inputs " +
                "arrived. This is a bug in Terrain Diffusion's tile line.");
        }

        Touch(entry);
        RiverDrawing drawing = entry.Drawing;
        Array.Copy(drawing.Orders, orders, orders.Length);
        Array.Copy(drawing.Cover, cover, cover.Length);
        if (levels != null) Array.Copy(drawing.Levels, levels, levels.Length);
    }

    /// <inheritdoc/>
    public string Status =>
        $"river inputs {_drawer.Sources}: {_drawer.Status}, {Volatile.Read(ref _drawingCount)} drawing now, " +
        $"{Volatile.Read(ref _waitingCount)} waiting" + (_routing == null ? "" : "; " + _routing.Status) + _shares.Status +
        _stalls.Status;

    /// <inheritdoc/>
    /// <remarks>
    /// Device thread only (the pipeline's caches are cleared there). Windows being drawn are dropped when they come
    /// back; the tiles that held windows claim them again (<see cref="TakeOrphans"/>).
    /// </remarks>
    public void Reset()
    {
        var orphans = new HashSet<IAwaitsDrawings>();
        foreach (Entry entry in _entries.Values)
        {
            foreach (IAwaitsDrawings waiter in entry.Waiters) orphans.Add(waiter);
            entry.Waiters.Clear();
        }
        foreach (IAwaitsDrawings orphan in orphans)
        {
            orphan.HeldWindows.Clear();
            orphan.MissingDrawings = 0;
            _orphans.Add(orphan);
        }

        _entries.Clear();
        _unclaimed.Clear();
        _shares.Clear();
        _routing?.Reset();
        CountStates();
    }

    // ---------------------------------------------------------------- the table

    /// <summary>The window's entry, made (waiting) if it has none.</summary>
    private Entry EntryFor((int Row, int Column, int Size) key)
    {
        if (_entries.TryGetValue(key, out Entry entry)) return entry;
        entry = new Entry(key);
        _entries.Add(key, entry);
        return entry;
    }

    /// <summary>Whether <paramref name="entry"/> is still its window's entry, not one forgotten since.</summary>
    private bool IsCurrent(Entry entry) => _entries.TryGetValue(entry.Key, out Entry current) && current == entry;

    /// <summary>A claim takes the entry: it is not forgotten while held.</summary>
    private void Hold(Entry entry)
    {
        entry.Claims++;
        if (entry.UnclaimedNode != null)
        {
            _unclaimed.Remove(entry.UnclaimedNode);
            entry.UnclaimedNode = null;
        }
    }

    /// <summary>
    /// A claim lets go of the entry. Unclaimed, a drawing joins the ones kept; a window still waiting is wanted by no
    /// one, so it is dropped rather than drawn.
    /// </summary>
    private void LetGo(Entry entry)
    {
        if (--entry.Claims > 0 || !IsCurrent(entry)) return;

        switch (entry.State)
        {
            case EntryState.Done:
                Remember(entry);
                break;
            case EntryState.Waiting:
                _entries.Remove(entry.Key); // its queued copies are skipped when they come up
                break;
            case EntryState.Drawing:
                break; // joins the kept ones when it comes back
        }
    }

    /// <summary>Keeps an unclaimed drawing, forgetting the least recently used past <see cref="CachedWindows"/>.</summary>
    private void Remember(Entry entry)
    {
        entry.UnclaimedNode = _unclaimed.AddLast(entry);
        while (_unclaimed.Count > CachedWindows)
        {
            Entry oldest = _unclaimed.First!.Value;
            _unclaimed.RemoveFirst();
            oldest.UnclaimedNode = null;
            _entries.Remove(oldest.Key);
        }
    }

    /// <summary>Marks a kept drawing as just used.</summary>
    private void Touch(Entry entry)
    {
        if (entry.UnclaimedNode == null) return;
        _unclaimed.Remove(entry.UnclaimedNode);
        _unclaimed.AddLast(entry.UnclaimedNode);
    }

    // ---------------------------------------------------------------- the workers

    /// <summary>
    /// Posts waiting windows to idle workers, one at a time, each from the consumer whose turn it is
    /// (<see cref="DrawingShares"/>). Device thread only.
    /// </summary>
    private void Dispatch()
    {
        while (!_stopped && _shares.TryNext(out DrawingShares.Turn turn))
        {
            if (!_started)
            {
                _workers.Start();
                _started = true;
            }
            DrawingShares.Charge charge = _shares.ChargeFor(turn);
            var job = new DrawJob(turn.Entry, turn.Urgency, new DrawingProgress(), charge);
            if (!_workers.TryPostToIdle(job)) break;
            _shares.Take(turn, charge);
            turn.Entry.State = EntryState.Drawing;
            _stalls.Started(turn.Entry, job.Progress);
        }
        CountStates();
    }

    /// <summary>Counts the windows waiting and being drawn, for the status line.</summary>
    private void CountStates()
    {
        int waiting = 0, drawing = 0;
        foreach (Entry entry in _entries.Values)
        {
            if (entry.State == EntryState.Waiting) waiting++;
            else if (entry.State == EntryState.Drawing) drawing++;
        }
        Volatile.Write(ref _waitingCount, waiting);
        Volatile.Write(ref _drawingCount, drawing);
    }

    /// <summary>
    /// A worker's job: prepares the window's routes, if any source routes on the draft (waiting for draft blocks from
    /// the device, layer-1 work), then draws it, and posts the drawing back. A failure is posted back too. A drawing
    /// worker only.
    /// </summary>
    private void DrawOne(DrawJob job)
    {
        RiverDrawing drawing = null;
        Exception error = null;
        long start = Stopwatch.GetTimestamp();
        try
        {
            if (_routing != null) job.Progress.Step = "routing on the draft";
            WindowRoutes routes = _routing?.Prepare(job.Entry.Key);
            drawing = _drawer.Draw(job.Entry.Key, routes, job.Urgency, job.Progress);
        }
        catch (Exception e)
        {
            error = e;
        }
        double elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        _drawn.Enqueue(new DrawResult(job.Entry, drawing, error, job.Charge, elapsedMs));
        _wake();
    }
}
