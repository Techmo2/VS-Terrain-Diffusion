using System;

namespace VSTerrainDiffusion.Scheduling;

/// <summary>
/// A requested product could not be made. Every thread waiting for the same product gets an exception of its own,
/// with the one shared cause as <see cref="Exception.InnerException"/>: rethrowing one exception object on several
/// threads at once would race on its stack trace.
/// </summary>
internal sealed class ProductFailedException : Exception
{
    /// <summary>A failure of the product at <paramref name="key"/>.</summary>
    /// <param name="consumer">Who asked.</param>
    /// <param name="key">What was asked for.</param>
    /// <param name="cause">Why it could not be made.</param>
    public ProductFailedException(string consumer, long key, Exception cause)
        : base($"{consumer}: product {key} could not be made: {cause.Message}", cause)
    {
    }
}
