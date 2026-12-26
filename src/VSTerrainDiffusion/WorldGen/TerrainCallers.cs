using System;
using System.Threading;
using VSTerrainDiffusion.Scheduling;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// A kind of work that asks for terrain tiles - world generation, a mod's terrain sampler, typed commands - and so one
/// consumer of the device's tiles: the unit the device's time is shared out by (<see cref="TileConsumer"/>). Each kind
/// with tiles waiting gets its quantum every round, times its <see cref="Weight"/>; a kind with none gives its share
/// to the others.
///
/// <para>The built-in kinds are below; a companion mod declares its own (Watersheds' workers) and has its threads act
/// for it (<see cref="TerrainCaller.ActingFor"/>). A kind is a value: the same instance is the same consumer in every
/// world.</para>
/// </summary>
internal sealed class TerrainCallerKind
{
    /// <summary>
    /// The game's chunk generation threads (<see cref="TerrainCaller.IsWorldGenerationThread"/>), every column the game
    /// generates on another thread (the spawn area, on the main thread: <see cref="ChunkGenerationCaller"/>) and world
    /// setup (spawn search and placement): what players wait for. Twice the share of any other kind, so while every kind
    /// has tiles waiting it still gets the largest part of the device.
    /// </summary>
    public static readonly TerrainCallerKind WorldGeneration = new("World generation", ConsumerOrder.Urgency, weight: 2);

    /// <summary>Chunk peeks (<see cref="ChunkPeekScope"/>): previews, thrown away.</summary>
    public static readonly TerrainCallerKind ChunkPeeks = new("Chunk peeks", ConsumerOrder.Urgency, speculative: true);

    /// <summary><c>/tdiff pregen</c>: for later, in the order the job walks.</summary>
    public static readonly TerrainCallerKind Pregeneration = new("Pregeneration", ConsumerOrder.Arrival, speculative: true);

    /// <summary>Other mods' terrain requests at normal priority (the API's <c>ReadAsync</c> and <c>Request</c>).</summary>
    public static readonly TerrainCallerKind TerrainRequests = new("Terrain requests", ConsumerOrder.Urgency);

    /// <summary>Other mods' terrain requests in the background: for later, in the order asked.</summary>
    public static readonly TerrainCallerKind BackgroundRequests =
        new("Background requests", ConsumerOrder.Arrival, speculative: true);

    /// <summary>
    /// Algernon's Terrain Sampler (<see cref="TerrainSamplerCompat"/>): predictions for other mods - Fast Map's
    /// undiscovered pages, ChunkLOD's placeholders, GhostChunks' plausibility checks - mostly of ground nobody stands
    /// on.
    /// </summary>
    public static readonly TerrainCallerKind TerrainSampler = new("Terrain sampler", ConsumerOrder.Urgency, speculative: true);

    /// <summary>Typed commands: a player asked, and waits for the answer.</summary>
    public static readonly TerrainCallerKind Commands = new("Commands", ConsumerOrder.Arrival);

    /// <summary>Every other thread: other mods' own threads and the server's main thread, when nothing above applies.</summary>
    public static readonly TerrainCallerKind OtherMods = new("Other mods", ConsumerOrder.Urgency);

    /// <summary>A kind of work asking for tiles.</summary>
    /// <param name="name">Its consumer's name, for <c>/tdiff status</c>.</param>
    /// <param name="order">How its waiting tiles are ordered among themselves.</param>
    /// <param name="weight">Its share relative to other kinds'.</param>
    /// <param name="speculative">
    /// Whether its tiles are wanted ahead of need: kept in memory behind every other tile (<see cref="Device.TileLine"/>).
    /// </param>
    public TerrainCallerKind(string name, ConsumerOrder order, double weight = 1, bool speculative = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(weight);
        Name = name;
        Order = order;
        Weight = weight;
        Speculative = speculative;
    }

    /// <summary>Its consumer's name.</summary>
    public string Name { get; }

    /// <summary>How its waiting tiles are ordered among themselves.</summary>
    public ConsumerOrder Order { get; }

    /// <summary>Its share relative to other kinds'.</summary>
    public double Weight { get; }

    /// <summary>Whether its tiles are wanted ahead of need, and so kept behind every other tile.</summary>
    public bool Speculative { get; }

    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>
/// Which kind of work the calling thread is doing (<see cref="TerrainCallerKind"/>), so the tiles it asks for are
/// counted against the right consumer. In order:
/// <list type="number">
/// <item>Inside a chunk peek, <see cref="TerrainCallerKind.ChunkPeeks"/>.</item>
/// <item>Acting for a kind (<see cref="ActingFor"/>): set around the entry points of work that is not the thread's own
/// - the terrain sampler's, a Watersheds work item, a typed command, the pregeneration job, a chunk column the game
/// generates off its chunk threads.</item>
/// <item>One of the game's chunk generation threads: <see cref="TerrainCallerKind.WorldGeneration"/>.</item>
/// <item>Anything else: <see cref="TerrainCallerKind.OtherMods"/>.</item>
/// </list>
/// Per thread, never shared; reading it costs a thread-static read.
/// </summary>
internal static class TerrainCaller
{
    /// <summary>The kind the thread acts for, or null.</summary>
    [ThreadStatic] private static TerrainCallerKind t_actingFor;

    /// <summary>Whether the thread has been looked at, and whether it is a chunk generation thread.</summary>
    [ThreadStatic] private static bool t_known, t_generates;

    /// <summary>The kind of work the calling thread is doing now (see the class remarks).</summary>
    public static TerrainCallerKind Current =>
        ChunkPeekScope.Active ? TerrainCallerKind.ChunkPeeks
        : t_actingFor ?? (IsWorldGenerationThread ? TerrainCallerKind.WorldGeneration : TerrainCallerKind.OtherMods);

    /// <summary>
    /// Whether the calling thread is one of the game's chunk generation threads: <c>chunkdbthread</c>, which loads,
    /// generates and saves chunk columns, or one of the further generation threads it may start (<c>worldgen1</c>,
    /// <c>worldgen2</c>...). Named by the game when it makes them; looked at once per thread.
    /// </summary>
    public static bool IsWorldGenerationThread
    {
        get
        {
            if (!t_known)
            {
                string name = Thread.CurrentThread.Name;
                t_generates = name == "chunkdbthread" ||
                              (name != null && name.StartsWith("worldgen", StringComparison.Ordinal) &&
                               name.Length > "worldgen".Length && char.IsAsciiDigit(name["worldgen".Length]));
                t_known = true;
            }
            return t_generates;
        }
    }

    /// <summary>
    /// Has the calling thread act for <paramref name="kind"/> until the scope is disposed, then for whatever it acted
    /// for before. Scopes nest.
    /// </summary>
    public static Scope ActingFor(TerrainCallerKind kind) => new(Enter(kind));

    /// <summary>
    /// Starts acting for <paramref name="kind"/> and returns what the thread acted for before, to hand to
    /// <see cref="Leave"/>: for Harmony prefixes and finalizers, which cannot hold a scope.
    /// </summary>
    public static TerrainCallerKind Enter(TerrainCallerKind kind)
    {
        TerrainCallerKind previous = t_actingFor;
        t_actingFor = kind;
        return previous;
    }

    /// <summary>Goes back to acting for <paramref name="previous"/>, as <see cref="Enter"/> returned it.</summary>
    public static void Leave(TerrainCallerKind previous) => t_actingFor = previous;

    /// <summary>A thread acting for a kind of work; disposing it ends that.</summary>
    public readonly struct Scope : IDisposable
    {
        /// <summary>What the thread acted for before.</summary>
        private readonly TerrainCallerKind _previous;

        /// <summary>A scope that restores <paramref name="previous"/>.</summary>
        internal Scope(TerrainCallerKind previous) => _previous = previous;

        /// <summary>Goes back to what the thread acted for before.</summary>
        public void Dispose() => Leave(_previous);
    }
}
