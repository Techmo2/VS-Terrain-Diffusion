using System;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// What a question to a <see cref="DiffusionWorld"/> needs before it can be answered: the two rules that
/// sort the API into what may be asked from anywhere and what may not (<see cref="DiffusionWorld.Admit"/>).
/// </summary>
[Flags]
internal enum QueryNeeds
{
    /// <summary>
    /// Answered from what no river drawing changes (the coarse map, the sea, the routing ground), without
    /// the inference scheduler: may be asked from anywhere, river drawing included.
    /// </summary>
    Nothing = 0,

    /// <summary>
    /// Answered from the terrain as built, which waits for the rivers other mods draw: never from inside
    /// a drawing (<see cref="DrawingGuard"/>).
    /// </summary>
    BuiltTerrain = 1,

    /// <summary>
    /// Answered in block heights, or makes terrain that keeps them: only once the world is set up and its
    /// metre-to-block mapping final (<see cref="DiffusionWorld.Ready"/>).
    /// </summary>
    ReadyWorld = 2
}
