namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// A river input source of this mod's own that has something to say about its drawing in
/// <c>/tdiff status</c> (what it keeps, how often that saved work). Internal: the public river input API
/// (<see cref="Api.IRiverInputSource"/>) does not ask other mods for it.
/// </summary>
internal interface IReportsDrawingStatus
{
    /// <summary>A short clause for the river inputs' status line.</summary>
    string DrawingStatus { get; }
}
