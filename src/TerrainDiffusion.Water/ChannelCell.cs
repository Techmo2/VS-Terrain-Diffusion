namespace TerrainDiffusion.Water;

/// <summary>
/// A cell of a channel whose course and water are decided outside the graph: a trunk river routed from a coarser
/// model of the world's drainage (progressive refinement). It is given with its tile
/// (<see cref="RiverGraph.AddTiles"/>).
/// </summary>
/// <remarks>
/// <para>To the graph a channel cell is fixed water:</para>
/// <list type="bullet">
/// <item><description><b>Levels.</b> It is an outlet, like the sea: the cell's own height (the channel's water
/// surface: the caller passes the carved height) is its level, and the lakes and land around it fill only to
/// their spill into it. So a lake beside a trunk river drains into the river, without waiting for the way from
/// the river to the sea to be generated.</description></item>
/// <item><description><b>Flow.</b> It is decided at once: its <see cref="Direction"/>, <see cref="Discharge"/> and
/// <see cref="RiverFlow"/> are as given. Water stepping into it from other cells is part of what it carries
/// already (the coarse drainage counted it), so it adds nothing. Its water goes on into the cell it steps into:
/// another channel cell, the sea, or (where a channel ends on land) an ordinary cell, which then carries it.</description></item>
/// </list>
/// <para>The graph's water is the same in any arrival order as long as each tile always comes with the same
/// channel cells.</para>
/// </remarks>
/// <param name="Cell">The cell, row-major within its tile.</param>
/// <param name="Direction">Its direction code 0-7 (<see cref="Grid.D8"/>): the step to the next cell of the
/// channel, which may lie in a neighbouring tile.</param>
/// <param name="Discharge">Its discharge in cells upstream (capped by the graph's
/// <see cref="RiverGraphSettings.DischargeCap"/>), as <see cref="TileWater.Discharge"/>.</param>
/// <param name="RiverFlow">The runoff of its whole basin, in the units of the tiles' runoff
/// (<see cref="TileWater.RiverFlow"/>).</param>
public readonly record struct ChannelCell(int Cell, sbyte Direction, float Discharge, float RiverFlow);
