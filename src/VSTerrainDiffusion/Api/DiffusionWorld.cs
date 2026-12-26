using System;
using System.Threading;
using System.Threading.Tasks;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.WorldGen;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// One world Terrain Diffusion is generating, and everything other mods can ask its model. Server side
/// only, from <see cref="TerrainDiffusion.World"/> (null on a world the mod is not generating).
///
/// <para><b>What can be asked.</b></para>
/// <list type="table">
/// <listheader><term>Member</term><description>Answers</description></listheader>
/// <item><term><see cref="Grid"/></term><description>How blocks line up with the model's pixels and
/// coarse cells, and how metres become block heights. At once.</description></item>
/// <item><term><see cref="Coarse"/></term><description>The coarse map the terrain is built on: elevation
/// and climate in 7.68 km cells.</description></item>
/// <item><term><see cref="Sea"/></term><description>Where the sea is, and the nearest shore to a place,
/// by the coarse map.</description></item>
/// <item><term><see cref="Routing"/></term><description>Ground to route rivers over: the coarse map
/// roughened to 90 m.</description></item>
/// <item><term><see cref="Terrain"/></term><description>The terrain itself, column by column: elevation
/// and surface height, generated where it is not yet.</description></item>
/// <item><term><see cref="Draft"/></term><description>The model's draft of the terrain, which routed river
/// sources route on, anywhere in the world: for building what was routed.</description></item>
/// <item><term><see cref="Climate"/></term><description>The climate the world uses, column by column.</description></item>
/// </list>
///
/// <para><b>Two kinds of question.</b> <see cref="Grid"/>, <see cref="Coarse"/>, <see cref="Sea"/> and
/// <see cref="Routing"/> are answered from the coarse map, which is made before any river is drawn and
/// read without waiting for the inference device: they may be asked from anywhere, a river input
/// source's <see cref="IRiverInputSource.Draw"/> included. <see cref="Terrain"/> and <see cref="Climate"/>
/// are the terrain as built, which waits for the rivers other mods draw for it, so they may not be asked
/// while drawing: they throw <see cref="InvalidOperationException"/> there rather than wait for ever.
/// <see cref="Draft"/> never waits for a drawing, so it may be asked there too. They, and anything in block
/// heights, also wait for the world to be <see cref="Ready"/>.</para>
///
/// <para><b>Threads.</b> Everything is thread safe. Questions that run the model block the calling
/// thread until it has answered, from microseconds (a window it already made) to seconds or minutes (a
/// new area), so ask them from world generation or a thread of your own, never the server's main thread.
/// From anywhere else, request instead: the <c>ReadAsync</c> methods return a task, and the
/// <c>Request</c> methods call you back on the server's main thread. A terrain request takes what is in
/// memory and the world's tile database at once, and asks the device only for what the model has to make,
/// nearest a player first, with no thread waiting on it. Every mod's normal requests share one fair share of the
/// device, and their background requests another (<see cref="RequestPriority"/>): neither can hold up the world's
/// own chunks, nor be held up by them.</para>
///
/// <para><b>Failure.</b> A question the model cannot answer throws <see cref="TerrainQueryException"/>;
/// one asked of a world that has ended throws <see cref="ObjectDisposedException"/>.</para>
/// </summary>
public sealed class DiffusionWorld
{
    /// <summary>The world's terrain, which owns the model and answers everything here.</summary>
    private readonly TerrainDiffusionProvider _provider;

    /// <summary>Completes when the world is set up and its height mapping final; cancelled if it ends first.</summary>
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Set once the world has ended; every question after that throws.</summary>
    private volatile bool _ended;

    /// <summary>The server log, for request callbacks that fail with nobody to tell.</summary>
    private readonly ILogger _logger;

    /// <summary>Runs an action on the server's main thread, at its next tick.</summary>
    private readonly Action<Action> _mainThread;

    /// <summary>Wraps a world's terrain.</summary>
    /// <param name="provider">The world's terrain.</param>
    /// <param name="logger">The server log.</param>
    /// <param name="mainThread">Runs an action on the server's main thread.</param>
    internal DiffusionWorld(TerrainDiffusionProvider provider, ILogger logger, Action<Action> mainThread)
    {
        _provider = provider;
        _logger = logger;
        _mainThread = mainThread;
        Grid = new WorldGrid(provider);
        Coarse = new CoarseMap(this);
        Sea = new SeaMap(this);
        Routing = new RoutingMap(this);
        Terrain = new TerrainMap(this);
        Draft = new DraftMap(this);
        Climate = new TerrainClimate(provider, this);
    }

    /// <summary>How the world's blocks line up with the model.</summary>
    public WorldGrid Grid { get; }

    /// <summary>The coarse map the terrain is built on. May be asked from anywhere, river drawing included.</summary>
    public CoarseMap Coarse { get; }

    /// <summary>Where the sea is. May be asked from anywhere, river drawing included.</summary>
    public SeaMap Sea { get; }

    /// <summary>Ground to route rivers over. May be asked from anywhere, river drawing included.</summary>
    public RoutingMap Routing { get; }

    /// <summary>The terrain, column by column. Not while drawing rivers; once the world is <see cref="Ready"/>.</summary>
    public TerrainMap Terrain { get; }

    /// <summary>The climate the world uses, column by column. Not while drawing rivers; once the world is <see cref="Ready"/>.</summary>
    public TerrainClimate Climate { get; }

    /// <summary>
    /// The model's draft of the terrain, anywhere in the world: what routed river sources route on. Also while drawing
    /// rivers; block heights once the world is <see cref="Ready"/>.
    /// </summary>
    public DraftMap Draft { get; }

    /// <summary>
    /// Completes once the whole world can be asked: its generator is set up, and its metre-to-block
    /// mapping (<see cref="WorldGrid.ElevationToBlockY"/>) is final, which on a world that calibrates its
    /// heights to its spawn is only after the spawn search. That is at the end of the world generator's
    /// initialisation, before any chunk is generated. Cancelled if the world ends first. The terrain, the
    /// climate and anything in block heights wait for it; the sea, the routing ground and the coarse maps
    /// can be asked before.
    /// </summary>
    public Task Ready => _ready.Task;

    /// <summary>Whether the world has ended (unloaded, or its generator initialised again); nothing can be asked of it then.</summary>
    public bool HasEnded => _ended;

    /// <summary>Says the world is set up and its height mapping final.</summary>
    internal void MarkReady() => _ready.TrySetResult();

    /// <summary>
    /// Ends the world: every question from here on throws. Requests still waiting on the device fail when its terrain
    /// is disposed, which follows at once.
    /// </summary>
    internal void End()
    {
        _ended = true;
        _ready.TrySetCanceled();
    }

    /// <summary>
    /// Completes once the world is <see cref="Ready"/>, for requests made before it is; fails with
    /// <see cref="ObjectDisposedException"/> if the world ends first.
    /// </summary>
    /// <param name="cancellation">Stops the wait.</param>
    internal async Task WhenReady(CancellationToken cancellation)
    {
        try
        {
            await _ready.Task.WaitAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw Ended(null);
        }
    }

    /// <summary>
    /// Hands a request's answer to the server's main thread: <paramref name="onResult"/> with the answer, or
    /// <paramref name="onFailure"/> with why there is none (a <see cref="TerrainQueryException"/>, an
    /// <see cref="ObjectDisposedException"/> if the world ended first, or an
    /// <see cref="OperationCanceledException"/> if the request was cancelled). Without
    /// <paramref name="onFailure"/>, a failure is logged and a cancellation ignored. A callback that throws
    /// is logged, not let loose on the server's tick.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="onResult">Gets the answer.</param>
    /// <param name="onFailure">Gets the failure, or null.</param>
    /// <param name="question">What was asked, for the log.</param>
    internal void OnMainThread<T>(Task<T> request, Action<T> onResult, Action<Exception> onFailure, string question)
    {
        ArgumentNullException.ThrowIfNull(onResult);
        request.ContinueWith(done => _mainThread(() =>
        {
            try
            {
                if (done.IsCompletedSuccessfully) onResult(done.Result);
                else if (onFailure != null) onFailure(done.IsCanceled ? new TaskCanceledException(done) : done.Exception.InnerException);
                else if (!done.IsCanceled)
                    _logger.Warning("[{0}] {1} was requested by another mod, which gave no way to tell it of the failure: {2}",
                        DiffusionPaths.ModId, question, done.Exception.InnerException?.Message);
            }
            catch (Exception e)
            {
                _logger.Error("[{0}] Another mod's callback for {1} failed: {2}", DiffusionPaths.ModId,
                    question.ToLowerInvariant(), e);
            }
        }), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>
    /// Lets a question through, or throws why not: the world has ended, the question waits on a drawing it
    /// is part of, or it needs the world to be <see cref="Ready"/> and it is not yet.
    /// </summary>
    /// <param name="needs">What the question needs.</param>
    /// <param name="question">What is asked, for messages.</param>
    /// <returns>The terrain to answer from.</returns>
    /// <exception cref="ObjectDisposedException">The world has ended.</exception>
    /// <exception cref="InvalidOperationException">Asked while drawing, or before the world is ready.</exception>
    internal TerrainDiffusionProvider Admit(QueryNeeds needs, string question)
    {
        if (_ended) throw Ended(null);
        if ((needs & QueryNeeds.BuiltTerrain) != 0) DrawingGuard.ThrowIfDrawing(question);
        if ((needs & QueryNeeds.ReadyWorld) != 0 && !_ready.Task.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException(
                $"{question} needs the world to be set up and its block heights settled, which they are not yet: " +
                "wait for DiffusionWorld.Ready.");
        }
        return _provider;
    }

    /// <summary>
    /// Whether a question can be answered now, for the methods that report failure as false: false once the
    /// world has ended, or before it is ready where that matters. Still throws for a question
    /// asked while drawing, which is a mistake in the asking rather than a passing state.
    /// </summary>
    /// <param name="needs">What the question needs.</param>
    /// <param name="question">What is asked, for messages.</param>
    internal bool CanAnswer(QueryNeeds needs, string question)
    {
        if ((needs & QueryNeeds.BuiltTerrain) != 0) DrawingGuard.ThrowIfDrawing(question);
        return !_ended && ((needs & QueryNeeds.ReadyWorld) == 0 || _ready.Task.IsCompletedSuccessfully);
    }

    /// <summary>Whether an exception from answering a question is a failure to report, rather than one to let through.</summary>
    /// <param name="e">The exception.</param>
    internal static bool IsFailure(Exception e) =>
        e is not (OperationCanceledException or TerrainQueryException or ObjectDisposedException);

    /// <summary>The exception to throw for a failed question: the world ended under it, or the model failed.</summary>
    /// <param name="question">What was asked.</param>
    /// <param name="cause">What went wrong.</param>
    internal Exception Failure(string question, Exception cause) =>
        _ended ? Ended(cause) : new TerrainQueryException($"{question} could not be answered: {cause.Message}", cause);

    /// <summary>
    /// Runs a question on the thread pool, after letting it through here, so a mistake in the asking throws
    /// at once rather than from the task.
    /// </summary>
    /// <param name="needs">What the question needs.</param>
    /// <param name="question">What is asked, for messages.</param>
    /// <param name="answer">Answers it.</param>
    /// <param name="cancellation">Cancels it before it starts, or between the pieces it is answered in.</param>
    internal Task<T> AskAsync<T>(QueryNeeds needs, string question, Func<T> answer, CancellationToken cancellation)
    {
        Admit(needs, question);
        return Task.Run(answer, cancellation);
    }

    /// <summary>The exception for a question asked of an ended world.</summary>
    private static ObjectDisposedException Ended(Exception cause) =>
        new("This Terrain Diffusion world has ended; ask TerrainDiffusion.World for the current one.", cause);
}
