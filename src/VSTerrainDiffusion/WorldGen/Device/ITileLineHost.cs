using VSTerrainDiffusion.Scheduling;

namespace VSTerrainDiffusion.WorldGen.Device;

/// <summary>
/// What the tile line needs from the provider that owns it: the tile database and its bookkeeping, what happens around
/// a tile made, and which consumers ask speculatively. Each member says which thread calls it; none may block.
/// </summary>
internal interface ITileLineHost
{
    /// <summary>The world's tile database, or null when it keeps none. Any thread.</summary>
    TerrainTileStore Store { get; }

    /// <summary>Tiles generated for the tile database so far, for <see cref="MissingFromStore"/>'s race rule. Any thread.</summary>
    long GeneratedForStore { get; }

    /// <summary>Whether the tile at <paramref name="key"/> is known not to be in the tile database. Device thread.</summary>
    bool IsKnownAbsent(long key);

    /// <summary>
    /// The tile at <paramref name="key"/> was not in the tile database, looked for after <paramref name="generatedBefore"/>
    /// was read, and will be made. Device thread.
    /// </summary>
    /// <param name="key">The tile.</param>
    /// <param name="generatedBefore"><see cref="GeneratedForStore"/> as it was before the lookup.</param>
    /// <param name="pregenerationOnly">Whether only pregeneration asked for it (which does not count as a leak).</param>
    void MissingFromStore(long key, long generatedBefore, bool pregenerationOnly);

    /// <summary>A tile was read back from the tile database and published. Device thread.</summary>
    void LoadedFromStore(TerrainTile tile);

    /// <summary>A tile is being made: handed to a finishing worker after its round. Device thread.</summary>
    /// <param name="key">The tile.</param>
    /// <param name="speculative">Whether only speculative requesters asked for it.</param>
    void Making(long key, bool speculative);

    /// <summary>
    /// A tile was made: write it to the tile database, count and log it, announce it. A finishing worker, before the
    /// tile is delivered; must not throw.
    /// </summary>
    /// <param name="tile">The tile.</param>
    /// <param name="current">
    /// Whether it was made under the current height mapping; one made before a change is delivered, never stored.
    /// </param>
    /// <param name="deviceMillis">Its share of its round's device time.</param>
    /// <param name="finishMillis">Its finishing time on the worker.</param>
    void Generated(TerrainTile tile, bool current, double deviceMillis, double finishMillis);

    /// <summary>Whether <paramref name="consumer"/> asks only speculatively (peeks, pregeneration). Any thread.</summary>
    bool IsSpeculative(TileConsumer consumer);

    /// <summary>Whether <paramref name="consumer"/> is pregeneration's. Any thread.</summary>
    bool IsPregeneration(TileConsumer consumer);

    /// <summary>Whether the calling thread reads speculatively now: its reads keep tiles only in the reserve. Any thread.</summary>
    bool ReadsSpeculatively { get; }
}
