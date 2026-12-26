using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using VSTerrainDiffusion.Api;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Pipeline;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The route step of the draft workflow (<see cref="IRoutedRiverSource"/>) for one world: each routed source's
/// regions, routed once over the draft and kept, and handed to the drawings of the windows around them.
///
/// <para><b>Two threads, two halves.</b> A region's draft needs the base model's first step, so it is read on a
/// thread holding the scheduler, before the window is drawn (<see cref="Prepare"/>, called by
/// <see cref="RiverInputDrawing"/> when a tile claims the window, or when a window is drawn on the tile's own
/// thread). Routing then runs on whichever thread draws the window - usually a drawing thread, off the device -
/// over the draft it was given: <see cref="RegionRoute.Value"/>. A route reading beyond that draft waits for the
/// device as served work (<see cref="InferenceScheduler.RunServed"/>), which a tile waiting on its drawing runs for
/// it. So the device never waits on a source's routing, and a route never waits on a tile that waits on it.</para>
///
/// <para><b>Kept.</b> A region's route is kept per source, the least recently used dropped beyond the source's
/// <see cref="RouteLayout.CachedRegions"/>. A window's drawing holds its regions from preparation to drawing, so a
/// route dropped meanwhile is still there for it, and is routed (once more) by the next window that needs it.
/// Routing is deterministic, so a region routed twice gives the same route.</para>
/// </summary>
internal sealed class DraftRouting
{
    /// <summary>The world's grid.</summary>
    private readonly DiffusionWorldSettings _settings;

    /// <summary>
    /// The world's pipeline, which holds the draft. Read when a draft is first needed: the drawing this routing
    /// serves is made before the pipeline it is handed to.
    /// </summary>
    private readonly Func<WorldPipeline> _pipeline;

    /// <summary>Each routed source's layout and kept routes, in drawing order.</summary>
    private readonly SourceRoutes[] _sources;

    /// <summary>Reads a block of the world's draft, waiting for the device if it must: for reads beyond a route's draft.</summary>
    private readonly Func<int, int, float[]> _draftBlock;

    /// <summary>Regions routed, for the status line.</summary>
    private long _routed;

    /// <summary>Time spent routing, stopwatch ticks summed over threads.</summary>
    private long _routeTicks;

    /// <summary>Drafts read for routing, and their time, stopwatch ticks.</summary>
    private long _draftsRead, _draftTicks;

    /// <summary>The route step for a world's routed sources.</summary>
    /// <param name="sources">The world's routed sources, in drawing order.</param>
    /// <param name="settings">The world's grid.</param>
    /// <param name="pipeline">The world's pipeline, once built.</param>
    /// <param name="draftBlock">
    /// Reads a block of the world's draft from any thread, waiting for the device if it must
    /// (<see cref="TerrainDiffusionProvider.DraftBlock"/>): what a route reads beyond the draft read ahead for it.
    /// </param>
    public DraftRouting(IEnumerable<IRoutedRiverSource> sources, DiffusionWorldSettings settings, Func<WorldPipeline> pipeline,
                        Func<int, int, float[]> draftBlock)
    {
        _settings = settings;
        _pipeline = pipeline;
        _draftBlock = draftBlock;
        _sources = sources.Select(source => new SourceRoutes(this, source)).ToArray();
    }

    /// <summary>
    /// What a window's drawing needs routed: for each routed source, the regions within its reach of the canvas,
    /// with each region's kept route, or the draft to route it with. Reads the draft for the regions not kept, so
    /// only on a thread holding the scheduler.
    /// </summary>
    /// <param name="window">The window (first native row, first column, side).</param>
    public WindowRoutes Prepare((int Row, int Column, int Size) window)
    {
        // The canvas: the window and its margin, in blocks.
        int scale = _settings.Scale, margin = RiverCanvas.MarginPixels;
        int minX = _settings.OriginBlockX + (window.Column - margin) * scale;
        int minZ = _settings.OriginBlockZ + (window.Row - margin) * scale;
        int maxX = minX + (window.Size + 2 * margin) * scale;
        int maxZ = minZ + (window.Size + 2 * margin) * scale;

        var routes = new Dictionary<IRoutedRiverSource, RegionRoute[]>(_sources.Length);
        foreach (SourceRoutes source in _sources)
        {
            RouteLayout layout = source.Layout;
            int size = layout.RegionBlocks, reach = layout.ReachBlocks;
            int firstRow = FloorDiv(minZ - reach, size), lastRow = FloorDiv(maxZ - 1 + reach, size);
            int firstColumn = FloorDiv(minX - reach, size), lastColumn = FloorDiv(maxX - 1 + reach, size);

            var regions = new RegionRoute[(lastRow - firstRow + 1) * (lastColumn - firstColumn + 1)];
            int i = 0;
            for (int row = firstRow; row <= lastRow; row++)
            for (int column = firstColumn; column <= lastColumn; column++)
                regions[i++] = source.Acquire(new RouteRegion(row, column, size), DraftFor);
            routes[source.Source] = regions;
        }
        return new WindowRoutes(routes);
    }

    /// <summary>Forgets every route (the world or its seed changed).</summary>
    public void Reset()
    {
        foreach (SourceRoutes source in _sources) source.Clear();
    }

    /// <summary>Routing's progress, for <c>/tdiff status</c>.</summary>
    public string Status
    {
        get
        {
            long routed = Interlocked.Read(ref _routed), drafts = Interlocked.Read(ref _draftsRead);
            double routeMs = routed == 0 ? 0 : Interlocked.Read(ref _routeTicks) * 1000.0 / Stopwatch.Frequency / routed;
            double draftMs = drafts == 0 ? 0 : Interlocked.Read(ref _draftTicks) * 1000.0 / Stopwatch.Frequency / drafts;
            return $"draft routing: {routed} regions routed ({routeMs:F0} ms each), {drafts} drafts read ({draftMs:F0} ms each)";
        }
    }

    /// <summary>The draft over a region and its margin, read now.</summary>
    private RiverDraft DraftFor(RouteRegion region, int marginBlocks)
    {
        long start = Stopwatch.GetTimestamp();
        int minX = region.MinBlockX - marginBlocks, minZ = region.MinBlockZ - marginBlocks;
        int maxX = region.MaxBlockX + marginBlocks, maxZ = region.MaxBlockZ + marginBlocks;
        WorldPipeline pipeline = _pipeline();
        int latentCompression = pipeline.LatentCompression;
        (int row0, int column0, int row1, int column1) =
            RiverDraft.PixelsFor(_settings, latentCompression, minX, minZ, maxX, maxZ);
        float[] elevation = pipeline.ReadDraft(row0, column0, row1, column1);
        var draft = new RiverDraft(elevation, row0, column0, row1 - row0, column1 - column0, _settings, latentCompression,
                                   minX, minZ, maxX, maxZ, _draftBlock);
        Interlocked.Increment(ref _draftsRead);
        Interlocked.Add(ref _draftTicks, Stopwatch.GetTimestamp() - start);
        return draft;
    }

    /// <summary>Counts one region routed.</summary>
    private void CountRouted(long ticks)
    {
        Interlocked.Increment(ref _routed);
        Interlocked.Add(ref _routeTicks, ticks);
    }

    // ---------------------------------------------------------------- one source's routes

    /// <summary>One routed source's layout and its kept routes, least recently used first.</summary>
    internal sealed class SourceRoutes
    {
        /// <summary>The routing step, whose counters the routes report to.</summary>
        private readonly DraftRouting _routing;

        /// <summary>Guards the kept routes.</summary>
        private readonly object _gate = new();

        /// <summary>Kept routes by (row, column).</summary>
        private readonly Dictionary<(int Row, int Column), LinkedListNode<RegionRoute>> _kept = new();

        /// <summary>Kept routes in use order, most recent last.</summary>
        private readonly LinkedList<RegionRoute> _recency = new();

        /// <summary>A source's routes, none kept yet.</summary>
        /// <param name="routing">The routing step.</param>
        /// <param name="source">The source.</param>
        public SourceRoutes(DraftRouting routing, IRoutedRiverSource source)
        {
            _routing = routing;
            Source = source;
            Layout = source.Layout ?? throw new InvalidOperationException($"River input source \"{source.Id}\" has no route layout.");
            Layout.Validate(source.Id);
        }

        /// <summary>The source.</summary>
        public IRoutedRiverSource Source { get; }

        /// <summary>Its layout, read once.</summary>
        public RouteLayout Layout { get; }

        /// <summary>
        /// A region's kept route, or a new one holding the region's draft, kept from now on.
        /// </summary>
        /// <param name="region">The region.</param>
        /// <param name="draftFor">Reads a region's draft with a margin; called outside the lock.</param>
        public RegionRoute Acquire(RouteRegion region, Func<RouteRegion, int, RiverDraft> draftFor)
        {
            var key = (region.Row, region.Column);
            lock (_gate)
            {
                if (_kept.TryGetValue(key, out LinkedListNode<RegionRoute> node))
                {
                    _recency.Remove(node);
                    _recency.AddLast(node);
                    return node.Value;
                }
            }

            var route = new RegionRoute(this, region, draftFor(region, Layout.DraftMarginBlocks));
            lock (_gate)
            {
                // Another thread may have kept one meanwhile; the same route either way, so keep the first.
                if (_kept.TryGetValue(key, out LinkedListNode<RegionRoute> node)) return node.Value;
                _kept[key] = _recency.AddLast(route);
                while (_recency.Count > Layout.CachedRegions)
                {
                    _kept.Remove((_recency.First!.Value.Region.Row, _recency.First.Value.Region.Column));
                    _recency.RemoveFirst();
                }
            }
            return route;
        }

        /// <summary>Forgets every kept route.</summary>
        public void Clear()
        {
            lock (_gate)
            {
                _kept.Clear();
                _recency.Clear();
            }
        }

        /// <summary>Counts one region routed.</summary>
        /// <param name="ticks">The routing's time, stopwatch ticks.</param>
        public void CountRouted(long ticks) => _routing.CountRouted(ticks);
    }

    // ---------------------------------------------------------------- one region

    /// <summary>
    /// One region's route, routed on first read from the draft it holds until then. A routing that throws is not
    /// kept: the next read routes again (a drawing that failed is drawn again from the start).
    /// </summary>
    internal sealed class RegionRoute
    {
        /// <summary>Where the region belongs.</summary>
        private readonly SourceRoutes _owner;

        /// <summary>Guards routing: one thread routes, others wait for it.</summary>
        private readonly object _gate = new();

        /// <summary>The draft to route on; dropped once routed.</summary>
        private RiverDraft _draft;

        /// <summary>The route, once routed.</summary>
        private object _route;

        /// <summary>Whether <see cref="_route"/> is set (a route may be null).</summary>
        private volatile bool _routed;

        /// <summary>A region to route on its draft.</summary>
        /// <param name="owner">The source the region is routed for.</param>
        /// <param name="region">The region.</param>
        /// <param name="draft">The draft over the region and its margin.</param>
        public RegionRoute(SourceRoutes owner, RouteRegion region, RiverDraft draft)
        {
            _owner = owner;
            Region = region;
            _draft = draft;
        }

        /// <summary>The region.</summary>
        public RouteRegion Region { get; }

        /// <summary>The region's route, routed now if it has not been.</summary>
        public object Value
        {
            get
            {
                if (_routed) return _route;
                lock (_gate)
                {
                    if (_routed) return _route;
                    long start = Stopwatch.GetTimestamp();
                    _route = _owner.Source.Route(_draft, Region);
                    _routed = true;
                    _draft = null;
                    _owner.CountRouted(Stopwatch.GetTimestamp() - start);
                    return _route;
                }
            }
        }
    }
}

/// <summary>
/// What one window's drawing needs routed (<see cref="DraftRouting.Prepare"/>): per routed source, the regions
/// around the window, held until the window is drawn.
/// </summary>
internal sealed class WindowRoutes
{
    /// <summary>The regions per source, row by row.</summary>
    private readonly Dictionary<IRoutedRiverSource, DraftRouting.RegionRoute[]> _routes;

    /// <summary>A window's regions.</summary>
    /// <param name="routes">The regions per source.</param>
    public WindowRoutes(Dictionary<IRoutedRiverSource, DraftRouting.RegionRoute[]> routes) => _routes = routes;

    /// <summary>A source's regions and their routes, routing those not routed yet on this thread.</summary>
    /// <param name="source">The source.</param>
    public IReadOnlyList<RoutedRegion> Resolve(IRoutedRiverSource source)
    {
        DraftRouting.RegionRoute[] regions = _routes[source];
        var resolved = new RoutedRegion[regions.Length];
        for (int i = 0; i < regions.Length; i++) resolved[i] = new RoutedRegion(regions[i].Region, regions[i].Value);
        return resolved;
    }
}
