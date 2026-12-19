using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// Where other mods give Terrain Diffusion's model their rivers: the registry of
/// <see cref="IRiverInputSource"/>s. Server side only.
///
/// <example>
/// <code>
/// public override void StartServerSide(ICoreServerAPI api)
/// {
///     if (api.ModLoader.IsModEnabled("vsterraindiffusion")) RegisterRivers();
/// }
///
/// // In its own method, so a server without Terrain Diffusion never loads its types.
/// private void RegisterRivers() => VSTerrainDiffusion.Api.RiverInputs.Register(new MyCanals());
/// </code>
/// </example>
///
/// Terrain Diffusion registers its own sources the same way: Rivers' network (<c>"rivers"</c>) and
/// Algernon's Watersheds' streams (<c>"watersheds"</c>), each when that mod is loaded.
///
/// <para><b>When it applies.</b> A world's sources are fixed when its generator initialises
/// (<c>InitWorldGenerator</c>), after every mod's <c>StartServerSide</c>, so registering there is always in
/// time. A source registered later is kept for the next world load, and the log says so. Sources are
/// asked in order of their ids, so the drawing never depends on the order mods happened to load in.</para>
/// </summary>
public static class RiverInputs
{
    /// <summary>Guards everything below.</summary>
    private static readonly object Gate = new();

    /// <summary>The registered sources by id, in id order.</summary>
    private static readonly SortedDictionary<string, IRiverInputSource> Sources = new(StringComparer.Ordinal);

    /// <summary>The running world's sources, or null when no world is generating.</summary>
    private static RiverInputSet _world;

    /// <summary>The server log, once a world has initialised, for registrations that come too late.</summary>
    private static ILogger _logger;

    /// <summary>
    /// Adds a source, replacing any with the same <see cref="IRiverInputSource.Id"/>. Takes effect for a
    /// world whose generator has not initialised yet (see the class remarks).
    /// </summary>
    /// <param name="source">The source.</param>
    /// <exception cref="ArgumentException">The source has no id.</exception>
    public static void Register(IRiverInputSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (string.IsNullOrWhiteSpace(source.Id)) throw new ArgumentException("A river input source needs an id", nameof(source));

        lock (Gate)
        {
            Sources[source.Id] = source;
            if (_world == null || _world.Contains(source)) return;
            _logger?.Warning(
                "[{0}] River input source \"{1}\" was registered after this world's generator initialised; it " +
                "takes effect at the next world load.", DiffusionPaths.ModId, source.Id);
        }
    }

    /// <summary>Removes the source with an id. Like registering, it takes effect at the next world load.</summary>
    /// <param name="id">The source's id.</param>
    /// <returns>Whether one was registered.</returns>
    public static bool Unregister(string id)
    {
        lock (Gate) return id != null && Sources.Remove(id);
    }

    /// <summary>Every registered source's id, in the order they are asked to draw.</summary>
    public static IReadOnlyList<string> RegisteredIds
    {
        get
        {
            lock (Gate) return Sources.Keys.ToArray();
        }
    }

    /// <summary>
    /// The ids of the sources drawing the running world's rivers: empty when no world is generating, and
    /// when the world's base model does not read rivers.
    /// </summary>
    public static IReadOnlyList<string> ActiveIds
    {
        get
        {
            lock (Gate) return _world?.Ids ?? Array.Empty<string>();
        }
    }

    /// <summary>
    /// Fixes the sources of the world whose generator is initialising: the ones registered now, in id order.
    /// </summary>
    /// <param name="logger">The server log.</param>
    /// <returns>The world's sources.</returns>
    internal static RiverInputSet ForWorld(ILogger logger)
    {
        lock (Gate)
        {
            _logger = logger;
            _world = new RiverInputSet(Sources.Values.ToArray());
            return _world;
        }
    }

    /// <summary>The running world's sources, or null when none is generating.</summary>
    internal static RiverInputSet World
    {
        get
        {
            lock (Gate) return _world;
        }
    }

    /// <summary>Forgets the running world's sources (it was unloaded or is being initialised again).</summary>
    internal static void EndWorld()
    {
        lock (Gate) _world = null;
    }

    /// <summary>Forgets every source, for a server shutting down: the next server's mods register afresh.</summary>
    internal static void Clear()
    {
        lock (Gate)
        {
            Sources.Clear();
            _world = null;
            _logger = null;
        }
    }
}
