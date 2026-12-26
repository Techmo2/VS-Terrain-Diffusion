using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Api;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>One window's drawing, as the model reads it: never changed once made.</summary>
/// <param name="Orders">Each pixel's Strahler order, 0 for none.</param>
/// <param name="Levels">Each pixel's water level, metres, NaN for none.</param>
/// <param name="Cover">Whether the drawing speaks at each pixel (1) or leaves it to the model (0).</param>
internal sealed record RiverDrawing(byte[] Orders, float[] Levels, byte[] Cover);

/// <summary>
/// Draws one river window from the world's river input sources: a <see cref="RiverCanvas"/> laid over the window and
/// its margin, each source drawing on it in turn (in id order, so the drawing does not depend on load order), each
/// source's corridor spread as it finishes; then the canvas measures the rivers' widths and gives the window's orders,
/// levels and cover. Rivers drawn over the coarse model's sea have their water lowered to the coarse seabed
/// (<see cref="SeabedLevels"/>), so the model opens them into the sea rather than building land around them.
///
/// <para><b>Threads.</b> Runs on <see cref="RiverInputDrawing"/>'s drawing workers, never on the device thread: it runs
/// other mods' code. Each thread draws on easels of its own, so several windows are drawn at once without sharing
/// anything (the river input API lets sources draw separate canvases at once).</para>
///
/// <para><b>A source that fails</b> is given <see cref="SourceAttempts"/> tries at the window, each drawing it from the
/// start, and then stops the game (<see cref="DiffusionFailure"/>). A window drawn without one of its sources would make
/// terrain without those rivers, stored and built for good, where a later run - the failure need not recur - draws
/// them: the world would depend on what happened to fail, and a regenerated chunk would not meet its neighbours. A
/// retry that succeeds draws exactly what a first try would have. A cancellation (the server stopping) is passed on,
/// so a half-drawn window is never used.</para>
/// </summary>
internal sealed class RiverWindowDrawer
{
    /// <summary>Tries a source gets at one window before its failure stops the game.</summary>
    private const int SourceAttempts = 3;

    /// <summary>The sources, fixed for the world.</summary>
    private readonly RiverInputSet _sources;

    /// <summary>The world's grid and height mapping.</summary>
    private readonly DiffusionWorldSettings _settings;

    /// <summary>The server log.</summary>
    private readonly ILogger _logger;

    /// <summary>Lowers rivers drawn over the coarse sea to its seabed; null to leave drawings as drawn.</summary>
    private readonly SeabedLevels _seabed;

    /// <summary>Each drawing thread's easels, by window size.</summary>
    private readonly ThreadLocal<Dictionary<int, Easel>> _easels = new(() => new Dictionary<int, Easel>());

    /// <summary>Windows drawn, of them those in which some source spoke, and failed tries a retry then drew.</summary>
    private long _windowsDrawn, _windowsWithRivers, _sourceRetries;

    /// <summary>Wall time spent drawing, milliseconds, summed over the windows.</summary>
    private long _drawMilliseconds;

    /// <summary>A drawer of the world's sources in its grid.</summary>
    /// <param name="sources">The world's sources.</param>
    /// <param name="settings">The world's settings: its origin, scale and height mapping.</param>
    /// <param name="logger">The server log.</param>
    /// <param name="coarseSea">
    /// The coarse model's elevation, for lowering rivers drawn over its sea to the seabed; null to leave every drawing
    /// as its sources made it.
    /// </param>
    public RiverWindowDrawer(RiverInputSet sources, DiffusionWorldSettings settings, ILogger logger, CoarseSea coarseSea)
    {
        _sources = sources;
        _settings = settings;
        _logger = logger;
        _seabed = coarseSea == null ? null : new SeabedLevels(coarseSea, logger);
    }

    /// <summary>The sources drawn, for the status line.</summary>
    public RiverInputSet Sources => _sources;

    /// <summary>Windows drawn so far.</summary>
    public long WindowsDrawn => Interlocked.Read(ref _windowsDrawn);

    /// <summary>The drawing's counts and what this mod's own sources say of theirs, for the status line.</summary>
    public string Status
    {
        get
        {
            long drawn = WindowsDrawn, retries = Interlocked.Read(ref _sourceRetries);
            return $"{drawn} windows drawn ({Interlocked.Read(ref _windowsWithRivers)} with rivers" +
                   (retries == 0 ? "" : $", {retries} source failures drawn again") + "), " +
                   $"{(drawn == 0 ? 0 : Interlocked.Read(ref _drawMilliseconds) / drawn)} ms each" +
                   string.Concat(_sources.Sources.OfType<IReportsDrawingStatus>().Select(source => "; " + source.DrawingStatus));
        }
    }

    /// <summary>
    /// Draws one window: every source, then the canvas's reading of it. A source that throws gets the window drawn
    /// again from the start, up to <see cref="SourceAttempts"/> tries; then its failure stops the game (see the class
    /// remarks). A drawing worker only.
    /// </summary>
    /// <param name="key">The window: first native row, first column, side.</param>
    /// <param name="routes">What its routed sources need routed; null without routed sources.</param>
    /// <param name="urgency">The window's urgency, for device work its sources ask for (the draft beyond their own).</param>
    /// <param name="progress">Told which source is drawing, for the stall report; or null.</param>
    public RiverDrawing Draw((int Row, int Column, int Size) key, WindowRoutes routes, long urgency,
                             DrawingProgress progress = null)
    {
        var timer = Stopwatch.StartNew();
        Easel easel = EaselFor(key.Size);
        easel.BeginDrawing();

        Dictionary<IRiverInputSource, int> failures = null;
        var sourceHashes = RiverDrawingDump.Enabled ? new System.Text.StringBuilder() : null;
        while (!TryDrawSources(easel.Canvas, key, routes, urgency, progress, ref failures, sourceHashes)) { }
        if (failures != null)
        {
            foreach (int count in failures.Values) Interlocked.Add(ref _sourceRetries, count);
        }

        int pixels = key.Size * key.Size;
        var drawing = new RiverDrawing(new byte[pixels], new float[pixels], new byte[pixels]);
        if (easel.Canvas.Finish(drawing.Orders, drawing.Levels, drawing.Cover))
        {
            Interlocked.Increment(ref _windowsWithRivers);
            _seabed?.Apply(key.Row, key.Column, key.Size, drawing.Orders, drawing.Levels);
        }
        if (sourceHashes != null)
        {
            RiverDrawingDump.Final(key, sourceHashes.ToString().TrimEnd(), drawing.Orders, drawing.Levels, drawing.Cover,
                ahead: true, _logger);
        }

        Interlocked.Increment(ref _windowsDrawn);
        Interlocked.Add(ref _drawMilliseconds, timer.ElapsedMilliseconds);
        return drawing;
    }

    /// <summary>
    /// One attempt at drawing a window: false, with the culprit's failures counted in <paramref name="failures"/>, when
    /// a source fails part way and has tries left. Stops the game when it has none.
    /// </summary>
    private bool TryDrawSources(RiverCanvas canvas, (int Row, int Column, int Size) key, WindowRoutes routes,
                                long urgency, DrawingProgress progress, ref Dictionary<IRiverInputSource, int> failures,
                                System.Text.StringBuilder sourceHashes)
    {
        canvas.Begin(key.Row, key.Column);
        sourceHashes?.Clear();
        foreach (IRiverInputSource source in _sources.Sources)
        {
            if (progress != null) progress.Step = $"source \"{source.Id}\"";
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

    /// <summary>The calling thread's easel for windows of <paramref name="size"/> pixels, made on first use.</summary>
    private Easel EaselFor(int size)
    {
        Dictionary<int, Easel> mine = _easels.Value;
        if (!mine.TryGetValue(size, out Easel easel)) mine[size] = easel = new Easel(size, _settings);
        return easel;
    }

    /// <summary>
    /// What one drawing is done on: a canvas, and the block heights it has converted to metres. One drawing at a time
    /// each; every drawing thread has its own.
    /// </summary>
    private sealed class Easel
    {
        /// <summary>The world's height mapping.</summary>
        private readonly DiffusionWorldSettings _settings;

        /// <summary>
        /// <see cref="DiffusionWorldSettings.ElevationOfBlockY"/> per whole block height, NaN until worked out. Cleared
        /// before every drawing, so a height mapping settled after the first one is still followed.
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
        /// (<see cref="DiffusionWorldSettings.ElevationOfBlockY"/>, worked out once per height per drawing). Safe from a
        /// source's own threads: two of them working out the same height write the same value.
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
