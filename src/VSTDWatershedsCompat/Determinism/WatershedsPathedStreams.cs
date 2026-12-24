using System;
using System.Collections.Generic;

namespace VSTDWatershedsCompat.Determinism;

/// <summary>
/// A stream of Algernon's Watersheds as its pathing left it, before validation truncated or overrode it.
/// </summary>
/// <param name="Drain">Where the stream drains.</param>
/// <param name="Path">Its chunks, drain first.</param>
/// <param name="Flow">Its total flow: its sections' flows summed in path order, as pathing sums them.</param>
internal sealed record PathedStream((int X, int Z) Drain, (int X, int Z)[] Path, double Flow)
{
    /// <summary>How many chunks long the stream is.</summary>
    public int Length => Path.Length;

    /// <summary>
    /// Whether this stream wins a conflict with <paramref name="other"/>, by Watersheds' rule: more flow, and on equal
    /// flow the larger drain X, then the larger drain Z.
    /// </summary>
    public bool IsStrongerThan(PathedStream other) => Beats(Flow, Drain, other.Flow, other.Drain);

    /// <summary>
    /// Watersheds' strength rule (<c>IsStreamStrongerThanConflict</c>): whether a stream of <paramref name="flow"/>
    /// draining at <paramref name="drain"/> beats one of <paramref name="otherFlow"/> draining at
    /// <paramref name="otherDrain"/>.
    /// </summary>
    public static bool Beats(double flow, (int X, int Z) drain, double otherFlow, (int X, int Z) otherDrain) =>
        flow > otherFlow
        || (flow == otherFlow && (drain.X > otherDrain.X || (drain.X == otherDrain.X && drain.Z > otherDrain.Z)));

    /// <summary>Orders streams strongest first.</summary>
    public static int StrongestFirst(PathedStream a, PathedStream b) =>
        ReferenceEquals(a, b) ? 0 : a.IsStrongerThan(b) ? -1 : 1;
}

/// <summary>
/// The streams of one Watersheds scale as pathing left them, rebuilt from its pathing records, with what one
/// validation asks of them (which streams each meets, how deep the chains of ever weaker streams run) found once.
/// </summary>
/// <remarks>
/// <para><b>Rebuilding a stream.</b> Pathing extends a stream one chunk at a time and records the stream's drain in
/// every chunk it adds (<see cref="WatershedsStreamScale.IsOnPathOf"/>); nothing removes those records, while
/// validation truncates the stream's own path in place. Pathing never lets a stream touch itself (a candidate next to
/// two of the stream's chunks is refused), so each chunk of a path borders only the chunks before and after it, and
/// the path can be walked from the drain through the one recorded neighbour that is not the chunk just left. The flow
/// is then summed as pathing summed it: the drain section's flow first, then each later chunk's.</para>
///
/// <para><b>Meeting.</b> Two streams meet when a chunk of one lies within the buffer (Manhattan distance,
/// <c>BufferBetweenStreams</c>) of a chunk of the other, which is how Watersheds finds its conflicts. A chunk's records
/// name every stream through it, so the streams meeting a path are those recorded within the buffer of its
/// chunks. Streams shorter than the minimum length never count: Watersheds marks them too short instead.</para>
///
/// <para><b>Reading what is ready.</b> What a stream meets is only settled once every stream that can reach its
/// buffer has finished pathing, which Watersheds' validation apron of the stream's drain chunk covers. A graph built
/// for planning dependencies (<see cref="WatershedsValidationReach"/>) is told which streams' surroundings are ready;
/// asked about any other, it notes the stream in <see cref="Blocked"/> and answers as though it met nothing, so the
/// planner can ask the scheduler for that apron and plan again. A graph built for validation itself treats everything
/// as ready: the scheduler has already finished what it reads.</para>
///
/// <para>A graph caches chunks and what it reads from them, so it lives for one validation or one plan.</para>
/// </remarks>
internal sealed class PathedStreamGraph
{
    /// <summary>The four cardinal steps, in a fixed order.</summary>
    private static readonly (int X, int Z)[] Cardinals = [(0, -1), (1, 0), (0, 1), (-1, 0)];

    private readonly WatershedsStreamScale _scale;
    private readonly object _storage;
    private readonly int _buffer, _minLength, _maxLength;
    private readonly Predicate<PathedStream> _isReady;

    private readonly Dictionary<(int X, int Z), object> _chunks = new();
    private readonly Dictionary<(int X, int Z), (int X, int Z)[]> _pathsThrough = new();
    private readonly Dictionary<(int X, int Z), PathedStream> _streams = new();
    private readonly Dictionary<(int X, int Z), PathedStream[]> _stronger = new();
    private readonly Dictionary<(int X, int Z), PathedStream[]> _weaker = new();
    private readonly Dictionary<(int X, int Z), (int Depth, bool Exact)> _depths = new();

    /// <param name="scale">The scale's accessors.</param>
    /// <param name="storage">Watersheds' chunk storage.</param>
    /// <param name="buffer">Watersheds' buffer between streams, in chunks.</param>
    /// <param name="minLength">Watersheds' minimum stream length at the scale.</param>
    /// <param name="maxLength">Watersheds' maximum stream length.</param>
    /// <param name="isReady">Whether a stream's surroundings have finished pathing; null when all have.</param>
    public PathedStreamGraph(WatershedsStreamScale scale, object storage, int buffer, int minLength, int maxLength,
        Predicate<PathedStream> isReady = null)
    {
        _scale = scale;
        _storage = storage;
        _buffer = buffer;
        _minLength = minLength;
        _maxLength = maxLength;
        _isReady = isReady;
    }

    /// <summary>The scale's accessors.</summary>
    public WatershedsStreamScale Scale => _scale;

    /// <summary>Watersheds' chunk storage.</summary>
    public object Storage => _storage;

    /// <summary>Watersheds' minimum stream length at the scale.</summary>
    public int MinLength => _minLength;

    /// <summary>Streams whose surroundings were asked about before they were ready, in the order asked.</summary>
    public List<PathedStream> Blocked { get; } = new();

    /// <summary>
    /// Forgets every answer that depended on what was ready, keeping what was read from chunks, for planning again
    /// once more is ready.
    /// </summary>
    public void ForgetDecisions()
    {
        _stronger.Clear();
        _weaker.Clear();
        _depths.Clear();
        Blocked.Clear();
    }

    // ---------------------------------------------------------------- chunks

    /// <summary>The chunk at a coordinate, or null; read once.</summary>
    public object Chunk((int X, int Z) at)
    {
        if (!_chunks.TryGetValue(at, out object chunk))
            _chunks[at] = chunk = _scale.Chunk(_storage, at.X, at.Z);
        return chunk;
    }

    /// <summary>The drains of every stream pathing ran through a chunk, in coordinate order; read once.</summary>
    public (int X, int Z)[] PathsThrough((int X, int Z) at)
    {
        if (_pathsThrough.TryGetValue(at, out (int X, int Z)[] drains)) return drains;
        drains = Chunk(at) is { } chunk ? _scale.PathsThrough(chunk) : [];
        Array.Sort(drains);
        return _pathsThrough[at] = drains;
    }

    /// <summary>The stream draining at a coordinate as it stands, or null: none, or overridden and cleared.</summary>
    public object LiveStream((int X, int Z) drain) => Chunk(drain) is { } chunk ? _scale.DrainStream(chunk) : null;

    // ---------------------------------------------------------------- streams as pathed

    /// <summary>The stream draining at a coordinate as pathing left it, or null if pathing made none there.</summary>
    public PathedStream Stream((int X, int Z) drain)
    {
        if (!_streams.TryGetValue(drain, out PathedStream stream))
            _streams[drain] = stream = Rebuild(drain);
        return stream;
    }

    /// <summary>Walks a stream's path from its drain and sums its flow (see the class remarks).</summary>
    private PathedStream Rebuild((int X, int Z) drain)
    {
        object drainChunk = Chunk(drain);
        if (drainChunk == null || !_scale.IsOnPathOf(drainChunk, drain.X, drain.Z)) return null;

        var path = new List<(int X, int Z)>(_maxLength) { drain };
        (int X, int Z) previous = (int.MinValue, int.MinValue), top = drain;
        while (path.Count < _maxLength)
        {
            (int X, int Z)? next = null;
            foreach ((int dx, int dz) in Cardinals)
            {
                (int X, int Z) neighbour = (top.X + dx, top.Z + dz);
                if (neighbour == previous || Chunk(neighbour) is not { } chunk || !_scale.IsOnPathOf(chunk, drain.X, drain.Z))
                    continue;
                next = neighbour;
                break;
            }
            if (next is not { } step) break;
            previous = top;
            top = step;
            path.Add(step);
        }

        double flow = 0;
        flow += _scale.DrainFlow(_storage, drainChunk, drain.X, drain.Z);
        for (int i = 1; i < path.Count; i++) flow += _scale.SectionFlow(Chunk(path[i]));
        return new PathedStream(drain, path.ToArray(), flow);
    }

    // ---------------------------------------------------------------- meeting

    /// <summary>
    /// The streams stronger than <paramref name="stream"/> that meet <paramref name="path"/> (one of the stream's paths,
    /// as pathed or as it stands), strongest first. Empty, with the stream noted as blocked, when its surroundings are
    /// not ready.
    /// </summary>
    public List<PathedStream> StrongerMeeting(IReadOnlyList<(int X, int Z)> path, PathedStream stream) =>
        Meeting(path, stream, stronger: true);

    /// <summary>
    /// Whether a chunk of <paramref name="path"/> lies within the buffer of a chunk of <paramref name="other"/>
    /// (Watersheds' <c>DoStreamsConflict</c>).
    /// </summary>
    public bool Meet(IReadOnlyList<(int X, int Z)> path, IReadOnlyList<(int X, int Z)> other) =>
        FirstMeeting(path, other) != null;

    /// <summary>The streams stronger than <paramref name="stream"/> that meet its path as pathed, strongest first.</summary>
    public PathedStream[] StrongerThan(PathedStream stream)
    {
        if (!_stronger.TryGetValue(stream.Drain, out PathedStream[] found))
            _stronger[stream.Drain] = found = Meeting(stream.Path, stream, stronger: true).ToArray();
        return found;
    }

    /// <summary>The streams weaker than <paramref name="stream"/> that meet its path as pathed, strongest first.</summary>
    public PathedStream[] WeakerThan(PathedStream stream)
    {
        if (!_weaker.TryGetValue(stream.Drain, out PathedStream[] found))
            _weaker[stream.Drain] = found = Meeting(stream.Path, stream, stronger: false).ToArray();
        return found;
    }

    /// <summary>The streams of one side of <paramref name="stream"/>'s strength meeting <paramref name="path"/>.</summary>
    private List<PathedStream> Meeting(IReadOnlyList<(int X, int Z)> path, PathedStream stream, bool stronger)
    {
        var found = new List<PathedStream>();
        if (_isReady != null && !_isReady(stream))
        {
            if (!Blocked.Contains(stream)) Blocked.Add(stream);
            return found;
        }

        var seen = new HashSet<(int X, int Z)> { stream.Drain };
        foreach ((int x, int z) in path)
        {
            for (int dx = -_buffer; dx <= _buffer; dx++)
            {
                int halfHeight = _buffer - Math.Abs(dx);
                for (int dz = -halfHeight; dz <= halfHeight; dz++)
                {
                    foreach ((int X, int Z) drain in PathsThrough((x + dx, z + dz)))
                    {
                        if (!seen.Add(drain) || Stream(drain) is not { } other || other.Length < _minLength) continue;
                        if (other.IsStrongerThan(stream) == stronger) found.Add(other);
                    }
                }
            }
        }
        found.Sort(PathedStream.StrongestFirst);
        return found;
    }

    /// <summary>
    /// The first chunk of <paramref name="other"/>'s path, in path order, within the buffer of a chunk of
    /// <paramref name="path"/>; null when they do not meet.
    /// </summary>
    public (int X, int Z)? FirstMeeting(IReadOnlyList<(int X, int Z)> path, IReadOnlyList<(int X, int Z)> other)
    {
        foreach ((int X, int Z) chunk in other)
            foreach ((int X, int Z) mine in path)
                if (Math.Abs(chunk.X - mine.X) + Math.Abs(chunk.Z - mine.Z) <= _buffer)
                    return chunk;
        return null;
    }

    // ---------------------------------------------------------------- chains

    /// <summary>
    /// Watersheds' conflict chain depth of <paramref name="stream"/> within <paramref name="budget"/>: 1, plus the
    /// deepest chain of the weaker streams it meets, each counted within one less, never more than the budget
    /// (<c>MainStreamConflictAnalyzer.CalculateChainDepth</c>), on the streams as pathed.
    /// </summary>
    /// <remarks>
    /// Watersheds stops looking once the budget is reached, so which weaker streams it reads depends on their order;
    /// here they are taken strongest first. An answer below its budget is the exact depth and is kept for any budget;
    /// one at its budget only says the depth is at least that.
    /// </remarks>
    public int ChainDepth(PathedStream stream, int budget)
    {
        if (budget <= 1) return budget;
        if (_depths.TryGetValue(stream.Drain, out (int Depth, bool Exact) known) && (known.Exact || known.Depth >= budget))
            return Math.Min(known.Depth, budget);

        int depth = 1;
        foreach (PathedStream weaker in WeakerThan(stream))
        {
            if (depth >= budget) break;
            depth = Math.Max(depth, ChainDepth(weaker, budget - 1) + 1);
        }
        depth = Math.Min(depth, budget);

        // Answers from a blocked read are provisional; ForgetDecisions drops them before planning again.
        if (!_depths.TryGetValue(stream.Drain, out known) || depth > known.Depth || depth < budget)
            _depths[stream.Drain] = (depth, depth < budget);
        return depth;
    }
}
