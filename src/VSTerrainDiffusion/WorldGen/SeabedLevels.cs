using System;
using System.Threading;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Lowers the water of every river drawn over the coarse model's sea to the coarse seabed. A drawn
/// river that runs out over the sea then reaches the model as a channel on the seabed, not as water
/// standing above it, and the model opens the river into the sea instead of building land to hold it.
/// </summary>
/// <remarks>
/// <para><b>Why.</b> The river base models read a river's level as its height above the coarse map
/// (<c>river_height_reference: coarse</c>). Rivers keeps all its water at sea level, and its mouths
/// start out at sea (<see cref="RiversCompat"/> moves them up to two zones out, to open water). Over a
/// seabed 40 m down, a channel at sea level reads as "a river 40 m above the ground", and a river has
/// banks above its water. So the model raised the seabed to sea level all along the channel, and closed
/// the land past its end. In a world on 2026-12-19 that was an oval of new land a kilometre wide, with
/// the river cut off from the sea behind it.</para>
///
/// <para><b>Measured</b> on 2026-12-20 (tools/RiverMouthCheck, six coastal sites, riveraware-fp16): a
/// straight 40-block channel from 900 blocks inland, drawn out to 512 blocks past the coarse coast. Land
/// is what the model made in the coarse sea within 450 blocks of the channel; the sill is the highest
/// ground on the lowest water path from the channel to open sea (below 0 is open).</para>
/// <list type="table">
/// <item><term>nothing drawn</term><description>10.9 km² of land; the channel crosses land over 28 % of
/// its run past the coast (Watersheds cuts it as a trench, up to 52 m deep)</description></item>
/// <item><term>at sea level (as before)</term><description>23.9 km²; the ground held at 0 m all the way
/// out, a sill of -0.3 m (land in the game) and a 12 m lip past the end</description></item>
/// <item><term>not drawn over the sea</term><description>13.1 km²; a 15 m lip where the drawing stops,
/// and the channel crossing land over 36 % of its run (trenches up to 47 m)</description></item>
/// <item><term>mouths not moved out (128 blocks)</term><description>11.2 km², closed at 3 of 6 sites</description></item>
/// <item><term>at the coarse seabed (this)</term><description>5.9 km²; open at all 6 sites (sill -161 m on
/// average), the channel nowhere above the sea, the ground along it falling smoothly (-1 m at the coast,
/// -4 m 60 blocks out, -20 m at 150): the coast recedes into an estuary around the mouth</description></item>
/// <item><term>10 m below the seabed</term><description>5.0 km², much the same; not worth a rule of its own</description></item>
/// </list>
///
/// <para><b>Only lowered.</b> A level already below the seabed is kept, and land is not touched: on the
/// coarse map's land the drawing is exactly what the sources drew. A river with no level that runs out
/// over the sea is given the seabed's, for the same reason.</para>
///
/// <para>Thread safe: <see cref="CoarseSea"/> is, and never waits on the inference device, so drawing
/// threads may ask it while a tile waits on them.</para>
/// </remarks>
internal sealed class SeabedLevels
{
    /// <summary>The coarse model's elevation, read in bulk.</summary>
    private readonly CoarseSea _coarse;

    /// <summary>The server log, for the one warning a failed coarse read gives.</summary>
    private readonly ILogger _logger;

    /// <summary>1 once a failed coarse read has been logged.</summary>
    private int _failureLogged;

    /// <summary>Lowers drawn water over the sea of <paramref name="coarse"/>.</summary>
    /// <param name="coarse">The coarse model's elevation.</param>
    /// <param name="logger">The server log.</param>
    public SeabedLevels(CoarseSea coarse, ILogger logger)
    {
        _coarse = coarse ?? throw new ArgumentNullException(nameof(coarse));
        _logger = logger;
    }

    /// <summary>
    /// Lowers the levels of a finished drawing (<see cref="Api.RiverCanvas.Finish"/>) over native pixels
    /// [<paramref name="row0"/>, + size) x [<paramref name="column0"/>, + size) to the coarse seabed, where
    /// a river is drawn over the coarse sea.
    /// </summary>
    /// <param name="row0">The window's first native row (along Z).</param>
    /// <param name="column0">The window's first native column (along X).</param>
    /// <param name="size">The window's side.</param>
    /// <param name="orders">Its orders: 0 where no river is drawn.</param>
    /// <param name="levels">Its levels, metres above sea, NaN for none; lowered in place.</param>
    /// <returns>The pixels lowered.</returns>
    public int Apply(int row0, int column0, int size, byte[] orders, float[] levels)
    {
        if (!HasRiver(orders)) return 0;

        float[] roots;
        try
        {
            // Pixel p's centre lies (p + 0.5) / cell - 0.5 cells along (CoarseSea's coordinates).
            double cell = _coarse.CellPixels;
            roots = _coarse.ElevationRoots((row0 + 0.5) / cell - 0.5, (column0 + 0.5) / cell - 0.5, 1.0 / cell, size, size);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            // The coarse stage failing fails the terrain too; the drawing is left as the sources made it.
            if (Interlocked.Exchange(ref _failureLogged, 1) == 0)
                _logger.Warning("[{0}] The coarse sea could not be read for the river drawing, so rivers drawn " +
                                "over the sea keep their own levels: {1}", DiffusionPaths.ModId, e.Message);
            return 0;
        }

        int lowered = 0;
        for (int k = 0; k < orders.Length; k++)
        {
            float root = roots[k];
            if (orders[k] == 0 || root >= 0f) continue;
            float seabed = -root * root;
            float level = levels[k];
            if (float.IsNaN(level) || level > seabed)
            {
                levels[k] = seabed;
                lowered++;
            }
        }
        return lowered;
    }

    /// <summary>Whether any pixel has a river.</summary>
    private static bool HasRiver(byte[] orders)
    {
        foreach (byte order in orders)
            if (order != 0) return true;
        return false;
    }
}
