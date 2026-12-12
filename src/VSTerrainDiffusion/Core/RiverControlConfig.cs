using System;
using System.Globalization;

namespace VSTerrainDiffusion.Core;

/// <summary>
/// How rivers are carved by the control adapter (<c>RiverControl</c> in
/// <c>ModConfig/vsterraindiffusion.json</c>), in worlds whose base model is
/// <see cref="Pipeline.BaseModelSpec.RiversFp16"/> (the world setting "Base model").
///
/// There the base model is steered by a control adapter trained on real rivers
/// (terrain-diffusion's SKETCH_CONTROL.md): it is told where rivers run, how big they are (Strahler
/// order) and at what water level, and carves their valleys. The rivers come from the world itself,
/// routed as the conditioning lab routes them (terrain-diffusion <c>inference/stream_field.py</c>):
/// <list type="number">
/// <item>a terrain to route: the <b>draft</b> (the bare base model's first sampling step, decoded:
/// the whole terrain the model was going to make from the tile's noise) or the <b>coarse map</b>,
/// roughened (<see cref="Pipeline.Rivers.RiverRouting"/>);</item>
/// <item>rivers <b>routed</b> on it, on a ~90 m grid like Hydrography90m's, with their Strahler
/// orders and water levels fitted to its valley floors;</item>
/// <item>both sampling steps <b>steered</b> along those rivers.</item>
/// </list>
/// Which terrain, and how strongly the adapter steers, are the world's own settings ("River
/// routing" and "River adapter strength", <see cref="InferenceSettings.RiverControlRouting"/> and
/// <see cref="InferenceSettings.RiverControlStrength"/>), chosen when it is created. These are the
/// settings shared by every world on the machine. The routing reads its terrain over
/// <see cref="RegionPixels"/> plus <see cref="HaloPixels"/> on each side, so with the draft the first
/// tiles of a new area are slow.
///
/// It changes the terrain, so like <see cref="DiffusionConfig.WorldGen"/> it should be set before a
/// world is explored. Its settings are part of <see cref="Pipeline.ModelAssetManager.ModelIdentity"/>
/// (<see cref="IdentityFor"/>), so a tile database made with other settings is not reused. Worlds with
/// an original base model ignore it.
/// </summary>
public sealed class RiverControlConfig
{
    /// <summary>
    /// The smallest Strahler order given to the adapter. Training drew orders 4-6 and up; lower
    /// orders are runoff down hillsides, not rivers.
    /// </summary>
    public int MinOrder { get; set; } = 5;

    /// <summary>How many native pixels the rivers are thickened by on each side, as training drew them (0-3).</summary>
    public int Stroke { get; set; } = 1;

    /// <summary>
    /// Also give each river's water level, fitted to the draft's valley floor and never rising
    /// downstream, so rivers stay navigable to the sea.
    /// </summary>
    public bool Levels { get; set; } = true;

    /// <summary>
    /// Draw each river as a smooth curve along its routed course, smoothed, meandering and never bending
    /// tighter than <see cref="Pipeline.Rivers.RiverCurves.TightestRadius"/> routing cells
    /// (<see cref="Pipeline.Rivers.RiverCurves"/>), so it has neither the dead straight runs nor the
    /// sharp corners of the ~90 m routing grid. Off draws it cell by cell, as training and the
    /// conditioning lab do.
    /// </summary>
    public bool Curves { get; set; } = true;

    /// <summary>
    /// Shape a valley along every river before the slope detail is added
    /// (<see cref="Pipeline.Rivers.RiverValleys"/>): a flat floor three river widths wide at the
    /// river's level, rising to walls shaped like a mountain valley's. The adapter carves the
    /// valleys but does not keep the floors to the levels it is given; this does. Needs
    /// <see cref="Curves"/> and <see cref="Levels"/>.
    /// </summary>
    public bool Valleys { get; set; } = true;

    /// <summary>Whether valleys are shaped: asked for, and the rivers are curves with levels to shape them by.</summary>
    public bool ShapesValleys => Valleys && Curves && Levels;

    /// <summary>
    /// Side of the square regions rivers are routed in, native pixels (a multiple of the routing
    /// grid's 3 pixels at 30 m). Every pixel's rivers come from the one region it lies in, so
    /// overlapping tiles agree.
    /// </summary>
    public int RegionPixels { get; set; } = 1536;

    /// <summary>
    /// Draft routed around each region, native pixels: a river counts this much catchment beyond the
    /// region's edge, so its order does not drop where it enters.
    /// </summary>
    public int HaloPixels { get; set; } = 1536;

    /// <summary>Routed regions kept in memory, about 1.5 MB each.</summary>
    public int CachedRegions { get; set; } = 64;

    /// <summary>The routing grid's pixel multiple at the 30 m model (90 m cells).</summary>
    private const int RoutingMultiple = 3;

    /// <summary>Puts every value in its supported range.</summary>
    internal void Sanitize()
    {
        MinOrder = Math.Clamp(MinOrder, 1, 10);
        Stroke = Math.Clamp(Stroke, 0, 3);
        RegionPixels = RoundToRouting(Math.Clamp(RegionPixels, 192, 6144));
        HaloPixels = RoundToRouting(Math.Clamp(HaloPixels, 0, 6144));
        CachedRegions = Math.Clamp(CachedRegions, 4, 1024);
    }

    /// <summary>The value rounded down to a multiple of the routing grid.</summary>
    private static int RoundToRouting(int pixels) => pixels - pixels % RoutingMultiple;

    /// <summary>
    /// What these settings and the world's own do to the terrain, for the tile database's
    /// fingerprint of a world that carves rivers. The cache size is left out: it changes nothing
    /// generated. A world from before the routing and strength settings reads the draft and 1, and
    /// keeps the fingerprint it had. Curves carry their own shaping's identity
    /// (<see cref="Pipeline.Rivers.RiverCurves.Identity"/>), and so do valleys
    /// (<see cref="Pipeline.Rivers.RiverValleys.Identity"/>), so reshaping either regenerates tiles.
    /// </summary>
    /// <param name="routing">The world's river routing.</param>
    /// <param name="strength">The world's adapter strength.</param>
    public string IdentityFor(Pipeline.Rivers.RiverRouting routing, float strength) => string.Create(
        CultureInfo.InvariantCulture,
        $"rivers:{routing.Identity}:strength{strength:R}:order{MinOrder}:stroke{Stroke}:levels{Levels}:region{RegionPixels}:halo{HaloPixels}{(Curves ? ":" + Pipeline.Rivers.RiverCurves.Identity : "")}{(ShapesValleys ? ":" + Pipeline.Rivers.RiverValleys.Identity : "")}");
}
