using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// The river input sources one world was given (<see cref="RiverInputs"/>), fixed for as long as its
/// generator runs, in the order they draw. Only Terrain Diffusion makes one.
/// </summary>
public sealed class RiverInputSet
{
    /// <summary>
    /// The version of how drawings become the model's input (the canvas's grid, margin, corridor, the
    /// width-to-order rule, the levels over the sea). Part of <see cref="Identity"/>: changing any of them
    /// regenerates stored tiles.
    /// <list type="bullet">
    /// <item>draw1: first.</item>
    /// <item>draw2: rivers drawn over the coarse sea lowered to its seabed (WorldGen.SeabedLevels).</item>
    /// </list>
    /// </summary>
    private const string DrawingVersion = "draw2";

    /// <summary>The sources, in id order.</summary>
    public readonly IReadOnlyList<IRiverInputSource> Sources;

    /// <summary>Wraps a world's sources.</summary>
    /// <param name="sources">The sources, in id order.</param>
    internal RiverInputSet(IReadOnlyList<IRiverInputSource> sources)
    {
        Sources = sources;
    }

    /// <summary>Whether the world has any source at all.</summary>
    public bool IsEmpty => Sources.Count == 0;

    /// <summary>The sources' ids, in order.</summary>
    public IReadOnlyList<string> Ids => Sources.Select(source => source.Id).ToArray();

    /// <summary>Whether a source is one of these.</summary>
    /// <param name="source">The source.</param>
    public bool Contains(IRiverInputSource source) => Sources.Contains(source);

    /// <summary>
    /// Whether one of the sources is <paramref name="id"/>'s, the way a built-in source is looked for.
    /// </summary>
    /// <param name="id">A source id.</param>
    public bool Has(string id) => Sources.Any(source => source.Id == id);

    /// <summary>
    /// What the drawing is made of, for the tile database's fingerprint: the drawing rules and every
    /// source's id and identity. A source whose identity cannot be read is named as such, rather than
    /// failing the world.
    /// </summary>
    public string Identity
    {
        get
        {
            IEnumerable<string> parts = Sources.Select(source => $"{source.Id}={SafeIdentity(source)}{SafeLayout(source)}");
            // Routed on the draft, the draft is what the routed sources' rivers follow, and the finish decides
            // which latent steps every source's drawing steers.
            DraftFinish? finish = Finish;
            string workflow = finish is { } f ? $":{Pipeline.WorldPipeline.DraftIdentity(f)}" : "";
            return string.Create(CultureInfo.InvariantCulture,
                $"inputs:{DrawingVersion}:min{RiverCanvas.MinOrder}:w{RiverCanvas.MinOrderWidthMetres:R}:" +
                $"corridor{RiverCanvas.DefaultCorridorPixels}:margin{RiverCanvas.MarginPixels}{workflow}[{string.Join(",", parts)}]");
        }
    }

    /// <summary>
    /// Whether a source routes on the model's draft (<see cref="IRoutedRiverSource"/>), so the world runs the
    /// draft workflow: draft, route, draw, finalize.
    /// </summary>
    public bool IsDraftRouted => Sources.Any(source => source is IRoutedRiverSource);

    /// <summary>
    /// How the world finishes the terrain along its drawing: null without a routed source; otherwise
    /// <see cref="DraftFinish.Redraw"/> if any routed source asks for it, else <see cref="DraftFinish.Refine"/>. A
    /// finish that cannot be read counts as <see cref="DraftFinish.Redraw"/>.
    /// </summary>
    public DraftFinish? Finish
    {
        get
        {
            DraftFinish? finish = null;
            foreach (IRiverInputSource source in Sources)
            {
                if (source is not IRoutedRiverSource routed) continue;
                if (SafeFinish(routed) == DraftFinish.Redraw) return DraftFinish.Redraw;
                finish = DraftFinish.Refine;
            }
            return finish;
        }
    }

    /// <summary>A routed source's finish, or <see cref="DraftFinish.Redraw"/> when reading it throws.</summary>
    private static DraftFinish SafeFinish(IRoutedRiverSource source)
    {
        try
        {
            return source.Finish;
        }
        catch (Exception)
        {
            return DraftFinish.Redraw;
        }
    }

    /// <summary>A routed source's layout for the identity ("/" and the layout); empty for other sources or an unreadable one.</summary>
    private static string SafeLayout(IRiverInputSource source)
    {
        try
        {
            return source is IRoutedRiverSource routed && routed.Layout != null ? "/" + routed.Layout.Identity : "";
        }
        catch (Exception)
        {
            return "/unreadable";
        }
    }

    /// <summary>A source's identity, or a stand-in when reading it throws.</summary>
    private static string SafeIdentity(IRiverInputSource source)
    {
        try
        {
            return source.Identity ?? "";
        }
        catch (Exception)
        {
            return "unreadable";
        }
    }

    /// <inheritdoc/>
    public override string ToString() => IsEmpty ? "none" : string.Join(", ", Ids);
}
