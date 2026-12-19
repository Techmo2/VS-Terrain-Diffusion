namespace VSTerrainDiffusion.Core;

/// <summary>
/// The build switch for this mod's own rivers, which no world setting or config file can turn back on.
///
/// <para>
/// "Our rivers" are the two river systems this mod routes itself:
/// <list type="bullet">
/// <item><b>river routing</b>: rivers routed on the model's own draft or on the coarse map, with their
/// curves, levels and valley shaping (<c>Pipeline/Rivers/</c>, <see cref="Pipeline.Rivers.StreamField"/>),
/// which used to be what the river base models were steered along;</item>
/// <item><b>the water solver's rivers</b>: its valley streams, trunk rivers and river banks
/// (<see cref="WorldGen.WorldWater"/> with a <see cref="RiverMode"/> other than Off).</item>
/// </list>
/// The river base models themselves (<see cref="Pipeline.BaseModelSpec.RiversFp16"/>,
/// <see cref="Pipeline.BaseModelSpec.RiverAwareFp16"/>) are not switched off: with our routing gone they read
/// the rivers other mods draw for them (<see cref="Api.RiverInputs"/>: Rivers' network, Watersheds'
/// streams, any mod's own). Other mods' rivers and the work this mod does for them
/// (<see cref="WorldGen.RiversCompat"/>, <see cref="WorldGen.WatershedsCompat"/>) are not ours either. Lakes stay.
/// </para>
/// <para>
/// Switched off on 2026-12-16, so that nothing which goes wrong in a world can be put down to them.
/// While off:
/// <list type="bullet">
/// <item>nothing is routed: a river base model is steered along the river input sources' drawing alone,
/// and with no source it is told nothing;</item>
/// <item>new worlds default to <see cref="Pipeline.BaseModelSpec.OriginalFp16"/>
/// (<see cref="Pipeline.BaseModelSpec.NewWorldDefault"/> and <c>worldconfig.json</c>);</item>
/// <item>the water solver makes lakes only, as it does when Rivers is installed.</item>
/// </list>
/// Chunks a world has already generated keep whatever rivers they were made with: only a new world is
/// certain to have none. To switch them back on, set <see cref="Enabled"/> to true and put
/// <c>rivers-fp16</c> back as <c>terraindiffusionBaseModel</c>'s default in <c>worldconfig.json</c>; the
/// river models are then steered along our routing again, and river input sources are not asked.
/// </para>
/// </summary>
public static class OwnRivers
{
    /// <summary>
    /// Whether this mod's own rivers exist in this build. A static field rather than a constant, so the code
    /// behind it still compiles without unreachable-code warnings and comes back by changing this one value.
    /// </summary>
    public static readonly bool Enabled = false;

    /// <summary>The log line a world is given while they are off.</summary>
    public const string OffNotice =
        "This mod's own rivers are switched off in this build (Core/OwnRivers.cs): no river routing or " +
        "valley shaping, and the water solver makes lakes only. A river base model reads the rivers other " +
        "mods draw for it (river inputs).";
}
