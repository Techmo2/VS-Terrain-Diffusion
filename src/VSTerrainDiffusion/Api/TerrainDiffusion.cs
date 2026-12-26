using System;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.WorldGen;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// Where other mods find Terrain Diffusion's model: the world it is generating (<see cref="World"/>), to
/// ask it things, and notice of worlds starting and ending. Server side only. To give the model rivers,
/// see <see cref="RiverInputs"/>.
///
/// <example>
/// <code>
/// public override void StartServerSide(ICoreServerAPI api)
/// {
///     if (api.ModLoader.IsModEnabled("vsterraindiffusion")) WatchTerrain();
/// }
///
/// // In its own method, so a server without Terrain Diffusion never loads its types.
/// private void WatchTerrain() =>
///     VSTerrainDiffusion.Api.TerrainDiffusion.WorldStarted += world =>
///         world.Ready.ContinueWith(_ => PlanHarbours(world), TaskContinuationOptions.OnlyOnRanToCompletion);
/// </code>
/// </example>
///
/// <para><b>When.</b> A world starts when its generator initialises (<c>InitWorldGenerator</c>), after
/// every mod's <c>StartServerSide</c>, before its spawn is searched for and before any chunk generates; it
/// ends when it unloads, or when its generator initialises again (<c>/wgen regen</c>), after which a new
/// one starts. Handlers run on the thread that starts or ends the world, before anything else happens
/// there, so they should be quick: start long work on a thread of its own, and never wait in one for the
/// world to be <see cref="DiffusionWorld.Ready"/>, which happens on that same thread after the handlers
/// return. Continue from it instead, as above.</para>
/// </summary>
public static class TerrainDiffusion
{
    /// <summary>
    /// What the routing surface (<see cref="DiffusionWorld.Routing"/>) and its rainfall are made by: changes
    /// whenever a version of this mod, or the rainfall mapping in its config, changes where water routed over
    /// them runs. Readable before any world starts, since a river input source's
    /// <see cref="IRiverInputSource.Identity"/> is read as a world's terrain store opens, before
    /// <see cref="World"/> is set. The world's models and settings are not in it; Terrain Diffusion keeps its
    /// stored terrain by those itself.
    /// </summary>
    public static string RoutingIdentity =>
        $"{RoutingSurface.Identity}+{RoutingClimate.IdentityFor(RainfallScale.FromConfig(DiffusionConfig.Instance.WorldGen))}";

    /// <summary>Guards the world and the handlers' snapshot.</summary>
    private static readonly object Gate = new();

    /// <summary>The world being generated, or null.</summary>
    private static volatile DiffusionWorld _world;

    /// <summary>The server log, for handlers that throw.</summary>
    private static ILogger _logger;

    /// <summary>
    /// The world Terrain Diffusion is generating, or null when it is generating none (the mod is off for
    /// this world, or no world is loaded).
    /// </summary>
    public static DiffusionWorld World => _world;

    /// <summary>
    /// Raised when a world starts (see the class remarks), with <see cref="World"/> already set to it. A
    /// mod that subscribes later should look at <see cref="World"/> too: a world already started is not
    /// announced again.
    /// </summary>
    public static event Action<DiffusionWorld> WorldStarted;

    /// <summary>
    /// Raised when a world ends, with <see cref="World"/> already null. Anything asked of it from here on
    /// throws <see cref="ObjectDisposedException"/>.
    /// </summary>
    public static event Action<DiffusionWorld> WorldEnded;

    /// <summary>Makes a world the current one and announces it.</summary>
    /// <param name="world">The world.</param>
    /// <param name="logger">The server log.</param>
    internal static void Start(DiffusionWorld world, ILogger logger)
    {
        Action<DiffusionWorld> handlers;
        lock (Gate)
        {
            _logger = logger;
            _world = world;
            handlers = WorldStarted;
        }
        Raise(handlers, world, nameof(WorldStarted));
    }

    /// <summary>Ends the current world, if any, and announces it.</summary>
    internal static void End()
    {
        DiffusionWorld world;
        Action<DiffusionWorld> handlers;
        lock (Gate)
        {
            world = _world;
            _world = null;
            handlers = WorldEnded;
        }
        if (world == null) return;
        world.End();
        Raise(handlers, world, nameof(WorldEnded));
    }

    /// <summary>
    /// Ends the current world and forgets every handler, for a server shutting down: the next server's
    /// mods subscribe afresh, and the old ones are not kept alive by the subscription.
    /// </summary>
    internal static void Clear()
    {
        End();
        lock (Gate)
        {
            WorldStarted = null;
            WorldEnded = null;
            _logger = null;
        }
    }

    /// <summary>Calls every handler, logging any that throws rather than letting it stop the world.</summary>
    private static void Raise(Action<DiffusionWorld> handlers, DiffusionWorld world, string name)
    {
        if (handlers == null) return;
        foreach (Delegate handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<DiffusionWorld>)handler)(world);
            }
            catch (Exception e)
            {
                _logger?.Error("[{0}] A {1} handler ({2}.{3}) failed: {4}", DiffusionPaths.ModId, name,
                    handler.Method.DeclaringType?.FullName, handler.Method.Name, e);
            }
        }
    }
}
