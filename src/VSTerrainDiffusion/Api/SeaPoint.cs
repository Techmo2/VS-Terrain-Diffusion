namespace VSTerrainDiffusion.Api;

/// <summary>The sea a <see cref="SeaMap.FindNearest"/> search found.</summary>
/// <param name="X">The shore's X: the first column along the way that is sea (<see cref="SeaMap.IsSea"/>).</param>
/// <param name="Z">The shore's Z.</param>
/// <param name="Distance">Blocks from the column the search began at to the shore; 0 if it was sea already.</param>
/// <param name="Cell">
/// The sea cell the way led to: a coarse cell that is sea at its centre (<see cref="CoarseTile.IsSea"/>), water
/// beyond the shore rather than its edge.
/// </param>
public readonly record struct SeaPoint(int X, int Z, double Distance, CoarseCell Cell);
