using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;

namespace VSTDWatershedsCompat.Scheduling;

/// <summary>
/// Keeps every Watersheds chunk a work item uses in memory until the item ends, so the chunk cache cannot drop the
/// item's writes and streams do not depend on cache pressure.
///
/// <para><b>Fault.</b> Watersheds caches chunks under a memory budget (a tenth of the memory .NET sees). Over budget
/// it serialises the least recently used unpinned chunk with no running unit, writes it to its database and drops it;
/// the next fetch loads that copy (<c>ChunkMemoryCache</c>). The work queue pins only a unit's own chunk and its four
/// side neighbours, and only if resident (<c>WorkCoordinator.PinWorkUnitChunks</c>). Units also write to other chunks
/// (a stream's path chunks up to the longest stream away, other scales' chunks, diagonal neighbours, chunks loaded on
/// the way) and fetch their own chunk before claiming it. A chunk dropped in between was written in a copy nobody
/// saved; later fetches got the older copy. Most lost writes changed streams; some left contradictory state (a large
/// chunk missing its stream pathing data while the cached drain-area flag said it was present) that threw on every
/// retry, so Watersheds gave up the chunk and its dependents. Both depended on load and available memory.</para>
///
/// <para><b>Fix.</b> While a worker processes a work item (<c>WorkCoordinator.ProcessWorkItem</c>, where every unit
/// runs; <c>Ensure*ChunkAtStage</c> only queues and waits), each chunk it fetches from storage
/// (<c>WatershedChunkStorage.GetSmall</c>, <c>GetLarge</c>, <c>GetMassive</c>) or creates
/// (<c>Update*ChunkInCache</c>) is pinned once in its scale's cache until the item ends, thrown or not. These six are
/// the only paths from work to a chunk (stream-influence updates, the cache's other caller, pin for themselves).
/// Eviction and retirement skip pinned chunks. A pin is checked against the cache: if the chunk was dropped between
/// fetch and pin, the fetch repeats (cancelling the eviction or loading what it wrote, before the item has written
/// anything) and the item gets the cache's copy.</para>
///
/// <para><b>Why not patch the cache.</b> <c>ChunkMemoryCache&lt;T&gt;</c> is generic over three chunk classes sharing
/// one compiled body. A Harmony patch replaces that body with one compiled for a single instantiation, so the other
/// caches run code with the wrong <c>T</c> (patching <c>Cache&lt;A&gt;.Get</c> made <c>Cache&lt;B&gt;.Get</c> return
/// an <c>A</c>). The storage's wrappers are not generic, and patches on them survive tiered recompilation. The cache's
/// methods are only called here, never patched.</para>
///
/// <para><b>Cost.</b> One pin and unpin per chunk an item touches, a dictionary lookup per fetch, and chunks resident
/// while an item runs: memory stays bounded by the items running at once. Everything else is evicted as before.</para>
///
/// <para>Installed in <c>StartPre</c>, before Watersheds builds its storage. If its targets are missing it logs and the
/// world proceeds unpatched.</para>
/// </summary>
public static class WatershedsChunkPins
{
    /// <summary>Owns the patches, so <see cref="Uninstall"/> removes only these.</summary>
    private const string HarmonyId = WatershedsCompatModSystem.ModId + ".watersheds-chunk-pins";

    /// <summary>Watersheds' work queue, whose <c>ProcessWorkItem</c> runs one work item on a worker.</summary>
    private const string CoordinatorTypeName =
        "Watersheds.WorldGen.WatershedGenerationPipeline.WorkQueue.WorkCoordinator.WorkCoordinator";

    /// <summary>Watersheds' chunk storage, which holds the three scales' caches and hands chunks out.</summary>
    private const string StorageTypeName = "Watersheds.WorldGen.Storage.WatershedChunkStorage";

    /// <summary>Watersheds' three chunk scales, in the order of the postfixes below.</summary>
    private static readonly ScaleCache[] Scales =
    {
        new("small", "GetSmall", "UpdateSmallChunkInCache", "smallChunkMemoryCache"),
        new("large", "GetLarge", "UpdateLargeChunkInCache", "largeChunkMemoryCache"),
        new("massive", "GetMassive", "UpdateMassiveChunkInCache", "massiveChunkMemoryCache"),
    };

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>The work item this thread is processing, or null outside one.</summary>
    [ThreadStatic] private static ItemPins _item;

    /// <summary>Pins that found the fetched copy had been dropped, and handed over the cache's instead.</summary>
    private static long _strayCopiesReplaced;

    /// <summary>Items processed with pins.</summary>
    private static long _items;

    /// <summary>
    /// Patches Watersheds' work queue and chunk storage. Does nothing without Watersheds; safe to call again,
    /// for the next world.
    /// </summary>
    /// <param name="api">The server, for Watersheds' presence and the log.</param>
    public static void Install(ICoreAPI api)
    {
        Uninstall();
        if (!api.ModLoader.IsModEnabled(WatershedsCompatModSystem.WatershedsModId)) return;

        ILogger logger = api.Logger;
        Type coordinator = AccessTools.TypeByName(CoordinatorTypeName);
        Type storage = AccessTools.TypeByName(StorageTypeName);
        MethodInfo processItem = coordinator == null ? null : AccessTools.Method(coordinator, "ProcessWorkItem");
        bool scalesFound = storage != null;
        foreach (ScaleCache scale in Scales) scalesFound &= scale.Bind(storage);
        if (processItem == null || !scalesFound)
        {
            logger.Warning("[{0}] Could not find Watersheds' work queue and chunk storage. Its streams may still " +
                           "change with memory pressure, and its chunks can fail.", WatershedsCompatModSystem.ModId);
            return;
        }

        try
        {
            _harmony = new Harmony(HarmonyId);
            _harmony.Patch(processItem,
                prefix: new HarmonyMethod(typeof(WatershedsChunkPins), nameof(BeginItem)),
                finalizer: new HarmonyMethod(typeof(WatershedsChunkPins), nameof(EndItem)));
            string[] fetched = { nameof(FetchedSmall), nameof(FetchedLarge), nameof(FetchedMassive) };
            string[] created = { nameof(CreatedSmall), nameof(CreatedLarge), nameof(CreatedMassive) };
            for (int i = 0; i < Scales.Length; i++)
            {
                _harmony.Patch(Scales[i].Fetch, postfix: new HarmonyMethod(typeof(WatershedsChunkPins), fetched[i]));
                _harmony.Patch(Scales[i].Put, postfix: new HarmonyMethod(typeof(WatershedsChunkPins), created[i]));
            }
        }
        catch (Exception e)
        {
            Uninstall();
            logger.Warning("[{0}] Could not patch Watersheds' work queue and chunk storage ({1}). Its streams may " +
                           "still change with memory pressure, and its chunks can fail.", WatershedsCompatModSystem.ModId, e.Message);
            return;
        }
        logger.Notification("[{0}] Watersheds keeps every chunk a work item uses in memory until the item is " +
                            "done, so evicting chunks under memory pressure cannot lose its writes.",
                            WatershedsCompatModSystem.ModId);
    }

    /// <summary>Removes the patches. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
    }

    /// <summary>For <c>/tdiff status</c>: what the pins did, or null when not installed.</summary>
    public static string Describe()
    {
        if (_harmony == null) return null;
        var perScale = new List<string>(Scales.Length);
        foreach (ScaleCache scale in Scales) perScale.Add($"{scale.Name} {Interlocked.Read(ref scale.Pins):N0}");
        return $"{Interlocked.Read(ref _items):N0} work items, chunks pinned {string.Join(", ", perScale)}; " +
               $"{Interlocked.Read(ref _strayCopiesReplaced):N0} dropped copies replaced";
    }

    // ---------------------------------------------------------------- the patches (public: called from Watersheds)

    /// <summary>
    /// Opens this thread's pin set for a work item. Items do not nest on a worker, but the depth keeps the
    /// set right if one ever did.
    /// </summary>
    public static void BeginItem()
    {
        (_item ??= new ItemPins()).Depth++;
        Interlocked.Increment(ref _items);
    }

    /// <summary>Unpins everything the outermost item pinned, whether it returned or threw.</summary>
    public static void EndItem()
    {
        ItemPins item = _item;
        if (item == null || --item.Depth > 0) return;
        item.ReleaseAll();
    }

    /// <summary>Postfix on <c>GetSmall</c>: see <see cref="PinFetched"/>.</summary>
    public static void FetchedSmall(object __instance, ValueTuple<int, int> chunkCoordinate, ref object __result) =>
        PinFetched(Scales[0], __instance, chunkCoordinate, ref __result);

    /// <summary>Postfix on <c>GetLarge</c>: see <see cref="PinFetched"/>.</summary>
    public static void FetchedLarge(object __instance, ValueTuple<int, int> chunkCoordinate, ref object __result) =>
        PinFetched(Scales[1], __instance, chunkCoordinate, ref __result);

    /// <summary>Postfix on <c>GetMassive</c>: see <see cref="PinFetched"/>.</summary>
    public static void FetchedMassive(object __instance, ValueTuple<int, int> chunkCoordinate, ref object __result) =>
        PinFetched(Scales[2], __instance, chunkCoordinate, ref __result);

    /// <summary>Postfix on <c>UpdateSmallChunkInCache</c>: see <see cref="PinCreated"/>.</summary>
    public static void CreatedSmall(object __instance, ValueTuple<int, int> chunkCoordinate, object watershedChunk) =>
        PinCreated(Scales[0], __instance, chunkCoordinate, watershedChunk);

    /// <summary>Postfix on <c>UpdateLargeChunkInCache</c>: see <see cref="PinCreated"/>.</summary>
    public static void CreatedLarge(object __instance, ValueTuple<int, int> chunkCoordinate, object watershedChunk) =>
        PinCreated(Scales[1], __instance, chunkCoordinate, watershedChunk);

    /// <summary>Postfix on <c>UpdateMassiveChunkInCache</c>: see <see cref="PinCreated"/>.</summary>
    public static void CreatedMassive(object __instance, ValueTuple<int, int> chunkCoordinate, object watershedChunk) =>
        PinCreated(Scales[2], __instance, chunkCoordinate, watershedChunk);

    /// <summary>
    /// Pins a chunk an item fetched, unless it already holds it, and hands the item the instance the cache
    /// holds. Outside a work item (terrain passes, this mod's drawing), fetches are left alone: they read
    /// finished chunks.
    /// </summary>
    /// <param name="scale">The chunk's scale.</param>
    /// <param name="storage">Watersheds' chunk storage.</param>
    /// <param name="coordinate">The chunk's coordinate at its scale.</param>
    /// <param name="result">The chunk fetched; replaced when it had been dropped before the pin.</param>
    private static void PinFetched(ScaleCache scale, object storage, ValueTuple<int, int> coordinate, ref object result)
    {
        ItemPins item = _item;
        if (item == null || item.Depth == 0 || result == null) return;
        object cache = scale.CacheOf(storage);
        if (cache == null || item.Holds(cache, coordinate)) return;
        result = PinResident(item, scale, cache, coordinate, result);
    }

    /// <summary>Pins a chunk an item created and put in the cache.</summary>
    /// <param name="scale">The chunk's scale.</param>
    /// <param name="storage">Watersheds' chunk storage.</param>
    /// <param name="coordinate">The chunk's coordinate at its scale.</param>
    /// <param name="chunk">The chunk put.</param>
    private static void PinCreated(ScaleCache scale, object storage, ValueTuple<int, int> coordinate, object chunk)
    {
        ItemPins item = _item;
        if (item == null || item.Depth == 0 || chunk == null) return;
        object cache = scale.CacheOf(storage);
        if (cache == null || item.Holds(cache, coordinate)) return;
        PinResident(item, scale, cache, coordinate, chunk);
    }

    /// <summary>
    /// Pins <paramref name="coordinate"/> in <paramref name="cache"/> for <paramref name="item"/> and returns
    /// the cache's instance of the chunk, which can no longer change. A pin fails only while the chunk is not
    /// in the cache or is being evicted; fetching it again then cancels the eviction, or loads what it wrote.
    /// <para>Retries until the pin holds, without limit: a limit would make the outcome depend on machine load.</para>
    /// </summary>
    /// <returns>The pinned instance; <paramref name="fetched"/> unless that copy had been dropped.</returns>
    private static object PinResident(ItemPins item, ScaleCache scale, object cache, ValueTuple<int, int> coordinate,
                                      object fetched)
    {
        CacheCalls calls = scale.Calls;
        object chunk = fetched;
        var backoff = new SpinWait();
        while (true)
        {
            if (calls.TryPin(cache, coordinate))
            {
                // Pinned: neither eviction nor retirement can drop it now, so this is the instance for good.
                object resident = calls.GetOrLoad(cache, coordinate);
                item.Add(cache, coordinate, calls);
                Interlocked.Increment(ref scale.Pins);
                if (!ReferenceEquals(resident, fetched)) Interlocked.Increment(ref _strayCopiesReplaced);
                return resident ?? chunk;
            }
            chunk = calls.GetOrLoad(cache, coordinate);
            if (chunk == null) return null;
            backoff.SpinOnce();
        }
    }

    // ---------------------------------------------------------------- the scales' caches

    /// <summary>
    /// One scale's chunk cache: the storage methods that hand its chunks out and put new ones in (patched), the
    /// storage field that holds it, and its pin, unpin and fetch (called, never patched; see the class remarks).
    /// </summary>
    private sealed class ScaleCache
    {
        /// <summary>The scale, for messages.</summary>
        public readonly string Name;

        /// <summary>Names of the storage's fetch and put methods and of its field holding this cache.</summary>
        private readonly string _fetchName, _putName, _cacheFieldName;

        /// <summary>The storage's fetch (<c>GetSmall</c>, ...), once bound.</summary>
        public MethodInfo Fetch;

        /// <summary>The storage's put (<c>UpdateSmallChunkInCache</c>, ...), once bound.</summary>
        public MethodInfo Put;

        /// <summary>Reads this scale's cache out of a storage instance; null before the storage builds it.</summary>
        public System.Func<object, object> CacheOf;

        /// <summary>The cache's pin, unpin and fetch.</summary>
        public CacheCalls Calls;

        /// <summary>Chunks pinned at this scale, for <see cref="Describe"/>.</summary>
        public long Pins;

        /// <summary>A scale whose storage members have the given names.</summary>
        public ScaleCache(string name, string fetchName, string putName, string cacheFieldName)
        {
            Name = name;
            _fetchName = fetchName;
            _putName = putName;
            _cacheFieldName = cacheFieldName;
        }

        /// <summary>Finds this scale's members on <paramref name="storageType"/>; false when any is missing.</summary>
        public bool Bind(Type storageType)
        {
            if (storageType == null) return false;
            Fetch = AccessTools.Method(storageType, _fetchName);
            Put = AccessTools.Method(storageType, _putName);
            FieldInfo field = AccessTools.Field(storageType, _cacheFieldName);
            if (Fetch == null || Put == null || field == null) return false;

            ParameterExpression storage = Expression.Parameter(typeof(object), "storage");
            CacheOf = Expression.Lambda<System.Func<object, object>>(
                Expression.Convert(Expression.Field(Expression.Convert(storage, storageType), field), typeof(object)),
                storage).Compile();
            Calls = CacheCalls.Compile(field.FieldType);
            return Calls != null;
        }
    }

    // ---------------------------------------------------------------- calling a cache

    /// <summary>One closed cache type's <c>TryPin</c>, <c>Unpin</c> and <c>GetOrLoad</c>, as compiled delegates.</summary>
    private sealed class CacheCalls
    {
        public System.Func<object, ValueTuple<int, int>, bool> TryPin;
        public Action<object, ValueTuple<int, int>> Unpin;
        public System.Func<object, ValueTuple<int, int>, object> GetOrLoad;

        /// <summary>Compiles the three calls for <paramref name="cacheType"/>; null if any is missing.</summary>
        public static CacheCalls Compile(Type cacheType)
        {
            MethodInfo tryPin = AccessTools.Method(cacheType, "TryPin");
            MethodInfo unpin = AccessTools.Method(cacheType, "Unpin");
            MethodInfo getOrLoad = AccessTools.Method(cacheType, "GetOrLoad");
            if (tryPin == null || unpin == null || getOrLoad == null) return null;

            ParameterExpression cache = Expression.Parameter(typeof(object), "cache");
            ParameterExpression coordinate = Expression.Parameter(typeof(ValueTuple<int, int>), "coordinate");
            Expression typed = Expression.Convert(cache, cacheType);
            return new CacheCalls
            {
                TryPin = Expression.Lambda<System.Func<object, ValueTuple<int, int>, bool>>(
                    Expression.Call(typed, tryPin, coordinate), cache, coordinate).Compile(),
                Unpin = Expression.Lambda<Action<object, ValueTuple<int, int>>>(
                    Expression.Call(typed, unpin, coordinate), cache, coordinate).Compile(),
                GetOrLoad = Expression.Lambda<System.Func<object, ValueTuple<int, int>, object>>(
                    Expression.Convert(Expression.Call(typed, getOrLoad, coordinate), typeof(object)),
                    cache, coordinate).Compile(),
            };
        }
    }

    // ---------------------------------------------------------------- a work item's pins

    /// <summary>The chunks one thread's current work item has pinned, released together when it ends.</summary>
    private sealed class ItemPins
    {
        /// <summary>Nesting depth of <c>ProcessWorkItem</c> on this thread.</summary>
        public int Depth;

        /// <summary>The pinned chunks, by cache and coordinate.</summary>
        private readonly Dictionary<(object Cache, ValueTuple<int, int> Coordinate), CacheCalls> _pinned =
            new(new CacheAndCoordinateComparer());

        /// <summary>Whether the item already holds a pin on the chunk.</summary>
        public bool Holds(object cache, ValueTuple<int, int> coordinate) => _pinned.ContainsKey((cache, coordinate));

        /// <summary>Records a pin taken.</summary>
        public void Add(object cache, ValueTuple<int, int> coordinate, CacheCalls calls) =>
            _pinned[(cache, coordinate)] = calls;

        /// <summary>Unpins every chunk and forgets them.</summary>
        public void ReleaseAll()
        {
            foreach (KeyValuePair<(object Cache, ValueTuple<int, int> Coordinate), CacheCalls> pin in _pinned)
                pin.Value.Unpin(pin.Key.Cache, pin.Key.Coordinate);
            _pinned.Clear();
        }
    }

    /// <summary>Compares caches by reference (the cache type has no equality of its own) and coordinates by value.</summary>
    private sealed class CacheAndCoordinateComparer : IEqualityComparer<(object Cache, ValueTuple<int, int> Coordinate)>
    {
        public bool Equals((object Cache, ValueTuple<int, int> Coordinate) a, (object Cache, ValueTuple<int, int> Coordinate) b) =>
            ReferenceEquals(a.Cache, b.Cache) && a.Coordinate.Equals(b.Coordinate);

        public int GetHashCode((object Cache, ValueTuple<int, int> Coordinate) key) =>
            HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key.Cache), key.Coordinate);
    }
}
