using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The behaviour of river water with a current (<c>vsterraindiffusion:riverwater-*</c>): a source that
/// fills holes opened beside or below it, and never changes itself.
/// </summary>
/// <remarks>
/// <para>Vanilla's spreading water evens the flow direction of any water block next to a change, and that
/// would spread through a river and leave it still. River water instead fills an opening itself:</para>
/// <list type="bullet">
/// <item><b>Inside the river</b> (river water under it, or full water on at least <see cref="HealSides"/> sides, river water or the
/// still water along its edges, standing on water or ground), with river water, the way vanilla lakes
/// heal a hole with source water. Vanilla
/// water there would sink through the river: vanilla lets ordinary water replace faster-flowing water
/// below it.</item>
/// <item><b>Elsewhere</b>, with one flowing block of vanilla water at level 6, which is told to update.
/// It sees the river water around it as sources (same liquid, level 7), so dug channels flood as
/// they would from vanilla still water.</item>
/// </list>
/// </remarks>
public sealed class RiverWaterSource : BlockBehavior
{
    /// <summary>The code it is registered under.</summary>
    public const string Code = "TerrainDiffusionRiverWaterSource";

    /// <summary>Solid blocks at least this replaceable let water in, as vanilla's spreading water uses.</summary>
    private const int ReplaceableThreshold = 5000;

    /// <summary>Level of the vanilla water put into an opening: one below a source, as vanilla spreads.</summary>
    private const int SpreadLevel = 6;

    /// <summary>Code path every river water block starts with.</summary>
    private const string RiverWaterPrefix = "riverwater-";

    /// <summary>Fewest sides of full water that make an opening part of the river.</summary>
    private const int HealSides = 2;

    /// <summary>Creates the behaviour for a block type.</summary>
    /// <param name="block">The river water block.</param>
    public RiverWaterSource(Block block) : base(block)
    {
    }

    /// <summary>Fills an opening beside or below the river water.</summary>
    /// <param name="world">The world.</param>
    /// <param name="pos">The river water block.</param>
    /// <param name="neibpos">The neighbour that changed.</param>
    /// <param name="handling">Left as it is: other behaviours may still act.</param>
    public override void OnNeighbourBlockChange(IWorldAccessor world, BlockPos pos, BlockPos neibpos, ref EnumHandling handling)
    {
        if (world.Side != EnumAppSide.Server || neibpos.Y > pos.Y) return;

        IBlockAccessor blocks = world.BlockAccessor;
        if (blocks.GetBlock(neibpos, BlockLayersAccess.Fluid).IsLiquid()) return;

        Block solid = blocks.GetBlock(neibpos, BlockLayersAccess.Solid);
        if (solid.Replaceable < ReplaceableThreshold) return;

        BlockFacing towards = BlockFacing.FromVector(neibpos.X - pos.X, neibpos.Y - pos.Y, neibpos.Z - pos.Z);
        if (towards == null) return;
        if (solid.GetLiquidBarrierHeightOnSide(towards.Opposite, neibpos) >= 1f) return;
        if (blocks.GetBlock(pos, BlockLayersAccess.Solid).GetLiquidBarrierHeightOnSide(towards, pos) >= 1f) return;

        if (InsideRiver(blocks, neibpos))
        {
            blocks.SetBlock(block.BlockId, neibpos, BlockLayersAccess.Fluid);
            return;
        }

        string flow = towards == BlockFacing.DOWN ? "d" : towards.Code[0].ToString();
        Block water = world.GetBlock(new AssetLocation("game", $"water-{flow}-{SpreadLevel}"));
        if (water == null) return;

        blocks.SetBlock(water.BlockId, neibpos, BlockLayersAccess.Fluid);
        water.OnNeighbourBlockChange(world, neibpos, pos);
    }

    /// <summary>
    /// Whether an opening is part of the river: river water under it, or full water (river water, or
    /// vanilla's still water along its edges) on at least <see cref="HealSides"/> of its sides and water
    /// or a solid top under it.
    /// </summary>
    /// <remarks>
    /// A hole in the surface where the river steps down a block has water on one side only. Vanilla
    /// water put there would sink through the river below it, so river water under an opening alone
    /// makes it the river's.
    /// </remarks>
    private static bool InsideRiver(IBlockAccessor blocks, BlockPos pos)
    {
        BlockPos below = pos.DownCopy();
        Block under = blocks.GetBlock(below, BlockLayersAccess.Fluid);
        if (under.Code?.Domain == DiffusionPaths.ModId && under.Code.Path.StartsWith(RiverWaterPrefix)) return true;

        int sides = 0;
        foreach (BlockFacing facing in BlockFacing.HORIZONTALS)
        {
            BlockPos side = pos.AddCopy(facing);
            Block water = blocks.GetBlock(side, BlockLayersAccess.Fluid);
            if (water.LiquidCode == "water" && water.LiquidLevel == 7) sides++;
        }
        if (sides < HealSides) return false;

        return under.IsLiquid()
               || blocks.GetBlock(below, BlockLayersAccess.Solid).GetLiquidBarrierHeightOnSide(BlockFacing.UP, below) >= 1f;
    }
}
