using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Server;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Holds back chunk columns whose terrain is not stored, when <c>WorldGen.ChunksStoredTerrainOnly</c>
/// asks for it. For a dedicated server whose terrain was pregenerated (<c>/tdiff pregen</c>): a
/// player walking up to the edge of the stored area would otherwise start the model for every new
/// column there, and the lag spike reaches everyone on the server.
///
/// <para><b>Where it acts.</b> Before the game starts a column, in
/// <c>ServerSystemSupplyChunks.loadOrGenerateChunkColumn_OnChunkThread</c>. That is before the
/// column's map regions are created (whose map layers read terrain too), and before any pass has
/// run. So a held column has nothing half built: it is not generated at all, and players see the
/// edge of the world there. A column the game has already started, or saved, always goes ahead.</para>
///
/// <para><b>What counts as stored.</b> Everything generating the column's terrain reads: its map
/// region, the ring around it, and the map layers' margin (<see cref="TerrainFootprint.Regions"/>),
/// what other mods' planning reads (<see cref="TerrainFootprint.PlanningReachBlocks"/>), and with
/// lakes every tile their solver reads for it (<see cref="WorldWater.TerrainReadForChunk"/>), which
/// reaches kilometres. Finishing a column also needs its neighbours six chunks out to have terrain,
/// and a neighbour that is held keeps it unfinished. Pregeneration covers at least that much past
/// its edge, so every column inside the pregenerated area finishes.</para>
///
/// <para><b>Releasing.</b> A held column is taken out of the generation queue, so it does not
/// take up a place in the game's 2,000-request buffer. The game remembers that it asked for the
/// column and would never ask again, so every <see cref="ReleaseIntervalMs"/> held columns are
/// forgotten there too: those still in a player's view are asked for again and checked again. A
/// pregen extending the stored area therefore reaches players without a restart.</para>
///
/// <para><b>Not held.</b> Blocking loads (<c>loadChunkAreaBlocking</c>: the spawn area at startup
/// and <c>LoadChunkColumnPriority</c> from commands and mods) throw "worldgen has become stuck"
/// when a column they wait for does not finish in 12 s, so they generate as before. Chunk peeks
/// take another path entirely; the translocator's own is held by
/// <c>TranslocatorStoredTerrainOnly</c>. Tiles generated anyway are counted by
/// <see cref="TerrainDiffusionProvider.TilesGeneratedOutsideStore"/>.</para>
///
/// <para>Like <see cref="TranslocatorSearchCompat"/>, a patch that fails to attach is not fatal: the
/// world is still correct, only generated as usual.</para>
/// </summary>
public static class StoredTerrainGate
{
    /// <summary>Owns the patches, so <see cref="Uninstall"/> removes only these.</summary>
    private const string HarmonyId = "vsterraindiffusion.storedterraingate";

    /// <summary>How often held columns are released for the game to ask for again.</summary>
    public const int ReleaseIntervalMs = 5000;

    /// <summary>Blocks in a chunk column's side.</summary>
    private const int ChunkSize = 32;

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>The server, while installed.</summary>
    private static ICoreServerAPI _api;

    /// <summary>The world's terrain, asked whether a column's terrain is stored.</summary>
    private static TerrainDiffusionProvider _provider;

    /// <summary>The world's lakes, or null when it has none.</summary>
    private static Func<WorldWater> _water;

    /// <summary>The release timer's listener id, or 0.</summary>
    private static long _releaseListener;

    /// <summary>Set once the server runs the game: world creation and startup generate freely.</summary>
    private static volatile bool _running;

    /// <summary>True on the chunk thread while it runs a blocking area load.</summary>
    [ThreadStatic] private static bool _inBlockingLoad;

    /// <summary>Columns held since the last release, by map chunk index.</summary>
    private static readonly ConcurrentDictionary<long, byte> Held = new();

    /// <summary>Times a column was held.</summary>
    private static long _holds;

    /// <summary>Columns let through only because a blocking load was waiting for them.</summary>
    private static long _blockingPassed;

    /// <summary>Whether the first hold has been logged.</summary>
    private static int _loggedFirstHold;

    // The server's internals the gate reaches, found once at install. All are internal or private
    // to VintagestoryLib, so they are bound by name.

    /// <summary><c>ServerSystemSupplyChunks.chunkthread</c>.</summary>
    private static FieldInfo _chunkThreadField;

    /// <summary><c>ServerSystem.server</c>, the <c>ServerMain</c>.</summary>
    private static FieldInfo _serverField;

    /// <summary><c>ChunkServerThread.gameDatabase</c>.</summary>
    private static FieldInfo _gameDatabaseField;

    /// <summary><c>ChunkServerThread.requestedChunkColumns</c>, the generation queue.</summary>
    private static FieldInfo _queueField;

    /// <summary><c>ServerMain.ChunkColumnRequested</c>, the columns a player's view already asked for.</summary>
    private static FieldInfo _requestedField;

    /// <summary><c>GameDatabase.MapChunkExists(int, int)</c>.</summary>
    private static MethodInfo _mapChunkExists;

    /// <summary><c>ConcurrentIndexedFifoQueue.Remove(long)</c>.</summary>
    private static MethodInfo _queueRemove;

    /// <summary>The server's <c>ChunkColumnRequested</c>, once seen; reached from the main thread to release.</summary>
    private static IDictionary _requested;

    // ChunkColumnLoadRequest's fields, read in the prefix for every queued column, so compiled
    // getters rather than reflection.

    /// <summary><c>ChunkColumnLoadRequest.mapIndex2d</c>.</summary>
    private static Func<object, long> _requestIndex;

    /// <summary><c>ChunkColumnLoadRequest.chunkX</c>.</summary>
    private static Func<object, int> _requestX;

    /// <summary><c>ChunkColumnLoadRequest.chunkZ</c>.</summary>
    private static Func<object, int> _requestZ;

    /// <summary><c>ChunkColumnLoadRequest.MapChunk</c>, set once the game has started the column.</summary>
    private static Func<object, object> _requestMapChunk;

    /// <summary><c>ChunkColumnLoadRequest.Chunks</c>, set once the column is loaded or being built.</summary>
    private static Func<object, object> _requestChunks;

    /// <summary><c>ChunkColumnLoadRequest.blockingRequest</c>.</summary>
    private static Func<object, bool> _requestBlocking;

    /// <summary>True while the patches are in place.</summary>
    public static bool Installed { get; private set; }

    /// <summary>Whether columns are being held now: installed, asked for, and the world keeps a tile database.</summary>
    public static bool Active => Installed && DiffusionConfig.Instance.WorldGen.ChunksStoredTerrainOnly &&
                                 _provider?.Store != null;

    /// <summary>
    /// Whether a tile generated now goes against the setting: the gate is active and the server is
    /// past world creation and startup, which need terrain before anyone can have pregenerated it.
    /// </summary>
    public static bool CountsGeneration => _running && Active;

    /// <summary>What the gate has done, for <c>/tdiff status</c>.</summary>
    public static string Describe()
    {
        if (!Installed) return "not installed";
        if (!DiffusionConfig.Instance.WorldGen.ChunksStoredTerrainOnly) return "off";
        if (_provider?.Store == null) return "on, but this world has no tile database, so nothing is held";
        return $"on, {Interlocked.Read(ref _holds)} column holds ({Held.Count} waiting for release), " +
               $"{Interlocked.Read(ref _blockingPassed)} columns let through for blocking loads, " +
               $"{_provider.TilesGeneratedOutsideStore} tiles generated anyway";
    }

    /// <summary>Patches the column load and the blocking area load, if Vintage Story still has them where expected.</summary>
    /// <param name="api">The server.</param>
    /// <param name="provider">The world's terrain.</param>
    /// <param name="water">Returns the world's lakes, or null when it has none.</param>
    public static void Install(ICoreServerAPI api, TerrainDiffusionProvider provider, Func<WorldWater> water)
    {
        Uninstall();
        _api = api;
        _provider = provider;
        _water = water;

        Type supply = AccessTools.TypeByName("Vintagestory.Server.ServerSystemSupplyChunks");
        Type thread = AccessTools.TypeByName("Vintagestory.Server.ChunkServerThread");
        Type request = AccessTools.TypeByName("Vintagestory.Server.ChunkColumnLoadRequest");
        Type serverMain = AccessTools.TypeByName("Vintagestory.Server.ServerMain");
        Type database = AccessTools.TypeByName("Vintagestory.Common.GameDatabase");

        MethodInfo load = supply == null ? null : AccessTools.Method(supply, "loadOrGenerateChunkColumn_OnChunkThread");
        MethodInfo blocking = supply == null ? null : AccessTools.Method(supply, "loadChunkAreaBlocking");
        _chunkThreadField = supply == null ? null : AccessTools.Field(supply, "chunkthread");
        _serverField = supply == null ? null : AccessTools.Field(supply, "server");
        _gameDatabaseField = thread == null ? null : AccessTools.Field(thread, "gameDatabase");
        _queueField = thread == null ? null : AccessTools.Field(thread, "requestedChunkColumns");
        _requestedField = serverMain == null ? null : AccessTools.Field(serverMain, "ChunkColumnRequested");
        _mapChunkExists = database == null ? null : AccessTools.Method(database, "MapChunkExists", new[] { typeof(int), typeof(int) });
        _queueRemove = _queueField == null ? null : AccessTools.Method(_queueField.FieldType, "Remove", new[] { typeof(long) });
        _requestIndex = Getter<long>(request, "mapIndex2d");
        _requestX = Getter<int>(request, "chunkX");
        _requestZ = Getter<int>(request, "chunkZ");
        _requestMapChunk = Getter<object>(request, "MapChunk");
        _requestChunks = Getter<object>(request, "Chunks");
        _requestBlocking = Getter<bool>(request, "blockingRequest");

        object[] needed =
        {
            load, blocking, _chunkThreadField, _serverField, _gameDatabaseField, _queueField, _requestedField,
            _mapChunkExists, _queueRemove, _requestIndex, _requestX, _requestZ, _requestMapChunk, _requestChunks,
            _requestBlocking
        };
        if (Array.IndexOf(needed, null) >= 0)
        {
            Warn("Vintage Story's chunk loading is not where this mod expects it");
            return;
        }

        try
        {
            _harmony = new Harmony(HarmonyId);
            _harmony.Patch(load, prefix: Method(nameof(BeforeLoadOrGenerateColumn)));
            _harmony.Patch(blocking, prefix: Method(nameof(BeforeBlockingLoad)),
                finalizer: Method(nameof(AfterBlockingLoad)));
        }
        catch (Exception e)
        {
            Uninstall();
            Warn("the chunk loading patch failed: " + e.Message);
            return;
        }

        _releaseListener = api.Event.RegisterGameTickListener(_ => ReleaseHeld(), ReleaseIntervalMs);
        api.Event.ServerRunPhase(EnumServerRunPhase.RunGame, () => _running = _api != null);
        Installed = true;

        if (DiffusionConfig.Instance.WorldGen.ChunksStoredTerrainOnly)
        {
            api.Logger.Notification(provider.Store == null
                    ? "[{0}] ChunksStoredTerrainOnly is on, but this world has no tile database, so chunks generate as usual."
                    : "[{0}] Chunks generate from stored terrain only: columns past the stored area are held.",
                DiffusionPaths.ModId);
        }
    }

    /// <summary>Removes the patches and the release timer, releasing anything still held.</summary>
    public static void Uninstall()
    {
        if (_releaseListener != 0) _api?.Event.UnregisterGameTickListener(_releaseListener);
        _releaseListener = 0;
        ReleaseHeld();
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        _requested = null;
        _running = false;
        _provider = null;
        _water = null;
        _api = null;
        Installed = false;
        Interlocked.Exchange(ref _holds, 0);
        Interlocked.Exchange(ref _blockingPassed, 0);
        _loggedFirstHold = 0;
    }

    /// <summary>
    /// Runs before the game loads or advances a column. Returns false, skipping the game's own code,
    /// to hold a column that has not been started, is not saved, and whose terrain is not stored.
    /// The column leaves the generation queue and is remembered for <see cref="ReleaseHeld"/>.
    /// </summary>
    private static bool BeforeLoadOrGenerateColumn(object __instance, object chunkRequest, ref bool __result)
    {
        TerrainDiffusionProvider provider = _provider;
        if (provider?.Store == null || !DiffusionConfig.Instance.WorldGen.ChunksStoredTerrainOnly) return true;

        // Already started or loaded: only the game knows how to carry it on.
        if (_requestMapChunk(chunkRequest) != null || _requestChunks(chunkRequest) != null) return true;

        int chunkX = _requestX(chunkRequest);
        int chunkZ = _requestZ(chunkRequest);
        if (IsTerrainStored(provider, chunkX, chunkZ)) return true;

        object chunkThread = _chunkThreadField.GetValue(__instance);
        if (_inBlockingLoad || _requestBlocking(chunkRequest))
        {
            Interlocked.Increment(ref _blockingPassed);
            return true;
        }

        // A column saved earlier loads from the save, with no terrain read. One database lookup, and
        // only for columns about to be held.
        if ((bool)_mapChunkExists.Invoke(_gameDatabaseField.GetValue(chunkThread), new object[] { chunkX, chunkZ }))
            return true;

        long index = _requestIndex(chunkRequest);
        _queueRemove.Invoke(_queueField.GetValue(chunkThread), new object[] { index });
        _requested ??= _requestedField.GetValue(_serverField.GetValue(__instance)) as IDictionary;
        Held[index] = 0;
        Interlocked.Increment(ref _holds);

        if (Interlocked.Exchange(ref _loggedFirstHold, 1) == 0)
        {
            _api?.Logger.Notification(
                "[{0}] Holding chunk column {1}, {2} (block {3}, {4}): its terrain is not stored and " +
                "ChunksStoredTerrainOnly is on. Further holds are counted in /tdiff status.",
                DiffusionPaths.ModId, chunkX, chunkZ, chunkX * ChunkSize, chunkZ * ChunkSize);
        }

        __result = false;
        return false;
    }

    /// <summary>
    /// Whether everything generating the column reads is stored: its map regions and other mods'
    /// planning (<see cref="TerrainFootprint"/>), then its water's reads. Repeat questions are
    /// answered from the provider's memory of absent tiles, without the file.
    /// </summary>
    private static bool IsTerrainStored(TerrainDiffusionProvider provider, int chunkX, int chunkZ)
    {
        int regionSize = _api.WorldManager.RegionSize;
        TerrainFootprint.Regions(chunkX * ChunkSize, chunkZ * ChunkSize, (chunkX + 1) * ChunkSize,
            (chunkZ + 1) * ChunkSize, regionSize, out int minX, out int minZ, out int maxX, out int maxZ);
        if (!provider.HasTilesCovering(minX, minZ, maxX, maxZ)) return false;

        int planning = TerrainFootprint.PlanningReachBlocks;
        if (planning > 0 && !provider.HasTilesCovering(chunkX * ChunkSize - planning, chunkZ * ChunkSize - planning,
                (chunkX + 1) * ChunkSize + planning, (chunkZ + 1) * ChunkSize + planning)) return false;

        WorldWater water = _water?.Invoke();
        if (water == null) return true;
        foreach (BlockRect read in water.TerrainReadForChunk(chunkX, chunkZ))
        {
            if (!provider.HasTilesCovering(read.MinX, read.MinZ, read.MaxX, read.MaxZ)) return false;
        }
        return true;
    }

    /// <summary>
    /// Forgets the columns held since the last call, on the game's side too, so a player's view asks
    /// for them again and they are checked again. Columns out of every view are simply not asked for.
    /// </summary>
    private static void ReleaseHeld()
    {
        IDictionary requested = _requested;
        foreach (long index in Held.Keys)
        {
            Held.TryRemove(index, out _);
            // ConcurrentDictionary is thread safe through IDictionary as well.
            requested?.Remove(index);
        }
    }

    /// <summary>Marks the chunk thread as inside a blocking area load.</summary>
    private static void BeforeBlockingLoad() => _inBlockingLoad = true;

    /// <summary>Ends what <see cref="BeforeBlockingLoad"/> began, however the load ends.</summary>
    private static void AfterBlockingLoad() => _inBlockingLoad = false;

    /// <summary>
    /// A compiled read of an instance field of a type only known at run time, or null when the
    /// type or field is missing or the field is not a <typeparamref name="T"/>.
    /// </summary>
    private static Func<object, T> Getter<T>(Type type, string name)
    {
        FieldInfo field = type == null ? null : AccessTools.Field(type, name);
        if (field == null || field.IsStatic || !typeof(T).IsAssignableFrom(field.FieldType)) return null;

        ParameterExpression target = Expression.Parameter(typeof(object), "target");
        Expression read = Expression.Field(Expression.Convert(target, type), field);
        if (field.FieldType != typeof(T)) read = Expression.Convert(read, typeof(T));
        return Expression.Lambda<Func<object, T>>(read, target).Compile();
    }

    /// <summary>A patch method of this class.</summary>
    private static HarmonyMethod Method(string name) =>
        new(AccessTools.Method(typeof(StoredTerrainGate), name));

    /// <summary>Logs that the gate is unavailable and why.</summary>
    private static void Warn(string why) =>
        _api?.Logger.Warning(
            "[{0}] ChunksStoredTerrainOnly cannot hold chunk columns ({1}), so chunks generate as usual.",
            DiffusionPaths.ModId, why);
}
