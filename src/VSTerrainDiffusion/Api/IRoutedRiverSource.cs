using System;
using System.Collections.Generic;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// A river input source that routes its rivers on the model's own draft of the terrain: the workflow
/// <b>draft, route, draw, finalize</b>.
///
/// <list type="number">
/// <item><b>Draft</b> (Terrain Diffusion): the base model's first latent step runs without rivers. Its terrain,
/// the draft (<see cref="RiverDraft"/>), has the shape the finished terrain will have.</item>
/// <item><b>Route</b> (the source): <see cref="Route"/> routes one fixed square region at a time over the draft of
/// the region and a margin around it. Terrain Diffusion keeps each region's route and routes a region once however
/// many drawings need it (up to <see cref="RouteLayout.CachedRegions"/> kept).</item>
/// <item><b>Draw</b> (the source): <see cref="Draw(RiverCanvas, IReadOnlyList{RoutedRegion})"/> draws the routes of
/// the regions around a window on its canvas, as any source draws.</item>
/// <item><b>Finalize</b> (Terrain Diffusion): the latent steps run steered along the drawing, as <see cref="Finish"/>
/// asks (both again, or the second alone), and the decoder makes the finished terrain, with valleys along the rivers
/// at the levels drawn.</item>
/// </list>
///
/// <para><b>Why.</b> A source drawing rivers from ground that exists before the model runs (the coarse map,
/// <see cref="DiffusionWorld.Routing"/>) asks the model to make valleys where that ground puts them, which may
/// cross the model's own ridges. Routed on the draft, rivers follow the valleys the model was already making. The
/// cost is the unsteered first step over each region's margin, ahead of the terrain that needs it, and with
/// <see cref="DraftFinish.Redraw"/> a third base-model run per window.</para>
///
/// <para><b>One world, one workflow.</b> With a routed source active, every source's drawing (routed or not)
/// steers the steps the world's finish runs (<see cref="DraftFinish"/>: the most thorough asked for wins). The
/// workflow and the finish are part of the river inputs' identity, so stored tiles are kept apart from a world
/// without them.</para>
///
/// <para><b>Rules</b>, besides those of <see cref="IRiverInputSource"/>:</para>
/// <list type="bullet">
/// <item><see cref="Route"/> must depend only on the draft it is given, the region, and data of the source's own
/// that never depend on the terrain (the coarse map, the routing surface and the sea from
/// <see cref="TerrainDiffusion.World"/> are allowed). The draft can be read only within its region and margin.</item>
/// <item>A region's route must hold every river the region contributes to every window: Terrain Diffusion draws a
/// window from the routes of the regions within <see cref="RouteLayout.ReachBlocks"/> of it. Give each river piece
/// to exactly one region (its midpoint's, say), so neighbouring regions do not draw it twice differently.</item>
/// <item>Routes are kept and handed to drawings on other threads: make them immutable.</item>
/// <item>A mod that plans its rivers again where it builds them (in its own chunk pass) plans on the same ground:
/// <see cref="DiffusionWorld.Draft"/> gives the draft anywhere, the same as each <see cref="RiverDraft"/>.</item>
/// </list>
/// </summary>
public interface IRoutedRiverSource : IRiverInputSource
{
    /// <summary>How the world is divided into route regions and how much draft each reads. Read once per world.</summary>
    RouteLayout Layout { get; }

    /// <summary>
    /// How the terrain is finished along the drawing (see <see cref="DraftFinish"/>). Read once per world.
    /// <see cref="RoutedRiverSource{TRoute}"/> answers <see cref="DraftFinish.Redraw"/> unless overridden.
    /// </summary>
    DraftFinish Finish { get; }

    /// <summary>
    /// Routes one region over the draft: finds the rivers whose pieces the region holds. Called once per region
    /// kept, on a drawing thread, with the drawing's rules (no questions about the terrain itself).
    /// </summary>
    /// <param name="draft">
    /// The draft, read ahead over the region and <see cref="RouteLayout.DraftMarginBlocks"/> around it, and readable
    /// anywhere beyond.
    /// </param>
    /// <param name="region">The region.</param>
    /// <returns>The region's route, any immutable object; handed back to <see cref="Draw(RiverCanvas, IReadOnlyList{RoutedRegion})"/>.</returns>
    object Route(RiverDraft draft, RouteRegion region);

    /// <summary>
    /// Draws the rivers of the routed regions around <paramref name="canvas"/> (every region within
    /// <see cref="RouteLayout.ReachBlocks"/> of it), as <see cref="IRiverInputSource.Draw"/> does.
    /// </summary>
    /// <param name="canvas">The window.</param>
    /// <param name="routes">The regions' routes, row by row.</param>
    void Draw(RiverCanvas canvas, IReadOnlyList<RoutedRegion> routes);

    /// <summary>Not called for a routed source: Terrain Diffusion calls the overload taking its routes.</summary>
    void IRiverInputSource.Draw(RiverCanvas canvas) =>
        throw new NotSupportedException($"A routed river source draws through {nameof(IRoutedRiverSource)}.Draw(canvas, routes).");
}

/// <summary>
/// How a routed river source divides the world (<see cref="IRoutedRiverSource.Layout"/>). Part of the river inputs'
/// identity: changing it changes what is drawn.
/// </summary>
/// <param name="RegionBlocks">
/// A route region's side, blocks. Regions tile the world from block (0, 0). Larger regions route fewer times with
/// more draft read each; 1024 to 4096 suits most routing.
/// </param>
/// <param name="DraftMarginBlocks">
/// How far around a region the draft is read ahead, blocks, in one batch before the route runs: reads there never
/// wait. A route may read beyond, where blocks are computed as they are first read, so the margin changes how fast a
/// region is routed, not its route: make it as far as most of the region's water comes from and goes to.
/// </param>
/// <param name="ReachBlocks">
/// How far a region's rivers may reach out of it, blocks (half a river piece's length and width, at most): a window
/// is drawn from every region within this of it.
/// </param>
/// <param name="CachedRegions">Routes kept per source; more spare routing time when the same area is drawn again.</param>
public sealed record RouteLayout(int RegionBlocks, int DraftMarginBlocks, int ReachBlocks, int CachedRegions = 64)
{
    /// <summary>The largest region side and margin accepted, blocks.</summary>
    public const int MaxBlocks = 16384;

    /// <summary>Throws if a value is out of range.</summary>
    /// <param name="sourceId">The source, for the message.</param>
    internal void Validate(string sourceId)
    {
        void Check(int value, int min, int max, string name)
        {
            if (value < min || value > max)
                throw new ArgumentOutOfRangeException(name, value,
                    $"River input source \"{sourceId}\": {name} must be within {min}..{max}.");
        }

        Check(RegionBlocks, 32, MaxBlocks, nameof(RegionBlocks));
        Check(DraftMarginBlocks, 0, MaxBlocks, nameof(DraftMarginBlocks));
        Check(ReachBlocks, 0, MaxBlocks, nameof(ReachBlocks));
        Check(CachedRegions, 1, 65536, nameof(CachedRegions));
    }

    /// <summary>
    /// The layout as text, for the identity. The margin is not part of it: it changes only how much draft is read
    /// ahead, never a route.
    /// </summary>
    internal string Identity => $"region{RegionBlocks},reach{ReachBlocks}";
}

/// <summary>One route region (<see cref="RouteLayout.RegionBlocks"/> square, tiling the world from block (0, 0)).</summary>
/// <param name="Row">The region's row: its least Z over the region side.</param>
/// <param name="Column">The region's column: its least X over the region side.</param>
/// <param name="SizeBlocks">The region's side, blocks.</param>
public readonly record struct RouteRegion(int Row, int Column, int SizeBlocks)
{
    /// <summary>The region's least X.</summary>
    public int MinBlockX => Column * SizeBlocks;

    /// <summary>The region's least Z.</summary>
    public int MinBlockZ => Row * SizeBlocks;

    /// <summary>X past the region's last column.</summary>
    public int MaxBlockX => MinBlockX + SizeBlocks;

    /// <summary>Z past the region's last row.</summary>
    public int MaxBlockZ => MinBlockZ + SizeBlocks;

    /// <summary>Whether a point (block coordinates, fractions allowed) lies in the region.</summary>
    /// <param name="x">The point's X.</param>
    /// <param name="z">The point's Z.</param>
    public bool Contains(double x, double z) => x >= MinBlockX && x < MaxBlockX && z >= MinBlockZ && z < MaxBlockZ;
}

/// <summary>A region and its route, as handed to <see cref="IRoutedRiverSource.Draw(RiverCanvas, IReadOnlyList{RoutedRegion})"/>.</summary>
/// <param name="Region">The region.</param>
/// <param name="Route">What <see cref="IRoutedRiverSource.Route"/> returned for it.</param>
public readonly record struct RoutedRegion(RouteRegion Region, object Route);
