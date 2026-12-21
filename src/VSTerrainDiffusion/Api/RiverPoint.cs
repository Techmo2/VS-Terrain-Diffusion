namespace VSTerrainDiffusion.Api;

/// <summary>
/// A point on a river's course, for <see cref="RiverCanvas.DrawSegment"/> and
/// <see cref="RiverCanvas.DrawPath"/>.
/// </summary>
/// <param name="X">World block X of the river's centre line.</param>
/// <param name="Z">World block Z of the river's centre line.</param>
/// <param name="WidthBlocks">
/// The river's width here, in blocks from bank to bank. Between two points the width changes linearly.
/// The model is told the river's size as a Strahler order worked out from this
/// (<see cref="RiverCanvas.OrderForWidth"/>), unless <paramref name="Order"/> says otherwise.
/// </param>
/// <param name="LevelMetres">
/// The water's surface here, in the model's metres (0 is sea level; <see cref="RiverCanvas.ElevationOfBlockY"/>
/// converts a block height), or NaN to leave the level to the model. Between two points the level changes
/// linearly; where one of them has none, neither does the segment.
/// </param>
/// <param name="Order">
/// The river's Strahler order here, overriding the one its width gives; 0 to use the width. Orders below
/// <see cref="RiverCanvas.MinOrder"/> are drawn at that order: the model was never shown smaller streams.
/// </param>
public readonly record struct RiverPoint(double X, double Z, float WidthBlocks, float LevelMetres = float.NaN, int Order = 0);
