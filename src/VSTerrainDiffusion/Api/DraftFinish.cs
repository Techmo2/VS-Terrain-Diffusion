namespace VSTerrainDiffusion.Api;

/// <summary>
/// How the terrain is finished along a routed source's rivers, the workflow's last step
/// (<see cref="IRoutedRiverSource.Finish"/>). The source chooses, so it tunes its widths and levels against one
/// behaviour rather than every one a player could configure.
///
/// <para><b>Several routed sources.</b> A world finishes one way for every source: <see cref="Redraw"/> if any active
/// routed source asks for it, else <see cref="Refine"/>. The draft, and so every route, is the same either way.</para>
/// </summary>
public enum DraftFinish
{
    /// <summary>
    /// Both latent steps run again from the draft's noise, steered along the drawing: three base-model runs per
    /// window. The valleys are shaped from the first step, so they are the deepest and best formed.
    /// </summary>
    Redraw,

    /// <summary>
    /// The draft is kept as the first latent step and only the second is steered along the drawing: two base-model
    /// runs per window, as for a world without a draft. Cheaper; the valleys are only finished by the second step, so
    /// they are shallower.
    /// </summary>
    Refine
}
