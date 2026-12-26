using System;
using System.Threading;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// Knows when the code running is part of a river input source's drawing
/// (<see cref="IRiverInputSource.Draw"/>), so a question that would wait on that very drawing fails at
/// once with an explanation instead of hanging world generation.
///
/// <para>The terrain a drawing is for is waiting on the drawing, with the inference device held. A
/// question about the built terrain from inside the drawing would wait for the device, and so for the
/// drawing to finish: neither ever would. The guard flows with the execution context, so it follows a
/// source into the tasks and <c>Parallel</c> loops it starts while drawing. A thread that merely
/// inherited the context and outlives the drawing (a lazily started worker) is not held to it once the
/// drawing is over.</para>
///
/// <para>It cannot see work a drawing waits on that was started elsewhere - another mod's network,
/// built on its own threads under its own lock. Such work must keep to the questions that never wait
/// (<see cref="QueryNeeds.Nothing"/>); the rule is the source's to keep (<see cref="IRiverInputSource"/>).</para>
/// </summary>
internal static class DrawingGuard
{
    /// <summary>One drawing in progress; inactive once it is over.</summary>
    internal sealed class Drawing
    {
        /// <summary>A drawing for a window of <paramref name="urgency"/>.</summary>
        /// <param name="urgency">The window's urgency.</param>
        public Drawing(long urgency) => Urgency = urgency;

        /// <summary>Whether the drawing is still going on.</summary>
        public volatile bool Active = true;

        /// <summary>The window's urgency, a distance in blocks: smaller is sooner.</summary>
        public readonly long Urgency;
    }

    /// <summary>The innermost drawing this execution context is part of, or null.</summary>
    private static readonly AsyncLocal<Drawing> Current = new();

    /// <summary>Marks the rest of the current flow, up to the scope's end, as part of a drawing.</summary>
    /// <param name="urgency">
    /// The window's urgency, a distance in blocks (smaller is sooner): device work the drawing asks for, such as the
    /// draft a route reads, waits its turn as the window would (<see cref="Urgency"/>).
    /// </param>
    /// <returns>The scope; dispose it when the source returns.</returns>
    public static Scope Enter(long urgency = long.MaxValue)
    {
        Drawing previous = Current.Value, drawing = new(urgency);
        Current.Value = drawing;
        return new Scope(previous, drawing);
    }

    /// <summary>Whether the calling code is part of a drawing still in progress.</summary>
    public static bool IsDrawing => Current.Value is { Active: true };

    /// <summary>
    /// The urgency of the drawing the calling code is part of, a distance in blocks; <see cref="long.MaxValue"/>
    /// outside a drawing.
    /// </summary>
    public static long Urgency => Current.Value is { Active: true } drawing ? drawing.Urgency : long.MaxValue;

    /// <summary>Throws if the calling code is part of a drawing still in progress.</summary>
    /// <param name="question">What was asked, for the message.</param>
    /// <exception cref="InvalidOperationException">It is.</exception>
    public static void ThrowIfDrawing(string question)
    {
        if (!IsDrawing) return;
        throw new InvalidOperationException(
            $"{question} waits for the terrain a river input source is drawing for, so it cannot be asked while " +
            "drawing: from IRiverInputSource.Draw, or anything it calls or starts. Ask DiffusionWorld.Coarse, Sea " +
            "or Routing there, which never wait on a drawing.");
    }


    /// <summary>One drawing's span; ends it and restores the drawing it was nested in, if any.</summary>
    public readonly struct Scope : IDisposable
    {
        /// <summary>The drawing that was current before this one.</summary>
        private readonly Drawing _previous;

        /// <summary>This drawing.</summary>
        private readonly Drawing _drawing;

        /// <summary>A scope from its drawings.</summary>
        internal Scope(Drawing previous, Drawing drawing)
        {
            _previous = previous;
            _drawing = drawing;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (_drawing == null) return;
            _drawing.Active = false;
            Current.Value = _previous;
        }
    }
}
