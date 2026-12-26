using System.Collections.Generic;
using VSTerrainDiffusion.Scheduling;

namespace VSTerrainDiffusion.WorldGen.Device;

/// <summary>What a tile not yet made is waiting for, before it can join a round.</summary>
internal enum TileStage
{
    /// <summary>Just asked for.</summary>
    New,

    /// <summary>Being looked for in the tile database.</summary>
    Loading,

    /// <summary>Waiting for the river windows it is steered by to be drawn.</summary>
    Drawing,

    /// <summary>Has everything it needs: in its consumers' queues.</summary>
    Ready,
}

/// <summary>
/// One terrain tile someone has asked for and nobody has been given yet (<see cref="PendingProduct{TResult}"/>), with
/// what the tile line keeps about it on the way: where it is in loading and drawing, the river windows it holds, and
/// the state of the world it is made under. Device thread only, but for what the base class hands to its finishing
/// worker.
/// </summary>
internal sealed class TileProduct : PendingProduct<TerrainTile>, IAwaitsDrawings
{
    /// <summary>The tile at <paramref name="key"/> (<see cref="TileLine.KeyOf"/>).</summary>
    public TileProduct(long key) : base(key) { }

    /// <summary>The tile's X among tiles.</summary>
    public int TileX => (int)(Key >> 32);

    /// <summary>The tile's Z among tiles.</summary>
    public int TileZ => (int)Key;

    /// <summary>What it is waiting for.</summary>
    public TileStage Stage { get; set; }

    /// <inheritdoc/>
    public HashSet<RiverInputDrawing.Entry> HeldWindows { get; } = new();

    /// <inheritdoc/>
    public int MissingDrawings { get; set; }

    /// <inheritdoc/>
    IReadOnlyList<(TileConsumer Consumer, long Urgency)> IAwaitsDrawings.Askers => Askers;

    /// <summary>
    /// The tile line's <see cref="TileLine.Epoch"/> the tile is being made under: a tile made under an older one (the
    /// height mapping has changed since) is delivered to those who asked before, never published.
    /// </summary>
    public int Epoch { get; set; }
}
