namespace VSTerrainDiffusion.Api;

/// <summary>
/// Something that knows where a world's rivers run, and draws them for Terrain Diffusion's model so the
/// terrain is generated around them: valleys where the rivers are, at the levels they flow at.
///
/// <para><b>Who reads the drawing.</b> Only a base model that takes rivers as inputs (the world's "Base
/// model" setting: <c>riveraware-fp16</c>). With any other base model sources are still registered but
/// never asked to draw.</para>
///
/// <para><b>How to provide one.</b> Implement this and pass it to <see cref="RiverInputs.Register"/> from
/// your mod's <c>StartServerSide</c>, or anywhere before the world's generator initialises
/// (<c>InitWorldGenerator</c>). The set of sources is fixed for a world when its generator
/// initialises; one registered later takes effect at the next world load.</para>
///
/// <para><b>The rules a source must keep.</b></para>
/// <list type="bullet">
/// <item><b>Deterministic.</b> The same area must get the same drawing every time it is asked for, in
/// any order and on any thread, or the terrain will seam where two drawings of one place disagree. The
/// model's tiles are stored in the world's tile database and never regenerated, so a drawing that
/// changes later only shows up in tiles made after the change.</item>
/// <item><b>Thread safe.</b> <see cref="Draw"/> is called from world generation threads. One canvas is
/// drawn by one thread at a time, but a source's own state may be read from several. A source may paint
/// one canvas from threads of its own, provided no two of them paint the same pixel.</item>
/// <item><b>Independent of the terrain it shapes.</b> The terrain is waiting for the drawing, so a source
/// must not ask about it while drawing: not <see cref="DiffusionWorld.Terrain"/> or
/// <see cref="DiffusionWorld.Climate"/> (which throw <see cref="System.InvalidOperationException"/> if it
/// does), nor anything built on the terrain, such as the world's block heights, which would wait for ever.
/// Route over <see cref="DiffusionWorld.Coarse"/>, <see cref="DiffusionWorld.Sea"/> and
/// <see cref="DiffusionWorld.Routing"/> (from <see cref="TerrainDiffusion.World"/>), which never wait on a
/// drawing, or over something of your own: a map, a noise field, the world's ocean map. The same holds
/// for anything the drawing waits on, such as a river network built on threads of the source's own. To
/// route on the model's own terrain, implement <see cref="IRoutedRiverSource"/>: it is handed the model's
/// draft, which never waits on a drawing.</item>
/// <item><b>Identified.</b> <see cref="Identity"/> must change whenever what the source draws changes
/// (its version, its settings), because it is part of the fingerprint the world's tile database is
/// kept under: changing it regenerates the world's stored terrain rather than seaming new tiles
/// against old ones.</item>
/// </list>
/// </summary>
public interface IRiverInputSource
{
    /// <summary>
    /// A short name unique among sources, such as <c>"rivers"</c> or <c>"mymod:canals"</c>. Registering a
    /// second source with the same id replaces the first. Shown in the server log and <c>/tdiff status</c>.
    /// </summary>
    string Id { get; }

    /// <summary>
    /// Everything that changes what this source draws, as text: its version and any settings that move
    /// or resize its rivers. Part of the tile database's fingerprint (see the interface's remarks).
    /// </summary>
    string Identity { get; }

    /// <summary>
    /// Draws the rivers in <paramref name="canvas"/>'s area (and only there: anything drawn outside it
    /// is clipped). Called once per area the model generates, before the model runs there.
    /// </summary>
    /// <param name="canvas">The area, in world blocks, and the means to draw on it.</param>
    void Draw(RiverCanvas canvas);
}
