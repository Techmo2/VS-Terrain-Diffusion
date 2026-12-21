using System;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// A question to a <see cref="DiffusionWorld"/> could not be answered: the model failed, or the terrain
/// could not be read. The inner exception says why. Asking again may succeed (a failed coarse window is
/// not kept), but a failure that repeats will keep repeating.
/// </summary>
public sealed class TerrainQueryException : Exception
{
    /// <summary>A failure with its cause.</summary>
    /// <param name="message">What was asked, and what went wrong.</param>
    /// <param name="inner">The cause.</param>
    public TerrainQueryException(string message, Exception inner) : base(message, inner)
    {
    }
}
