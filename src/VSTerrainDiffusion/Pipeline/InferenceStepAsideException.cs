using System;
using System.Threading.Tasks;

namespace VSTerrainDiffusion.Pipeline;

/// <summary>
/// Thrown at the start of a tile's attempt that needs work done away from the device first - the rivers it
/// is steered by, drawn by other mods on the CPU. Caught by the scheduler, which gives the device to other
/// tiles, waits for <see cref="Until"/> without holding it, and then runs the attempt again at the same
/// standing. Thrown before any model runs, so nothing is thrown away.
/// </summary>
public sealed class InferenceStepAsideException : Exception
{
    /// <summary>A tile stepping aside until <paramref name="until"/> completes.</summary>
    /// <param name="until">The work the attempt waits for.</param>
    public InferenceStepAsideException(Task until) : base("Inference stepped aside for work done away from the device.")
        => Until = until;

    /// <summary>The work the attempt waits for. Its outcome does not matter: the next attempt meets any failure itself.</summary>
    public Task Until { get; }
}
