using System.Collections.Generic;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// A routed river source with routes of one type (<see cref="IRoutedRiverSource"/>): derive from this to route and
/// draw with <typeparamref name="TRoute"/> rather than <see cref="object"/>.
/// </summary>
/// <typeparam name="TRoute">What a region's route is; immutable.</typeparam>
public abstract class RoutedRiverSource<TRoute> : IRoutedRiverSource
{
    /// <inheritdoc/>
    public abstract string Id { get; }

    /// <inheritdoc/>
    public abstract string Identity { get; }

    /// <inheritdoc/>
    public abstract RouteLayout Layout { get; }

    /// <summary>
    /// How the terrain is finished along the drawing; see <see cref="IRoutedRiverSource.Finish"/>.
    /// <see cref="DraftFinish.Redraw"/> unless overridden.
    /// </summary>
    public virtual DraftFinish Finish => DraftFinish.Redraw;

    /// <summary>Routes one region over the draft; see <see cref="IRoutedRiverSource.Route"/>.</summary>
    /// <param name="draft">The draft over the region and its margin.</param>
    /// <param name="region">The region.</param>
    public abstract TRoute Route(RiverDraft draft, RouteRegion region);

    /// <summary>Draws the routes of the regions around a window; see <see cref="IRoutedRiverSource.Draw(RiverCanvas, IReadOnlyList{RoutedRegion})"/>.</summary>
    /// <param name="canvas">The window.</param>
    /// <param name="routes">Each region and its route, row by row.</param>
    public abstract void Draw(RiverCanvas canvas, IReadOnlyList<(RouteRegion Region, TRoute Route)> routes);

    /// <inheritdoc/>
    object IRoutedRiverSource.Route(RiverDraft draft, RouteRegion region) => Route(draft, region);

    /// <inheritdoc/>
    void IRoutedRiverSource.Draw(RiverCanvas canvas, IReadOnlyList<RoutedRegion> routes)
    {
        var typed = new (RouteRegion, TRoute)[routes.Count];
        for (int i = 0; i < typed.Length; i++) typed[i] = (routes[i].Region, (TRoute)routes[i].Route);
        Draw(canvas, typed);
    }
}
