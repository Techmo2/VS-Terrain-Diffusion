using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Scheduling;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Where a window's drawing is, as its worker last said: routing on the draft, or drawing one source. Written by the
/// drawing worker, read by the device thread for <see cref="DrawingStallWatch"/>.
/// </summary>
internal sealed class DrawingProgress
{
    /// <summary>Backs <see cref="Step"/>.</summary>
    private string _step = "starting";

    /// <summary>What the worker is doing now, in words for the log.</summary>
    public string Step
    {
        get => Volatile.Read(ref _step);
        set => Volatile.Write(ref _step, value);
    }
}

/// <summary>
/// Reports river windows that have been drawing a long time: the one thing outside Terrain Diffusion that tiles wait
/// for. A drawing runs another mod's code (<see cref="Api.IRiverInputSource"/>); if that code waits on something a thread
/// waiting for terrain holds, the drawing never finishes, and the tiles needing it never come. Nothing else waits -
/// the device makes every other tile meanwhile - so the report says which window, where its drawing is, and whose tiles
/// wait for it, to find the culprit. It only reports: what a drawing waits on is the source's to fix, and a drawing
/// that is merely slow finishes on its own.
///
/// <para>A window is reported once it has drawn for <see cref="FirstReportMs"/>, then again each time its time
/// doubles. The device thread looks at most once a second, and at least every few seconds even when idle
/// (<see cref="DeviceScheduler"/>).</para>
/// </summary>
internal sealed class DrawingStallWatch
{
    /// <summary>How long a window draws before it is reported: many times a slow drawing's time.</summary>
    public const long FirstReportMs = 30_000;

    /// <summary>The shortest time between two looks.</summary>
    private const long LookIntervalMs = 1_000;

    /// <summary>Where reports go.</summary>
    private readonly ILogger _logger;

    /// <summary>When the next look may be, in <see cref="Environment.TickCount64"/> milliseconds. Device thread only.</summary>
    private long _nextLookMs;

    /// <summary>Reports logged.</summary>
    private long _reports;

    /// <summary>The longest drawing in progress at the last look, and where it was, for the status line.</summary>
    private long _longestMs;
    private string _longest;

    /// <summary>A watch reporting to <paramref name="logger"/>.</summary>
    public DrawingStallWatch(ILogger logger) => _logger = logger;

    /// <summary>Marks a window as posted to a worker now, keeping <paramref name="progress"/>. Device thread only.</summary>
    public void Started(RiverInputDrawing.Entry entry, DrawingProgress progress)
    {
        long now = Environment.TickCount64;
        entry.DrawingSince = now;
        entry.NextStallReport = now + FirstReportMs;
        entry.Progress = progress;
    }

    /// <summary>
    /// Looks at the windows being drawn, at most once a second, and reports those due (see the class remarks). Device
    /// thread only.
    /// </summary>
    /// <param name="entries">Every window known; those in <see cref="RiverInputDrawing.EntryState.Drawing"/> are looked at.</param>
    public void Look(IEnumerable<RiverInputDrawing.Entry> entries)
    {
        long now = Environment.TickCount64;
        if (now < _nextLookMs) return;
        _nextLookMs = now + LookIntervalMs;

        long longest = 0;
        string where = null;
        foreach (RiverInputDrawing.Entry entry in entries)
        {
            if (entry.State != RiverInputDrawing.EntryState.Drawing) continue;

            long drawing = now - entry.DrawingSince;
            if (drawing > longest)
            {
                longest = drawing;
                where = $"window ({entry.Key.Row}, {entry.Key.Column}) in {entry.Progress?.Step}";
            }
            if (now < entry.NextStallReport) continue;

            entry.NextStallReport = entry.DrawingSince + 2 * drawing;
            Report(entry, drawing);
        }
        Volatile.Write(ref _longestMs, longest);
        Volatile.Write(ref _longest, where);
    }

    /// <summary>For the status line: the longest drawing in progress, when long, and the reports made; or empty.</summary>
    public string Status
    {
        get
        {
            long longest = Volatile.Read(ref _longestMs), reports = Interlocked.Read(ref _reports);
            string text = longest < FirstReportMs ? "" : $"; drawing for {longest / 1000} s: {Volatile.Read(ref _longest)}";
            return reports == 0 ? text : $"{text}; {reports} stalled drawings reported";
        }
    }

    /// <summary>Logs one stalled window: where its drawing is, and whose tiles wait for it.</summary>
    private void Report(RiverInputDrawing.Entry entry, long drawingMs)
    {
        Interlocked.Increment(ref _reports);
        _logger.Warning(
            "[{0}] River window ({1}, {2}) has been drawing for {3} s, in {4}. Waiting for it: {5}. Nothing else " +
            "waits; if it never finishes, that river source's code is stuck, often waiting on something held by a " +
            "thread that is itself waiting for one of these tiles (docs/river-inputs.md, \"Scheduling\").",
            DiffusionPaths.ModId, entry.Key.Row, entry.Key.Column, drawingMs / 1000, entry.Progress?.Step ?? "?",
            WhoWaits(entry));
    }

    /// <summary>The consumers whose tiles wait for a window, with how many tiles each: "World generation (3 tiles), ...".</summary>
    private static string WhoWaits(RiverInputDrawing.Entry entry)
    {
        var tiles = new Dictionary<string, int>();
        foreach (IAwaitsDrawings waiter in entry.Waiters)
        {
            foreach (string name in waiter.Askers.Select(asker => asker.Consumer.Name).Distinct())
                tiles[name] = tiles.GetValueOrDefault(name) + 1;
        }
        if (tiles.Count == 0) return "no tile now (kept for later)";
        return string.Join(", ", tiles.OrderByDescending(pair => pair.Value)
            .Select(pair => $"{pair.Key} ({pair.Value} {(pair.Value == 1 ? "tile" : "tiles")})"));
    }
}
