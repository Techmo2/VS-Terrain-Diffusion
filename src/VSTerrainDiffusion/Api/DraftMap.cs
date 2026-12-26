using System;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Pipeline;
using VSTerrainDiffusion.WorldGen;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// The model's draft of the terrain, anywhere in the world: the ground routed river input sources route their
/// rivers on (<see cref="IRoutedRiverSource"/>), for the code that must agree with a route but runs outside the
/// drawing. A rivers mod that routes on the draft and then builds its own water as chunks generate reads the
/// draft here, so the levels it builds are the levels it routed, and so the levels the model made the valleys for.
///
/// <para><b>The same draft.</b> What <see cref="RiverDraft"/> gives a route, bit for bit, at every column it covers
/// (<see cref="DraftGrid"/>): the base model's first latent step, made without rivers, its elevation at latent
/// resolution (<see cref="BlocksPerPixel"/> blocks) interpolated between pixel centres. It never depends on a
/// drawing, a finish, or the order questions arrive in.</para>
///
/// <para><b>Where it may be asked.</b> Anywhere, drawings included: the draft depends on no drawing. Block heights
/// wait for the world to be <see cref="DiffusionWorld.Ready"/>.</para>
///
/// <para><b>Cost.</b> The draft is kept in blocks of <see cref="WorldPipeline.DraftBlockPixels"/> latent pixels
/// (1536 blocks at scale 3), shared with routing; a read from a kept block takes no lock in the common case. A block
/// not kept runs the model's first step, blocking the calling thread: it waits its turn on the device as a tile at
/// that place would (inside a drawing, as the window drawn would), unless the tile holding the device waits on the
/// caller and runs it first. Ask from world generation, a drawing, or a thread of your own, never the server's main
/// thread.</para>
///
/// <para>Thread safe.</para>
/// </summary>
public sealed class DraftMap
{
    /// <summary>What reading elevation needs: nothing a drawing or the world's setup holds back.</summary>
    private const QueryNeeds ElevationNeeds = QueryNeeds.Nothing;

    /// <summary>What reading block heights needs: a settled metre-to-block mapping.</summary>
    private const QueryNeeds BlockNeeds = QueryNeeds.ReadyWorld;

    /// <summary>The world it belongs to.</summary>
    private readonly DiffusionWorld _world;

    /// <summary>A world's draft.</summary>
    /// <param name="world">The world.</param>
    internal DraftMap(DiffusionWorld world)
    {
        _world = world;
    }

    /// <summary>
    /// Whether the world has a draft: its base model reads rivers. Without one, every read throws
    /// <see cref="InvalidOperationException"/>.
    /// </summary>
    public bool Exists => _world.Admit(QueryNeeds.Nothing, "The draft").HasDraft;

    /// <summary>Blocks along one of the draft's pixels: its resolution.</summary>
    public int BlocksPerPixel
    {
        get
        {
            TerrainDiffusionProvider provider = _world.Admit(QueryNeeds.Nothing, "The draft");
            return provider.LatentCompression * provider.Settings.Scale;
        }
    }

    /// <summary>
    /// The draft's elevation at a column, metres above sea level (negative offshore); the same as
    /// <see cref="RiverDraft.ElevationAt"/> gives a route.
    /// </summary>
    /// <param name="blockX">The column's X.</param>
    /// <param name="blockZ">The column's Z.</param>
    /// <exception cref="InvalidOperationException">The world has no draft.</exception>
    /// <exception cref="TerrainQueryException">The model failed.</exception>
    public float ElevationAt(int blockX, int blockZ) =>
        Elevation(_world.Admit(ElevationNeeds, "The draft"), blockX, blockZ);

    /// <summary>
    /// The draft's height at a column as a block Y: the top solid block the column would have if the terrain were the
    /// draft; the same as <see cref="RiverDraft.BlockYAt"/> gives a route.
    /// </summary>
    /// <param name="blockX">The column's X.</param>
    /// <param name="blockZ">The column's Z.</param>
    /// <exception cref="InvalidOperationException">Asked before the world is ready, or the world has no draft.</exception>
    /// <exception cref="TerrainQueryException">The model failed.</exception>
    public int BlockYAt(int blockX, int blockZ)
    {
        TerrainDiffusionProvider provider = _world.Admit(BlockNeeds, "The draft's block heights");
        return provider.Settings.ElevationToBlockY(Elevation(provider, blockX, blockZ));
    }

    /// <summary><see cref="BlockYAt"/> before it is cut to a whole block.</summary>
    /// <param name="blockX">The column's X.</param>
    /// <param name="blockZ">The column's Z.</param>
    /// <exception cref="InvalidOperationException">Asked before the world is ready, or the world has no draft.</exception>
    /// <exception cref="TerrainQueryException">The model failed.</exception>
    public double ExactBlockYAt(int blockX, int blockZ)
    {
        TerrainDiffusionProvider provider = _world.Admit(BlockNeeds, "The draft's block heights");
        return provider.Settings.ElevationToBlockYExact(Elevation(provider, blockX, blockZ));
    }

    /// <summary>The elevation at a column, from the four draft pixels around its centre (<see cref="DraftGrid"/>).</summary>
    private float Elevation(TerrainDiffusionProvider provider, int blockX, int blockZ)
    {
        if (!provider.HasDraft)
            throw new InvalidOperationException("This world has no draft: its base model reads no rivers.");

        try
        {
            return DraftGrid.Sample(provider.Settings, provider.LatentCompression, provider.DraftBlock, blockX, blockZ);
        }
        catch (Exception e) when (DiffusionWorld.IsFailure(e))
        {
            throw _world.Failure($"The draft at ({blockX}, {blockZ})", e);
        }
    }
}
