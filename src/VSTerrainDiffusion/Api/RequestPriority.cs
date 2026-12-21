namespace VSTerrainDiffusion.Api;

/// <summary>
/// How soon queued terrain is wanted (<see cref="TerrainMap.ReadAsync(BlockArea, RequestPriority, System.Threading.CancellationToken)"/>).
/// Only terrain the model has to make waits on it: anything already in memory or the tile database is
/// answered as soon as it is read, whatever the priority.
/// </summary>
public enum RequestPriority
{
    /// <summary>
    /// Made in turn with the world's own chunks, nearest a player first: for terrain something is waiting
    /// on now, such as a structure being placed or a feature a player is walking towards.
    /// </summary>
    Normal,

    /// <summary>
    /// Made only when nothing nearer anyone is waiting, and kept in memory only until something else needs
    /// the room (it stays in the tile database): for terrain wanted well ahead of need, such as a map of
    /// places nobody has been yet.
    /// </summary>
    Background
}
