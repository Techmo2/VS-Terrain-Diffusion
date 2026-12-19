using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Api;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Pipeline.Rivers;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The world's river input sources (<see cref="RiverInputs"/>) drawn for the model, one latent window at
/// a time: what the pipeline's river-reading base model is steered along (<see cref="IRiverControlSource"/>).
///
/// <para><b>A window's drawing.</b> One <see cref="RiverCanvas"/> is laid over the window and its margin,
/// each source draws on it in turn (in id order, so the drawing does not depend on load order), and each
/// source's corridor is spread as it finishes. The canvas then measures the rivers' widths and gives the
/// window's orders, levels and cover.</para>
///
/// <para><b>Kept.</b> Both latent steps read the same windows, and neighbouring tiles share windows, so
/// the last <see cref="CachedWindows"/> drawings are kept. Drawing is serialised: the pipeline asks
/// for one window at a time anyway, and one canvas is reused for all of them.</para>
///
/// <para><b>A source that fails</b> is dropped from that window, which is drawn again without it, and the
/// failure is logged once per source: the terrain there is made without its rivers rather than not made
/// at all. Such a drawing is not kept, so the window is drawn in full again once the failure passes. A
/// cancellation (the server stopping) is passed on, so a half-drawn window is never used.</para>
///
/// <para><b>Closed until the heights are settled.</b> A source may work in block heights
/// (<see cref="RiverCanvas.ElevationOfBlockY"/>), and Watersheds keeps the network it routes, so nothing
/// is drawn while a new world's height calibration may still change what a block is worth: until
/// <see cref="Open"/>, every window says nothing and is not kept. Whatever the model made in that time
/// (the spawn search's tiles, the calibration's probes) is then dropped by the provider.</para>
/// </summary>
internal sealed class RiverInputDrawing : IRiverControlSource
{
    /// <summary>Drawings kept: a little over the 4 x 4 windows two neighbouring tiles read, for both steps.</summary>
    private const int CachedWindows = 24;

    /// <summary>The sources, fixed for the world.</summary>
    private readonly RiverInputSet _sources;

    /// <summary>The world's grid and height mapping.</summary>
    private readonly DiffusionWorldSettings _settings;

    /// <summary>The server log.</summary>
    private readonly ILogger _logger;

    /// <summary>Serialises drawing and guards the cache.</summary>
    private readonly object _gate = new();

    /// <summary>The kept drawings by window, most recently used last.</summary>
    private readonly Dictionary<(int Row, int Column, int Size), LinkedListNode<Drawing>> _cache = new();

    /// <summary>The kept drawings in use order.</summary>
    private readonly LinkedList<Drawing> _recency = new();

    /// <summary>Sources whose failure has been logged.</summary>
    private readonly HashSet<string> _failuresLogged = new();

    /// <summary>The canvas, built for the first window size asked for.</summary>
    private RiverCanvas _canvas;

    /// <summary>
    /// <see cref="DiffusionWorldSettings.ElevationOfBlockY"/> per whole block height, NaN until worked out.
    /// Cleared before every drawing, so a height mapping settled after the first one is still followed.
    /// </summary>
    private float[] _elevationOfBlock = Array.Empty<float>();

    /// <summary>Windows drawn (not counting kept ones served again).</summary>
    private long _windowsDrawn;

    /// <summary>Of those, the ones in which some source spoke.</summary>
    private long _windowsWithRivers;

    /// <summary>Of those, the ones some source failed on, drawn without it.</summary>
    private long _windowsIncomplete;

    /// <summary>Wall time spent drawing, milliseconds.</summary>
    private long _drawMilliseconds;

    /// <summary>Whether drawing has begun: the world's height mapping is settled (see the class remarks).</summary>
    private bool _open;

    /// <summary>Whether a window was asked for, and given nothing, before <see cref="Open"/>.</summary>
    private bool _askedWhileClosed;

    /// <summary>One window's drawing, as the model reads it.</summary>
    /// <param name="Key">The window.</param>
    /// <param name="Orders">Its orders.</param>
    /// <param name="Levels">Its levels, metres, NaN for none.</param>
    /// <param name="Cover">Its cover.</param>
    private sealed record Drawing((int Row, int Column, int Size) Key, byte[] Orders, float[] Levels, byte[] Cover);

    /// <summary>Draws a world's sources in its grid.</summary>
    /// <param name="sources">The world's sources.</param>
    /// <param name="settings">The world's settings: its origin, scale and height mapping.</param>
    /// <param name="logger">The server log.</param>
    public RiverInputDrawing(RiverInputSet sources, DiffusionWorldSettings settings, ILogger logger)
    {
        _sources = sources;
        _settings = settings;
        _logger = logger;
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

    /// <inheritdoc/>
    public void Window(int i0, int j0, int size, byte[] orders, float[] levels, byte[] cover)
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

            var key = (i0, j0, size);
            Drawing drawing;
            if (_cache.TryGetValue(key, out LinkedListNode<Drawing> node))
            {
                _recency.Remove(node);
                _recency.AddLast(node);
                drawing = node.Value;
            }
            else
            {
                drawing = Draw(key, out bool complete);
                // A window some source failed on is drawn again next time, in case the failure passes.
                if (complete) Keep(drawing);
            }

            Array.Copy(drawing.Orders, orders, orders.Length);
            Array.Copy(drawing.Cover, cover, cover.Length);
            if (levels != null) Array.Copy(drawing.Levels, levels, levels.Length);
        }
    }

    /// <inheritdoc/>
    public string Status
    {
        get
        {
            long drawn = Interlocked.Read(ref _windowsDrawn);
            long incomplete = Interlocked.Read(ref _windowsIncomplete);
            return $"river inputs {_sources}: {drawn} windows drawn ({Interlocked.Read(ref _windowsWithRivers)} with rivers" +
                   (incomplete == 0 ? "" : $", {incomplete} drawn without a source that failed on them") + "), " +
                   $"{(drawn == 0 ? 0 : Interlocked.Read(ref _drawMilliseconds) / drawn)} ms each";
        }
    }

    /// <inheritdoc/>
    public void Reset()
    {
        lock (_gate)
        {
            _cache.Clear();
            _recency.Clear();
        }
    }

    /// <summary>
    /// Draws one window: every source that does not fail, then the canvas's reading of it. A source that
    /// throws is dropped and the window drawn again from the start without it, so nothing it half drew
    /// is kept.
    /// </summary>
    /// <param name="key">The window.</param>
    /// <param name="complete">Whether every source drew.</param>
    private Drawing Draw((int Row, int Column, int Size) key, out bool complete)
    {
        var timer = Stopwatch.StartNew();
        RiverCanvas canvas = CanvasFor(key.Size);
        Array.Fill(_elevationOfBlock, float.NaN);

        var dropped = new List<IRiverInputSource>();
        while (!TryDrawSources(canvas, key, dropped)) { }
        complete = dropped.Count == 0;
        if (!complete) Interlocked.Increment(ref _windowsIncomplete);

        int pixels = key.Size * key.Size;
        var drawing = new Drawing(key, new byte[pixels], new float[pixels], new byte[pixels]);
        if (canvas.Finish(drawing.Orders, drawing.Levels, drawing.Cover)) Interlocked.Increment(ref _windowsWithRivers);

        Interlocked.Increment(ref _windowsDrawn);
        Interlocked.Add(ref _drawMilliseconds, timer.ElapsedMilliseconds);
        return drawing;
    }

    /// <summary>
    /// One attempt at drawing a window: false, with the culprit added to <paramref name="dropped"/>, when a
    /// source fails part way.
    /// </summary>
    private bool TryDrawSources(RiverCanvas canvas, (int Row, int Column, int Size) key, List<IRiverInputSource> dropped)
    {
        canvas.Begin(key.Row, key.Column);
        foreach (IRiverInputSource source in _sources.Sources)
        {
            if (dropped.Contains(source)) continue;
            try
            {
                // Marks the drawing, so a question that would wait on it fails at once instead of hanging.
                using (DrawingGuard.Enter()) source.Draw(canvas);
                canvas.EndSource();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                LogFailure(source, e);
                dropped.Add(source);
                return false;
            }
        }
        return true;
    }

    /// <summary>The canvas, built on first use for windows of <paramref name="size"/> pixels.</summary>
    private RiverCanvas CanvasFor(int size)
    {
        if (_canvas != null && _canvas.WindowSize == size) return _canvas;

        _elevationOfBlock = new float[Math.Max(1, _settings.MapSizeY + 2)];
        _canvas = new RiverCanvas(size, _settings.Scale, _settings.OriginBlockX, _settings.OriginBlockZ,
                                  _settings.MetersPerBlock, _settings.SeaLevel, ElevationOfBlockY);
        return _canvas;
    }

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

    /// <summary>Keeps a drawing, forgetting the least recently used past <see cref="CachedWindows"/>.</summary>
    private void Keep(Drawing drawing)
    {
        _cache[drawing.Key] = _recency.AddLast(drawing);
        while (_recency.Count > CachedWindows)
        {
            LinkedListNode<Drawing> oldest = _recency.First;
            _recency.RemoveFirst();
            _cache.Remove(oldest!.Value.Key);
        }
    }

    /// <summary>Logs a source's failure, once per source.</summary>
    private void LogFailure(IRiverInputSource source, Exception e)
    {
        if (!_failuresLogged.Add(source.Id)) return;
        _logger.Error(
            "[{0}] River input source \"{1}\" failed while drawing; the terrain there is made without its " +
            "rivers. Later failures of this source are not logged; /tdiff status counts them. {2}",
            DiffusionPaths.ModId, source.Id, e);
    }
}
