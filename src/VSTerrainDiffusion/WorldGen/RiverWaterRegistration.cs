using Vintagestory.API.Common;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Registers the river water block's behaviour on both sides, before block types load, so
/// <c>vsterraindiffusion:riverwater-*</c> resolves on the server and on clients.
/// </summary>
public sealed class RiverWaterRegistration : ModSystem
{
    /// <inheritdoc/>
    public override bool ShouldLoad(EnumAppSide side) => true;

    /// <inheritdoc/>
    public override void Start(ICoreAPI api) =>
        api.RegisterBlockBehaviorClass(RiverWaterSource.Code, typeof(RiverWaterSource));
}
