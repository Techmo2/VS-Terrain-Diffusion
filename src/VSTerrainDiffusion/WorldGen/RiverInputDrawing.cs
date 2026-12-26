using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Api;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Pipeline;
using VSTerrainDiffusion.Pipeline.Rivers;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The world's river input sources (<see cref="RiverInputs"/>) drawn for the model, one latent window at
/// a time: what the pipeline's river-reading base model is steered along (<see cref="IRiverControlSource"/>).
///
/// <para><b>A window's drawing.</b> A <see cref="RiverCanvas"/> is laid over the window and its margin,
/// each source draws on it in turn (in id order, so the drawing does not depend on load order), and each
/// source's corridor is spread as it finishes. The canvas then measures the rivers' widths and gives the
/// window's orders, levels and cover. Rivers drawn over the coarse model's sea then have their water
/// lowered to the coarse seabed (<see cref="SeabedLevels"/>), so the model opens them into the sea rather
/// than building land around them.</para>
///
/// <para><b>Drawn ahead, off the device.</b> Drawing runs other mods' code on the CPU - Watersheds routes
/// its streams for it, which can take seconds - and the device would sit idle if a tile drew while holding
/// it. So a tile claims its windows first (<see cref="Claim"/>, <see cref="Claim.Prepare"/>) and steps
/// aside while <see cref="DrawingWorkers"/> threads of this class draw them, most urgent tile first; the
/// device serves other tiles meanwhile. Several windows are drawn at once, each on an easel of its own
/// (the river input API lets sources draw separate canvases at once). A window the model asks for that was
/// not drawn ahead is drawn on a thread of its own, or by the worker that has it, while the asking tile waits
/// with the device (<see cref="InferenceScheduler.WaitServing"/>), running the device work the drawing asks
/// for meanwhile: a route reading the draft beyond what was read for it. So no source's code runs while the
/// device is held, and a drawing that needs the device never waits on the tile waiting on it.</para>
///
/// <para><b>Kept.</b> Both latent steps read the same windows, and neighbouring tiles share windows. A
/// window a tile has claimed is kept until the tile is done; besides those, the last
/// <see cref="CachedWindows"/> drawings are kept.</para>
///
/// <para><b>A source that fails</b> is given <see cref="SourceAttempts"/> tries at the window, each drawing it
/// from the start, and then stops the game (<see cref="DiffusionFailure"/>). A window drawn without one of its
/// sources would make terrain without those rivers, stored and built for good, where a later run - the failure
/// need not recur - draws them: the world would depend on what happened to fail, and a regenerated chunk would
/// not meet its neighbours. A retry that succeeds draws exactly what a first try would have. A cancellation
/// (the server stopping) is passed on, so a half-drawn window is never used.</para>
///
/// <para><b>Routed on the draft.</b> For a source routing on the model's draft (<see cref="IRoutedRiverSource"/>),
/// a window's regions are prepared before it is drawn, on the thread that claims it, which holds the scheduler and
/// so may run the base model's first step for their draft (<see cref="DraftRouting.Prepare"/>). The drawing then
/// routes and draws without the device. A window is queued for drawing only once prepared.</para>
///
/// <para><b>Closed until the heights are settled.</b> A source may work in block heights
/// (<see cref="RiverCanvas.ElevationOfBlockY"/>), and Watersheds keeps the network it routes, so nothing
/// is drawn while a new world's height calibration may still change what a block is worth: until
/// <see cref="Open"/>, every window says nothing and is not kept. Whatever the model made in that time
/// (the spawn search's tiles, the calibration's probes) is then dropped by the provider.</para>
/// </summary>
internal sealed class RiverInputDrawing : IRiverControlSource, IDisposable
{
    /// <summary>Unclaimed drawings kept: a little over the 4 x 4 windows two neighbouring tiles read.</summary>
    private const int CachedWindows = 24;

    /// <summary>
    /// Threads drawing ahead. Each drawing may use threads of its own (Watersheds' draws a chunk per core
    /// on half the cores), so two keep the CPU busy without crowding out the game.
    /// </summary>
    private const int DrawingWorkers = 2;

    /// <summary>The sources, fixed for the world.</summary>
    private readonly RiverInputSet _sources;

    /// <summary>The world's grid and height mapping.</summary>
    private readonly DiffusionWorldSettings _settings;

    /// <summary>The server log.</summary>
    private readonly ILogger _logger;

    /// <summary>Lowers rivers drawn over the coarse sea to its seabed; null to leave drawings as drawn.</summary>
    private readonly SeabedLevels _seabed;

    /// <summary>The route step for sources routing on the draft; null when none does.</summary>
    private readonly DraftRouting _routing;

    /// <summary>The device's scheduler, which a tile waiting for a window's drawing waits through.</summary>
    private readonly InferenceScheduler _scheduler;

    /// <summary>Guards every field below it, and is what the workers wait on.</summary>
    private readonly object _gate = new();

    /// <summary>Every window known: waiting, being drawn, or drawn and kept.</summary>
    private readonly Dictionary<(int Row, int Column, int Size), Entry> _entries = new();

    /// <summary>The drawn windows no tile has claimed, least recently used first: the ones to forget.</summary>
    private readonly LinkedList<Entry> _unclaimed = new();

    /// <summary>
    /// The windows waiting to be drawn ahead, most urgent first. A window made more urgent is queued again,
    /// and the copy left behind is skipped when it comes up.
    /// </summary>
    private readonly PriorityQueue<Entry, long> _queue = new();

    /// <summary>Easels not in use.</summary>
    private readonly Stack<Easel> _easels = new();

    /// <summary>Tries a source gets at one window before its failure stops the game.</summary>
    private const int SourceAttempts = 3;

    /// <summary>Failed tries that a retry then drew, for the status line.</summary>
    private long _sourceRetries;

    /// <summary>The drawing threads, started with the first window drawn ahead.</summary>
    private Thread[] _workers;

    /// <summary>Whether the world has closed: no more drawing.</summary>
    private bool _disposed;

    /// <summary>Whether drawing has begun: the world's height mapping is settled (see the class remarks).</summary>
    private bool _open;

    /// <summary>Whether a window was asked for, and given nothing, before <see cref="Open"/>.</summary>
    private bool _askedWhileClosed;

    /// <summary>Windows drawn (not counting kept ones served again).</summary>
    private long _windowsDrawn;

    /// <summary>Of those, the ones drawn ahead by the workers rather than on a tile's thread.</summary>
    private long _windowsDrawnAhead;

    /// <summary>Of those, the ones in which some source spoke.</summary>
    private long _windowsWithRivers;

    /// <summary>Wall time spent drawing, milliseconds, summed over the windows.</summary>
    private long _drawMilliseconds;

    /// <summary>Where a window's drawing is.</summary>
    internal enum EntryState
    {
        /// <summary>Waiting for a worker, or for the tile that asks for it first.</summary>
        Waiting,

        /// <summary>Being drawn.</summary>
        Drawing,

        /// <summary>Drawn: <see cref="Entry.Drawing"/> is set, or the drawing failed.</summary>
        Done,
    }

    /// <summary>One window's drawing, as the model reads it.</summary>
    /// <param name="Orders">Its orders.</param>
    /// <param name="Levels">Its levels, metres, NaN for none.</param>
    /// <param name="Cover">Its cover.</param>
    internal sealed record Drawing(byte[] Orders, float[] Levels, byte[] Cover);

    /// <summary>A window this class knows of, and where its drawing is. Guarded by <see cref="_gate"/>.</summary>
    internal sealed class Entry
    {
        /// <summary>A window not drawn yet.</summary>
        /// <param name="key">The window.</param>
        public Entry((int Row, int Column, int Size) key) => Key = key;

        /// <summary>The window: first row, first column, side, in native pixels.</summary>
        public readonly (int Row, int Column, int Size) Key;

        /// <summary>Where its drawing is.</summary>
        public EntryState State = EntryState.Waiting;

        /// <summary>The most urgent claim's urgency (distance in blocks); smaller is drawn sooner.</summary>
        public long Urgency = long.MaxValue;

        /// <summary>How many claims hold it. A claimed window is not forgotten.</summary>
        public int Claims;

        /// <summary>The drawing, once done.</summary>
        public Drawing Drawing;

        /// <summary>
        /// What the window's routed sources need routed, prepared on a thread holding the scheduler before the
        /// window is drawn; null until then, and again once drawn. Always null without routed sources.
        /// </summary>
        public WindowRoutes Routes;

        /// <summary>Its place among <see cref="_unclaimed"/>, while it is there.</summary>
        public LinkedListNode<Entry> UnclaimedNode;

        /// <summary>Completes when the drawing is done, or fails with what stopped it.</summary>
        public readonly TaskCompletionSource Drawn = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// The river windows one tile is steered by: drawn ahead for it (<see cref="Prepare"/>), and kept for it
    /// until it is disposed, when the tile is done. One per tile, across all its attempts.
    /// </summary>
    internal sealed class Claim : IDisposable
    {
        /// <summary>The drawing it claims windows of.</summary>
        private readonly RiverInputDrawing _owner;

        /// <summary>The windows it holds. Guarded by the owner's lock.</summary>
        internal readonly HashSet<Entry> Held = new();

        /// <summary>A claim for a tile of <paramref name="urgency"/>.</summary>
        internal Claim(RiverInputDrawing owner, long urgency)
        {
            _owner = owner;
            Urgency = urgency;
        }

        /// <summary>The tile's urgency, a distance in blocks: smaller is drawn sooner.</summary>
        public long Urgency { get; }

        /// <summary>
        /// Claims <paramref name="windows"/> and has those not drawn yet drawn ahead.
        /// </summary>
        /// <param name="windows">The windows (first row, first column, side).</param>
        /// <returns>Completes when every one is drawn; already complete when they are.</returns>
        public Task Prepare(IReadOnlyCollection<(int Row, int Column, int Size)> windows) => _owner.Prepare(this, windows);

        /// <summary>Lets the windows go: they are kept or forgotten as any other.</summary>
        public void Dispose() => _owner.Release(this);
    }

    /// <summary>Draws a world's sources in its grid.</summary>
    /// <param name="sources">The world's sources.</param>
    /// <param name="settings">The world's settings: its origin, scale and height mapping.</param>
    /// <param name="logger">The server log.</param>
    /// <param name="coarseSea">
    /// The coarse model's elevation, for lowering rivers drawn over its sea to the seabed
    /// (<see cref="SeabedLevels"/>); null to leave every drawing as its sources made it.
    /// </param>
    /// <param name="scheduler">The device's scheduler.</param>
    /// <param name="routing">The route step for the sources routing on the draft; null when none does.</param>
    public RiverInputDrawing(RiverInputSet sources, DiffusionWorldSettings settings, ILogger logger,
                             InferenceScheduler scheduler, CoarseSea coarseSea = null, DraftRouting routing = null)
    {
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _sources = sources;
        _settings = settings;
        _logger = logger;
        _seabed = coarseSea == null ? null : new SeabedLevels(coarseSea, logger);
        _routing = routing;
        // A world with no calibration to come has its heights from the start.
        _open = !settings.WantsCalibration;
    }

    /// <summary>
    /// Begins drawing, once the world's height mapping is settled for this session.
    /// </summary>
    /// <returns>Whether any window was given nothing before, so the terrain made from it must go.</returns>
    public bool Open()
    {
        lock (_gate)
        {
            _open = true;
            bool asked = _askedWhileClosed;
            _askedWhileClosed = false;
            return asked;
        }
    }

    /// <summary>A claim for one tile's windows; see <see cref="Claim"/>.</summary>
    /// <param name="urgency">The tile's urgency, a distance in blocks: smaller is drawn sooner.</param>
    public Claim ClaimFor(long urgency) => new(this, urgency);

    /// <inheritdoc/>
    public void Window(int i0, int j0, int size, byte[] orders, float[] levels, byte[] cover)
    {
        Entry entry;
        bool drawNow = false;

        while (true)
        {
            lock (_gate)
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

                entry = EntryFor((i0, j0, size));
                if (!NeedsRoutes(entry))
                {
                    switch (entry.State)
                    {
                        case EntryState.Done:
                            Touch(entry);
                            break;
                        case EntryState.Waiting:
                            // Not drawn ahead: drawn now, as the workers would, on a thread of its own (below).
                            entry.State = EntryState.Drawing;
                            drawNow = true;
                            break;
                        case EntryState.Drawing:
                            break; // a worker has it; waited for below
                    }
                    break;
                }
            }

            // Not prepared: prepared here, as a claim would. This thread holds the scheduler (the model is asking
            // for the window's drawing), so it may read the draft; then the entry is looked at again.
            AttachRoutes(entry, _routing.Prepare(entry.Key));
        }

        // This thread holds the device: the drawing runs on another while this one waits, running the device work
        // the drawing asks for (see the class remarks).
        if (drawNow)
        {
            Task.Factory.StartNew(() => DrawEntry(entry, ahead: false), CancellationToken.None,
                                  TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        _scheduler.WaitServing(entry.Drawn.Task);

        // Passes on what stopped the drawing - a cancellation, as the server stops.
        entry.Drawn.Task.GetAwaiter().GetResult();

        Drawing drawing = entry.Drawing;
        Array.Copy(drawing.Orders, orders, orders.Length);
        Array.Copy(drawing.Cover, cover, cover.Length);
        if (levels != null) Array.Copy(drawing.Levels, levels, levels.Length);
    }

    /// <summary>What this mod's own sources say about their drawing (<see cref="IReportsDrawingStatus"/>), each after a "; ".</summary>
    private string SourceStatuses => string.Concat(
        _sources.Sources.OfType<IReportsDrawingStatus>().Select(source => "; " + source.DrawingStatus));

    /// <inheritdoc/>
    public string Status
    {
        get
        {
            int waiting = 0, drawing = 0;
            lock (_gate)
            {
                foreach (Entry entry in _entries.Values)
                {
                    if (entry.State == EntryState.Waiting) waiting++;
                    else if (entry.State == EntryState.Drawing) drawing++;
                }
            }

            long drawn = Interlocked.Read(ref _windowsDrawn);
            long retries = Interlocked.Read(ref _sourceRetries);
            return $"river inputs {_sources}: {drawn} windows drawn ({Interlocked.Read(ref _windowsDrawnAhead)} ahead of " +
                   $"their tiles, {Interlocked.Read(ref _windowsWithRivers)} with rivers" +
                   (retries == 0 ? "" : $", {retries} source failures drawn again") + "), " +
                   $"{(drawn == 0 ? 0 : Interlocked.Read(ref _drawMilliseconds) / drawn)} ms each, " +
                   $"{drawing} drawing now, {waiting} waiting" + (_routing == null ? "" : "; " + _routing.Status) +
                   SourceStatuses;
        }
    }

    /// <inheritdoc/>
    public void Reset()
    {
        lock (_gate) ForgetAll();
        _routing?.Reset();
    }

    /// <summary>
    /// Stops drawing for good, as the world closes: forgets every window, and fails those still to be drawn,
    /// so nothing waits on them. Drawings under way finish and are dropped.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            ForgetAll();
            Monitor.PulseAll(_gate);
        }
    }

    // ---------------------------------------------------------------- claims and the queue

    /// <summary>
    /// Claims <paramref name="windows"/> for <paramref name="claim"/>, queueing those not drawn yet at its
    /// urgency (or raising theirs to it), and starts the workers if they have not started. With sources routing on
    /// the draft, the windows not prepared yet are prepared first, on this thread, which holds the scheduler
    /// (<see cref="DraftRouting.Prepare"/>); only then are they queued.
    /// </summary>
    private Task Prepare(Claim claim, IReadOnlyCollection<(int Row, int Column, int Size)> windows)
    {
        var requested = new List<Entry>(windows.Count);
        List<Entry> unprepared = null;
        lock (_gate)
        {
            // Closed, nothing is drawn, so there is nothing to wait for: the windows say nothing.
            if (_disposed || !_open) return Task.CompletedTask;

            foreach ((int Row, int Column, int Size) key in windows)
            {
                Entry entry = EntryFor(key);
                requested.Add(entry);
                if (claim.Held.Add(entry)) Hold(entry);
                if (NeedsRoutes(entry)) (unprepared ??= new List<Entry>()).Add(entry);
            }
        }

        // Held, so not forgotten meanwhile (but for a reset, which fails them for whoever waits).
        if (unprepared != null)
        {
            foreach (Entry entry in unprepared) AttachRoutes(entry, _routing.Prepare(entry.Key));
        }

        var pending = new List<Task>();
        lock (_gate)
        {
            if (_disposed || !_open) return Task.CompletedTask;

            bool queued = false;
            foreach (Entry entry in requested)
            {
                if (entry.State == EntryState.Done || !IsCurrent(entry)) continue;

                if (entry.State == EntryState.Waiting && claim.Urgency < entry.Urgency && !NeedsRoutes(entry))
                {
                    entry.Urgency = claim.Urgency;
                    _queue.Enqueue(entry, entry.Urgency);
                    queued = true;
                }
                pending.Add(entry.Drawn.Task);
            }

            if (queued)
            {
                StartWorkers();
                Monitor.PulseAll(_gate);
            }
        }
        return pending.Count == 0 ? Task.CompletedTask : Task.WhenAll(pending);
    }

    /// <summary>Lets go of every window <paramref name="claim"/> holds.</summary>
    private void Release(Claim claim)
    {
        lock (_gate)
        {
            foreach (Entry entry in claim.Held) LetGo(entry);
            claim.Held.Clear();
        }
    }

    /// <summary>The window's entry, made (waiting) if it has none.</summary>
    private Entry EntryFor((int Row, int Column, int Size) key)
    {
        if (_entries.TryGetValue(key, out Entry entry)) return entry;
        entry = new Entry(key);
        _entries.Add(key, entry);
        return entry;
    }

    /// <summary>Whether <paramref name="entry"/> is still this window's entry, not one forgotten since.</summary>
    private bool IsCurrent(Entry entry) => _entries.TryGetValue(entry.Key, out Entry current) && current == entry;

    /// <summary>Whether a window waits to be drawn without the routes its routed sources need. Under <see cref="_gate"/>.</summary>
    private bool NeedsRoutes(Entry entry) => _routing != null && entry.State == EntryState.Waiting && entry.Routes == null;

    /// <summary>Gives a window the routes prepared for it, unless another thread gave it some meanwhile.</summary>
    private void AttachRoutes(Entry entry, WindowRoutes routes)
    {
        lock (_gate) entry.Routes ??= routes;
    }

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
    /// A claim lets go of the entry. Unclaimed, a drawing joins the ones kept; a window still waiting is
    /// wanted by no one, so it is dropped from the queue rather than drawn.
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
                _entries.Remove(entry.Key);
                entry.Drawn.TrySetCanceled();
                break;
            case EntryState.Drawing:
                break; // joins the kept ones when it finishes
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

    /// <summary>Forgets every window, failing those still waiting so nothing waits on them.</summary>
    private void ForgetAll()
    {
        foreach (Entry entry in _entries.Values)
        {
            if (entry.State == EntryState.Waiting) entry.Drawn.TrySetCanceled();
        }
        _entries.Clear();
        _unclaimed.Clear();
        _queue.Clear();
    }

    // ---------------------------------------------------------------- the workers

    /// <summary>Starts the drawing threads, once.</summary>
    private void StartWorkers()
    {
        if (_workers != null || _disposed) return;

        _workers = new Thread[DrawingWorkers];
        for (int i = 0; i < _workers.Length; i++)
        {
            _workers[i] = new Thread(DrawAhead) { IsBackground = true, Name = $"tdiff rivers {i + 1}" };
            _workers[i].Start();
        }
    }

    /// <summary>A worker: draws the most urgent waiting window, until the world closes.</summary>
    private void DrawAhead()
    {
        while (true)
        {
            Entry entry;
            lock (_gate)
            {
                while (true)
                {
                    if (_disposed) return;
                    if (TryTakeWaiting(out entry)) break;
                    Monitor.Wait(_gate);
                }
                entry.State = EntryState.Drawing;
            }
            DrawEntry(entry, ahead: true);
        }
    }

    /// <summary>
    /// The most urgent window still waiting, skipping copies left behind by a raised urgency and windows
    /// taken by a tile or forgotten since they were queued.
    /// </summary>
    private bool TryTakeWaiting(out Entry entry)
    {
        while (_queue.TryDequeue(out entry, out long urgency))
        {
            if (entry.State == EntryState.Waiting && urgency == entry.Urgency && IsCurrent(entry)) return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- drawing

    /// <summary>
    /// Draws one window (its entry already marked as being drawn) and completes it: kept when no tile holds
    /// it, failed when the drawing was cancelled. Never throws a cancellation; whoever waits on the entry
    /// meets it. A source that keeps failing stops the game from inside <see cref="Draw"/>.
    /// </summary>
    /// <param name="entry">The window.</param>
    /// <param name="ahead">Whether a worker draws it, ahead of its tile, for the counts.</param>
    private void DrawEntry(Entry entry, bool ahead)
    {
        Drawing drawing = null;
        Exception failure = null;
        long urgency;
        lock (_gate) urgency = entry.Urgency;
        Easel easel = RentEasel(entry.Key.Size);
        try
        {
            drawing = Draw(entry.Key, entry.Routes, urgency, easel, ahead);
        }
        catch (Exception e)
        {
            failure = e;
        }
        finally
        {
            ReturnEasel(easel);
        }

        if (ahead && failure == null) Interlocked.Increment(ref _windowsDrawnAhead);

        lock (_gate)
        {
            entry.Drawing = drawing;
            entry.Routes = null; // the routes stay kept by the route step, not by every window drawn from them
            entry.State = EntryState.Done;
            if (IsCurrent(entry))
            {
                if (failure != null) _entries.Remove(entry.Key);
                else if (entry.Claims == 0) Remember(entry);
            }
        }

        if (failure != null) entry.Drawn.TrySetException(failure);
        else entry.Drawn.TrySetResult();
    }

    /// <summary>
    /// Draws one window: every source, then the canvas's reading of it. A source that throws gets the window
    /// drawn again from the start, so nothing it half drew is kept, up to <see cref="SourceAttempts"/> tries;
    /// then its failure stops the game (see the class remarks).
    /// </summary>
    /// <param name="key">The window.</param>
    /// <param name="routes">What its routed sources need routed; null without routed sources.</param>
    /// <param name="urgency">The window's urgency, for device work its sources ask for.</param>
    /// <param name="easel">The canvas to draw it on, this drawing's alone.</param>
    /// <param name="ahead">Whether a worker draws it ahead of its tile, for the diagnostic dump.</param>
    private Drawing Draw((int Row, int Column, int Size) key, WindowRoutes routes, long urgency, Easel easel, bool ahead)
    {
        var timer = Stopwatch.StartNew();
        easel.BeginDrawing();

        Dictionary<IRiverInputSource, int> failures = null;
        var sourceHashes = RiverDrawingDump.Enabled ? new System.Text.StringBuilder() : null;
        while (!TryDrawSources(easel.Canvas, key, routes, urgency, ref failures, sourceHashes)) { }
        if (failures != null)
        {
            foreach (int count in failures.Values) Interlocked.Add(ref _sourceRetries, count);
        }

        int pixels = key.Size * key.Size;
        var drawing = new Drawing(new byte[pixels], new float[pixels], new byte[pixels]);
        if (easel.Canvas.Finish(drawing.Orders, drawing.Levels, drawing.Cover))
        {
            Interlocked.Increment(ref _windowsWithRivers);
            _seabed?.Apply(key.Row, key.Column, key.Size, drawing.Orders, drawing.Levels);
        }
        if (sourceHashes != null)
        {
            RiverDrawingDump.Final(key, sourceHashes.ToString().TrimEnd(), drawing.Orders, drawing.Levels, drawing.Cover,
                ahead, _logger);
        }

        Interlocked.Increment(ref _windowsDrawn);
        Interlocked.Add(ref _drawMilliseconds, timer.ElapsedMilliseconds);
        return drawing;
    }

    /// <summary>
    /// One attempt at drawing a window: false, with the culprit's failures counted in
    /// <paramref name="failures"/>, when a source fails part way and has tries left. Stops the game when it
    /// has none.
    /// </summary>
    /// <param name="canvas">The window's canvas.</param>
    /// <param name="key">The window.</param>
    /// <param name="routes">What its routed sources need routed; null without routed sources.</param>
    /// <param name="urgency">The window's urgency, for device work its sources ask for.</param>
    /// <param name="failures">Failed tries per source so far in this window; made on the first failure.</param>
    /// <param name="sourceHashes">With the diagnostic dump on, receives "id=hash" per source drawn; else null.</param>
    private bool TryDrawSources(RiverCanvas canvas, (int Row, int Column, int Size) key, WindowRoutes routes,
                                long urgency, ref Dictionary<IRiverInputSource, int> failures,
                                System.Text.StringBuilder sourceHashes)
    {
        canvas.Begin(key.Row, key.Column);
        sourceHashes?.Clear();
        foreach (IRiverInputSource source in _sources.Sources)
        {
            try
            {
                // Marks the drawing, so a question that would wait on it fails at once instead of hanging, and device
                // work it asks for goes at the window's urgency. A routed source routes the regions not routed yet
                // here, under the same guard, then draws from them.
                using (DrawingGuard.Enter(urgency))
                {
                    if (source is IRoutedRiverSource routed) routed.Draw(canvas, routes.Resolve(routed));
                    else source.Draw(canvas);
                }
                canvas.EndSource();
                if (sourceHashes != null)
                    sourceHashes.Append($"{source.Id}={RiverDrawingDump.Source(key, source.Id, canvas):X16} ");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                failures ??= new Dictionary<IRiverInputSource, int>();
                int failed = failures[source] = failures.GetValueOrDefault(source) + 1;
                if (failed < SourceAttempts)
                {
                    _logger.Warning("[{0}] River input source \"{1}\" failed drawing window ({2}, {3}); drawing it " +
                                    "again (try {4} of {5}): {6}", DiffusionPaths.ModId, source.Id, key.Row,
                                    key.Column, failed + 1, SourceAttempts, e.Message);
                    return false;
                }
                throw DiffusionFailure.Fatal(_logger,
                    $"River input source \"{source.Id}\" failed {SourceAttempts} times drawing window " +
                    $"({key.Row}, {key.Column}), so the terrain there cannot be made with its rivers.", e);
            }
        }
        return true;
    }

    /// <summary>An easel for windows of <paramref name="size"/> pixels: one not in use, or a new one.</summary>
    private Easel RentEasel(int size)
    {
        lock (_gate)
        {
            while (_easels.TryPop(out Easel easel))
            {
                if (easel.Canvas.WindowSize == size) return easel;
            }
        }
        return new Easel(size, _settings);
    }

    /// <summary>Puts an easel back for the next drawing.</summary>
    private void ReturnEasel(Easel easel)
    {
        lock (_gate) _easels.Push(easel);
    }

    /// <summary>
    /// What one drawing is done on: a canvas, and the block heights it has converted to metres. One drawing
    /// at a time each; there are as many as drawings run at once.
    /// </summary>
    private sealed class Easel
    {
        /// <summary>The world's height mapping.</summary>
        private readonly DiffusionWorldSettings _settings;

        /// <summary>
        /// <see cref="DiffusionWorldSettings.ElevationOfBlockY"/> per whole block height, NaN until worked out.
        /// Cleared before every drawing, so a height mapping settled after the first one is still followed.
        /// </summary>
        private readonly float[] _elevationOfBlock;

        /// <summary>A canvas for windows of <paramref name="size"/> pixels in the world's grid.</summary>
        public Easel(int size, DiffusionWorldSettings settings)
        {
            _settings = settings;
            _elevationOfBlock = new float[Math.Max(1, settings.MapSizeY + 2)];
            Canvas = new RiverCanvas(size, settings.Scale, settings.OriginBlockX, settings.OriginBlockZ,
                                     settings.MetersPerBlock, settings.SeaLevel, ElevationOfBlockY);
        }

        /// <summary>The canvas.</summary>
        public RiverCanvas Canvas { get; }

        /// <summary>Readies the easel for a new drawing.</summary>
        public void BeginDrawing() => Array.Fill(_elevationOfBlock, float.NaN);

        /// <summary>
        /// A block height in the model's metres, interpolated between whole blocks
        /// (<see cref="DiffusionWorldSettings.ElevationOfBlockY"/>, worked out once per height per drawing).
        /// Safe from a source's own threads: two of them working out the same height write the same value.
        /// </summary>
        private float ElevationOfBlockY(float blockY)
        {
            if (!float.IsFinite(blockY)) return float.NaN;
            int below = (int)MathF.Floor(blockY);
            float fraction = blockY - below;
            float low = ElevationOfWholeBlock(below);
            return fraction == 0f ? low : low + fraction * (ElevationOfWholeBlock(below + 1) - low);
        }

        /// <summary>One whole block height in metres, from the per-drawing table when it is in the world.</summary>
        private float ElevationOfWholeBlock(int blockY)
        {
            float[] table = _elevationOfBlock;
            if ((uint)blockY >= (uint)table.Length) return _settings.ElevationOfBlockY(blockY);
            float known = table[blockY];
            if (!float.IsNaN(known)) return known;
            return table[blockY] = _settings.ElevationOfBlockY(blockY);
        }
    }
}
